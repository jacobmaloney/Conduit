using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.AzureResourceGraph;

/// <summary>
/// Azure Resource Graph source. Raw HTTP against the ARG KQL endpoint (no
/// Azure.ResourceManager SDK). Token is acquired via ClientSecretCredential
/// scoped to ARM (https://management.azure.com/.default) and attached as Bearer
/// ONLY after the request host passes <see cref="ArgHttp.IsArmHost"/>.
///
/// KQL queries are STATIC constants — no user input is ever concatenated into a
/// query. Optional subscription/management-group scoping is passed via the ARG
/// POST body's "subscriptions"/"managementGroups" arrays after GUID validation.
///
/// Paging follows the response $skipToken until it is null/empty. HTTP 429 honors
/// Retry-After (capped retries). HTTP 403 (missing Reader role) is logged with a
/// clear hint and the class is skipped rather than aborting the whole run.
/// </summary>
public sealed class AzureResourceGraphSource : IConnectorSource
{
    private const string ArmScope = "https://management.azure.com/.default";
    private const string ArgEndpoint = "https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version=2021-03-01";
    private const int PageSize = 1000;
    private const int MaxThrottleRetries = 5;
    // Hard ceilings so an unbounded $skipToken loop can't run forever when
    // scope.MaxObjects is null. The adapter sets SuppressDeleteDetection=true, so
    // an aborted partial read never produces tombstones — capping is safe.
    private const int MaxPages = 5000;
    private const int MaxRows = MaxPages * PageSize;

    // STATIC KQL. resultFormat=objectArray is requested in the body so rows come
    // back as objects. Never interpolate into these.
    internal const string SubscriptionsKql =
        "ResourceContainers | where type =~ 'microsoft.resources/subscriptions' | project id, name, subscriptionId, tenantId, properties";
    // AZURE-IDENTITY-CERT-01: an App Service certificate's properties carry the certificate file and its password
    // (pfxBlob, password, cerBlob). They are removed inside Azure Resource Graph, so they never reach the job server.
    // AZURE-SECURITY-SETTINGS-01: a web app's siteConfig can carry its app settings and connection strings; nothing
    // reads it, so it is removed the same way.
    internal static readonly string[] SecretPropertyNames = { "pfxBlob", "password", "cerBlob", "siteConfig" };
    internal const string ResourcesKql =
        "Resources | extend properties = bag_remove_keys(properties, dynamic(['pfxBlob','password','cerBlob','siteConfig'])) "
        + "| project id, name, type, kind, location, subscriptionId, resourceGroup, sku, tags, identity, properties";

    // AZURE-ACCESS-01: who holds which Azure role, and where. One row per role assignment, with the role's name
    // joined in. Built-in role definitions live at the tenant root and custom ones under a subscription, so the
    // join is on the definition's GUID (the last segment of its id), never on the full id. Same Reader role as
    // the rest of this source; Azure Resource Graph reads AuthorizationResources with it.
    internal const string RoleAssignmentsKql =
        "AuthorizationResources | where type =~ 'microsoft.authorization/roleassignments' "
        + "| extend roleDefinitionId = tolower(tostring(properties.roleDefinitionId)) "
        + "| extend roleDefinitionGuid = extract('roledefinitions/([^/]+)$', 1, roleDefinitionId) "
        + "| join kind=leftouter (AuthorizationResources | where type =~ 'microsoft.authorization/roledefinitions' "
        + "| extend roleDefinitionGuid = tolower(name), roleName = tostring(properties.roleName), roleType = tostring(properties.type) "
        + "| project roleDefinitionGuid, roleName, roleType) on roleDefinitionGuid "
        + "| project id, subscriptionId, principalId = tostring(properties.principalId), "
        + "principalType = tostring(properties.principalType), scope = tostring(properties.scope), "
        + "roleDefinitionId, roleName, roleType, createdOn = tostring(properties.createdOn)";

    public const string SubscriptionClass = "azuresubscription";
    public const string ResourceClass = "azureresource";
    public const string RoleAssignmentClass = "azureroleassignment";
    public const string CostClass = "azurecost";

    // AZURE-COST-01: Cost Management, per subscription. Needs the Cost Management Reader role (or Reader on the
    // billing scope) on each subscription; a subscription that refuses is skipped with a warning.
    private const string CostApiVersion = "2023-11-01";

    private readonly Guid _tenantId;
    private readonly CredentialProtector _protector;
    private readonly ILogger<AzureResourceGraphSource> _logger;
    private readonly HttpMessageHandler? _handlerOverride;

    public AzureResourceGraphSource(Guid tenantId, CredentialProtector protector, ILogger<AzureResourceGraphSource> logger)
        : this(tenantId, protector, logger, null)
    {
    }

    /// <summary>
    /// Test seam: lets a unit test inject a stub <see cref="HttpMessageHandler"/>
    /// so NO network call is made. The registered (public) constructor leaves this
    /// null and the source builds a default HttpClient per call.
    /// </summary>
    internal AzureResourceGraphSource(
        Guid tenantId,
        CredentialProtector protector,
        ILogger<AzureResourceGraphSource> logger,
        HttpMessageHandler? handlerOverride)
    {
        _tenantId = tenantId;
        _protector = protector;
        _logger = logger;
        _handlerOverride = handlerOverride;
    }

    public async IAsyncEnumerable<ConnectorObject> ReadAsync(
        string objectClass,
        SyncProjectScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var kql =
            string.Equals(objectClass, SubscriptionClass, StringComparison.OrdinalIgnoreCase) ? SubscriptionsKql :
            string.Equals(objectClass, ResourceClass, StringComparison.OrdinalIgnoreCase) ? ResourcesKql :
            string.Equals(objectClass, RoleAssignmentClass, StringComparison.OrdinalIgnoreCase) ? RoleAssignmentsKql :
            null;

        var isCost = string.Equals(objectClass, CostClass, StringComparison.OrdinalIgnoreCase);
        if (kql is null && !isCost) yield break; // unknown class — emit nothing (matches discovery-style sources)

        var creds = await AzureResourceGraphCredentialReader.ReadAsync(_protector, _tenantId)
            ?? throw new InvalidOperationException($"No '{AzureResourceGraphCredentialReader.CredentialName}' credential stored for tenant {_tenantId}.");

        var (subscriptions, managementGroups) = ParseScopeFilter(creds.ScopeFilter);

        using var http = CreateHttpClient();
        var token = await AcquireTokenAsync(creds, cancellationToken);

        if (isCost)
        {
            await foreach (var obj in EnumerateCostsAsync(http, token, scope, subscriptions, managementGroups, DateTime.UtcNow, cancellationToken))
                yield return obj;
            yield break;
        }

        await foreach (var obj in EnumeratePagesAsync(http, token, kql!, scope, subscriptions, managementGroups, objectClass, cancellationToken))
            yield return obj;
    }

    // ─── costs (AZURE-COST-01) ────────────────────────────────────────────

    /// <summary>
    /// Cost per resource for last month and this month so far, one row per (resource, month). The subscriptions are
    /// the ones the subscription query returns for this scope, so the cost read covers exactly what the inventory
    /// covers. Test seam: takes a ready HttpClient + token and the current date.
    /// </summary>
    internal async IAsyncEnumerable<ConnectorObject> EnumerateCostsAsync(
        HttpClient http,
        string token,
        SyncProjectScope scope,
        IReadOnlyList<string> subscriptions,
        IReadOnlyList<string> managementGroups,
        DateTime utcNow,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var subscriptionIds = new List<string>();
        await foreach (var sub in EnumeratePagesAsync(http, token, SubscriptionsKql, new SyncProjectScope(), subscriptions, managementGroups, SubscriptionClass, cancellationToken))
        {
            if (sub.Attributes.TryGetValue("subscriptionId", out var v) && Guid.TryParse(v?.ToString(), out var g))
                subscriptionIds.Add(g.ToString());
        }

        var thisMonth = new DateTime(utcNow.Year, utcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        // AZURE-COST-LASTMONTH-01: Cost Management refuses the "TheLastMonth" timeframe with a 400 ("currently not
        // supported", seen against a live subscription), so last month is asked for as an explicit range from its
        // first day to its last second. Month to date is still accepted as a named timeframe.
        var lastMonth = thisMonth.AddMonths(-1);
        var periods = new[]
        {
            (Body: BuildCostQueryBody(lastMonth, thisMonth.AddSeconds(-1)), Month: lastMonth, Label: "Last month"),
            (Body: BuildCostQueryBody("MonthToDate"), Month: thisMonth, Label: "Month to date")
        };

        var emitted = 0;
        foreach (var subscriptionId in subscriptionIds)
        {
            foreach (var period in periods)
            {
                string? url = $"https://management.azure.com/subscriptions/{subscriptionId}/providers/Microsoft.CostManagement/query?api-version={CostApiVersion}";
                var body = period.Body;
                var pages = 0;
                while (url is not null && pages++ < MaxPages)
                {
                    JsonDocument? doc;
                    try
                    {
                        doc = await PostJsonAsync(http, token, url, body, CostClass, cancellationToken);
                    }
                    catch (ForbiddenException)
                    {
                        _logger.LogWarning(
                            "AzureResourceGraph: skipping costs for subscription {SubscriptionId}: the service principal lacks Cost Management Reader there (403).",
                            subscriptionId);
                        break;
                    }
                    if (doc is null) break;

                    using (doc)
                    {
                        foreach (var obj in ParseCostRows(doc.RootElement, subscriptionId, period.Month, period.Label))
                        {
                            if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                            emitted++;
                            yield return obj;
                        }
                        url = doc.RootElement.TryGetProperty("properties", out var props)
                              && props.TryGetProperty("nextLink", out var next) && next.ValueKind == JsonValueKind.String
                              && !string.IsNullOrEmpty(next.GetString())
                            ? next.GetString()
                            : null;
                    }
                }
            }
        }
    }

    /// <summary>Actual cost summed per resource id over one timeframe. Static: nothing from outside goes into it.</summary>
    internal static string BuildCostQueryBody(string timeframe) =>
        "{\"type\":\"ActualCost\",\"timeframe\":\"" + timeframe + "\"," + CostDataset;

    /// <summary>Actual cost summed per resource id between two UTC instants (a "Custom" timeframe).</summary>
    internal static string BuildCostQueryBody(DateTime fromUtc, DateTime toUtc) =>
        "{\"type\":\"ActualCost\",\"timeframe\":\"Custom\",\"timePeriod\":{\"from\":\""
        + fromUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\",\"to\":\""
        + toUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\"}," + CostDataset;

    private const string CostDataset =
        "\"dataset\":{\"granularity\":\"None\","
        + "\"aggregation\":{\"totalCost\":{\"name\":\"Cost\",\"function\":\"Sum\"}},"
        + "\"grouping\":[{\"type\":\"Dimension\",\"name\":\"ResourceId\"}]}}";

    /// <summary>
    /// Reads a Cost Management query result: columns are named in properties.columns, rows are arrays in that order.
    /// Rows with no resource id (charges not tied to a resource) are kept under the subscription itself.
    /// </summary>
    internal static IEnumerable<ConnectorObject> ParseCostRows(JsonElement root, string subscriptionId, DateTime month, string periodLabel)
    {
        if (!root.TryGetProperty("properties", out var props)) yield break;
        if (!props.TryGetProperty("columns", out var columns) || columns.ValueKind != JsonValueKind.Array) yield break;
        if (!props.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) yield break;

        int costIdx = -1, resourceIdx = -1, currencyIdx = -1, i = 0;
        foreach (var c in columns.EnumerateArray())
        {
            var name = c.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.Equals(name, "Cost", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "totalCost", StringComparison.OrdinalIgnoreCase)) costIdx = i;
            else if (string.Equals(name, "ResourceId", StringComparison.OrdinalIgnoreCase)) resourceIdx = i;
            else if (string.Equals(name, "Currency", StringComparison.OrdinalIgnoreCase)) currencyIdx = i;
            i++;
        }
        if (costIdx < 0) yield break;

        var monthKey = month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array) continue;
            var cells = row.EnumerateArray().ToList();
            if (costIdx >= cells.Count || cells[costIdx].ValueKind != JsonValueKind.Number) continue;
            var cost = cells[costIdx].GetDecimal();

            var resourceId = resourceIdx >= 0 && resourceIdx < cells.Count && cells[resourceIdx].ValueKind == JsonValueKind.String
                ? cells[resourceIdx].GetString() : null;
            if (string.IsNullOrWhiteSpace(resourceId)) resourceId = $"/subscriptions/{subscriptionId}";
            var currency = currencyIdx >= 0 && currencyIdx < cells.Count && cells[currencyIdx].ValueKind == JsonValueKind.String
                ? cells[currencyIdx].GetString() : null;

            var key = $"{resourceId.ToLowerInvariant()}|{monthKey}";
            var lastSlash = resourceId.TrimEnd('/').LastIndexOf('/');
            var name = lastSlash >= 0 ? resourceId.TrimEnd('/')[(lastSlash + 1)..] : resourceId;
            var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["objectClass"] = CostClass,
                ["id"] = key,
                ["displayName"] = $"{name} {monthKey}",
                // The resource's own id, as the azureresource row carries it, so cost joins to the inventory.
                ["resourceId"] = resourceId,
                ["subscriptionId"] = subscriptionId,
                ["month"] = monthKey,
                ["period"] = periodLabel,
                ["cost"] = Math.Round(cost, 2).ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            Set(attrs, "currency", currency);
            yield return new ConnectorObject { SourceId = key, ObjectClass = CostClass, Attributes = attrs };
        }
    }

    /// <summary>
    /// Pages the ARG endpoint and yields mapped objects. Test seam: takes a ready
    /// HttpClient + token so a stub handler can drive it with no protector / network.
    /// </summary>
    internal async IAsyncEnumerable<ConnectorObject> EnumeratePagesAsync(
        HttpClient http,
        string token,
        string kql,
        SyncProjectScope scope,
        IReadOnlyList<string> subscriptions,
        IReadOnlyList<string> managementGroups,
        string objectClass,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var emitted = 0;
        var pages = 0;
        string? skipToken = null;
        do
        {
            if (pages >= MaxPages || emitted >= MaxRows)
            {
                _logger.LogWarning(
                    "AzureResourceGraph: hit hard paging cap (MaxPages={MaxPages}, MaxRows={MaxRows}) on class {ObjectClass} — stopping after {Emitted} rows. Narrow the scope to read the full set.",
                    MaxPages, MaxRows, objectClass, emitted);
                yield break;
            }
            pages++;

            JsonDocument? doc;
            try
            {
                doc = await PostQueryAsync(http, token, kql, subscriptions, managementGroups, skipToken, objectClass, cancellationToken);
            }
            catch (ForbiddenException)
            {
                _logger.LogWarning(
                    "AzureResourceGraph: skipping class {ObjectClass} — Azure RBAC Reader role missing on the target scope for this service principal (403).",
                    objectClass);
                yield break;
            }

            if (doc is null) yield break;

            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in data.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                        var obj = Convert(objectClass, row);
                        if (obj is null) continue;
                        emitted++;
                        yield return obj;
                    }
                }

                skipToken = root.TryGetProperty("$skipToken", out var st) && st.ValueKind == JsonValueKind.String
                    ? st.GetString()
                    : null;
            }
        }
        while (!string.IsNullOrEmpty(skipToken));
    }

    public async Task<ConnectorTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var creds = await AzureResourceGraphCredentialReader.ReadAsync(_protector, _tenantId);
            if (creds is null)
                return new ConnectorTestResult { IsSuccessful = false, Message = $"No '{AzureResourceGraphCredentialReader.CredentialName}' credential stored." };

            var (subscriptions, managementGroups) = ParseScopeFilter(creds.ScopeFilter);
            using var http = CreateHttpClient();
            var token = await AcquireTokenAsync(creds, cancellationToken);

            JsonDocument? doc;
            try
            {
                doc = await PostQueryAsync(http, token, SubscriptionsKql, subscriptions, managementGroups, skipToken: null, objectClass: SubscriptionClass, cancellationToken, top: 1);
            }
            catch (ForbiddenException)
            {
                return new ConnectorTestResult
                {
                    IsSuccessful = false,
                    Message = "Azure RBAC Reader role missing on the target scope for this service principal (403)."
                };
            }

            if (doc is null)
                return new ConnectorTestResult { IsSuccessful = false, Message = "Empty response from Azure Resource Graph." };

            using (doc)
            {
                var count = 0;
                if (doc.RootElement.TryGetProperty("count", out var cEl) && cEl.ValueKind == JsonValueKind.Number)
                    count = cEl.GetInt32();
                else if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    count = data.GetArrayLength();

                return new ConnectorTestResult
                {
                    IsSuccessful = true,
                    Message = $"Connected. Service principal can read {count} subscription(s)."
                };
            }
        }
        catch (Exception ex)
        {
            return new ConnectorTestResult { IsSuccessful = false, Message = ex.Message };
        }
    }

    // ─── token + http ─────────────────────────────────────────────────────

    private HttpClient CreateHttpClient() =>
        _handlerOverride is not null ? new HttpClient(_handlerOverride, disposeHandler: false) : new HttpClient();

    private static async Task<string> AcquireTokenAsync(AzureResourceGraphCredentials creds, CancellationToken cancellationToken)
    {
        var credential = new ClientSecretCredential(creds.TenantId, creds.ClientId, creds.ClientSecret);
        var token = await credential.GetTokenAsync(new TokenRequestContext(new[] { ArmScope }), cancellationToken);
        return token.Token;
    }

    /// <summary>
    /// POSTs one ARG page. Builds the body with the static KQL + (optionally) the
    /// validated subscriptions / managementGroups arrays + paging options. Attaches
    /// the bearer token only after <see cref="ArgHttp.IsArmHost"/> passes. Honors
    /// 429 Retry-After with capped retries; throws <see cref="ForbiddenException"/>
    /// on 403 so the caller can skip the class.
    /// </summary>
    private async Task<JsonDocument?> PostQueryAsync(
        HttpClient http,
        string token,
        string kql,
        IReadOnlyList<string> subscriptions,
        IReadOnlyList<string> managementGroups,
        string? skipToken,
        string objectClass,
        CancellationToken cancellationToken,
        int top = PageSize)
    {
        var body = BuildRequestBody(kql, subscriptions, managementGroups, skipToken, top);
        return await PostJsonAsync(http, token, ArgEndpoint, body, objectClass, cancellationToken);
    }

    /// <summary>
    /// POSTs a JSON body to an ARM URL. Attaches the bearer token only after <see cref="ArgHttp.IsArmHost"/> passes
    /// (a nextLink from a response is checked the same way). Honors 429 Retry-After with capped retries; throws
    /// <see cref="ForbiddenException"/> on 403 so the caller can skip.
    /// </summary>
    private async Task<JsonDocument?> PostJsonAsync(
        HttpClient http, string token, string url, string body, string objectClass, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

            // SECURITY: never attach the bearer token unless the target host is
            // the commercial ARM endpoint. Throw before sending if it is not.
            if (!ArgHttp.IsArmHost(request.RequestUri!))
                throw new InvalidOperationException($"Refusing to attach ARM bearer token to non-ARM host '{request.RequestUri!.Host}'.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == (HttpStatusCode)429)
            {
                if (attempt >= MaxThrottleRetries)
                    throw new HttpRequestException($"Azure throttled (429) after {MaxThrottleRetries} retries for class {objectClass}.");
                var delay = ResolveRetryAfter(response);
                _logger.LogWarning(
                    "AzureResourceGraph: throttled (429) on class {ObjectClass}, retry {Attempt}/{Max} after {Delay}s.",
                    objectClass, attempt + 1, MaxThrottleRetries, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
                throw new ForbiddenException();

            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        }
    }

    // A hostile/misconfigured server returning Retry-After: 86400 must not stall the
    // run for a day. Clamp to [1s, 60s]; fall back to 5s when no usable header.
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinRetryAfter = TimeSpan.FromSeconds(1);

    internal static TimeSpan ResolveRetryAfter(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        TimeSpan resolved;
        if (ra?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            resolved = delta;
        }
        else if (ra?.Date is { } date && date - DateTimeOffset.UtcNow > TimeSpan.Zero)
        {
            resolved = date - DateTimeOffset.UtcNow;
        }
        else if (ArmRateLimitWait(response) is { } armWait)
        {
            resolved = armWait;
        }
        else
        {
            return TimeSpan.FromSeconds(5);
        }

        if (resolved > MaxRetryAfter) return MaxRetryAfter;
        if (resolved < MinRetryAfter) return MinRetryAfter;
        return resolved;
    }

    /// <summary>
    /// AZURE-COST-THROTTLE-01: Cost Management answers 429 without a Retry-After header; it names its wait in its own
    /// headers instead, one per quota, in seconds (seen live: x-ms-ratelimit-microsoft.costmanagement-clienttype-retry-after: 30).
    /// The longest one named is the wait, so a retry is not spent before the quota opens again. Null when none is named.
    /// </summary>
    private static TimeSpan? ArmRateLimitWait(HttpResponseMessage response)
    {
        TimeSpan? longest = null;
        foreach (var header in response.Headers)
        {
            if (!header.Key.StartsWith("x-ms-ratelimit-", StringComparison.OrdinalIgnoreCase)
                || !header.Key.EndsWith("-retry-after", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in header.Value)
            {
                if (int.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                    && seconds > 0 && (longest is null || seconds > longest.Value.TotalSeconds))
                    longest = TimeSpan.FromSeconds(seconds);
            }
        }
        return longest;
    }

    /// <summary>
    /// Builds the ARG POST body. The KQL is the verbatim static constant. Scope is
    /// expressed ONLY via the body arrays — never via string concatenation into KQL.
    /// </summary>
    internal static string BuildRequestBody(
        string kql,
        IReadOnlyList<string> subscriptions,
        IReadOnlyList<string> managementGroups,
        string? skipToken,
        int top)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("query", kql);

            if (subscriptions.Count > 0)
            {
                w.WriteStartArray("subscriptions");
                foreach (var s in subscriptions) w.WriteStringValue(s);
                w.WriteEndArray();
            }
            if (managementGroups.Count > 0)
            {
                w.WriteStartArray("managementGroups");
                foreach (var g in managementGroups) w.WriteStringValue(g);
                w.WriteEndArray();
            }

            w.WriteStartObject("options");
            w.WriteString("resultFormat", "objectArray");
            w.WriteNumber("$top", top);
            if (!string.IsNullOrEmpty(skipToken)) w.WriteString("$skipToken", skipToken);
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // ─── scope parsing (GUID-validated, NEVER injected into KQL) ───────────

    /// <summary>
    /// Splits the optional comma-separated ScopeFilter into a subscriptions GUID
    /// list and a managementGroups list. Subscription entries MUST be valid GUIDs;
    /// non-GUID entries are skipped with a warning and never added (so nothing
    /// untrusted reaches the request). A single non-GUID token is treated as a
    /// management-group id.
    /// </summary>
    internal (IReadOnlyList<string> Subscriptions, IReadOnlyList<string> ManagementGroups) ParseScopeFilter(string? scopeFilter)
    {
        var subs = new List<string>();
        var mgmtGroups = new List<string>();
        if (string.IsNullOrWhiteSpace(scopeFilter)) return (subs, mgmtGroups);

        foreach (var rawEntry in scopeFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(rawEntry, out var g))
            {
                subs.Add(g.ToString());
            }
            else if (LooksLikeManagementGroupId(rawEntry))
            {
                mgmtGroups.Add(rawEntry);
            }
            else
            {
                _logger.LogWarning(
                    "AzureResourceGraph: ScopeFilter entry '{Entry}' is not a subscription GUID or a valid management-group id — skipping it.",
                    rawEntry);
            }
        }
        return (subs, mgmtGroups);
    }

    // Management-group ids are operator-chosen strings (letters, digits, dot, dash,
    // underscore, parens). Reject anything outside that set so a malformed entry
    // can't slip into the request body.
    private static bool LooksLikeManagementGroupId(string value)
    {
        foreach (var ch in value)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or '(' or ')'))
                return false;
        }
        return value.Length > 0;
    }

    // ─── converters ───────────────────────────────────────────────────────

    private static ConnectorObject? ConvertSubscription(JsonElement row)
    {
        var id = GetString(row, "id");
        if (string.IsNullOrEmpty(id)) return null;

        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = SubscriptionClass,
            ["id"] = id
        };
        Set(attrs, "displayName", GetString(row, "name"));
        Set(attrs, "subscriptionId", GetString(row, "subscriptionId"));
        Set(attrs, "tenantId", GetString(row, "tenantId"));

        if (row.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            Set(attrs, "state", GetString(props, "state"));

        return new ConnectorObject { SourceId = id, ObjectClass = SubscriptionClass, Attributes = attrs };
    }

    private static ConnectorObject? Convert(string objectClass, JsonElement row) =>
        string.Equals(objectClass, ResourceClass, StringComparison.OrdinalIgnoreCase) ? ConvertResource(row) :
        string.Equals(objectClass, RoleAssignmentClass, StringComparison.OrdinalIgnoreCase) ? ConvertRoleAssignment(row) :
        ConvertSubscription(row);

    private static ConnectorObject? ConvertRoleAssignment(JsonElement row)
    {
        var id = GetString(row, "id");
        if (string.IsNullOrEmpty(id)) return null;

        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = RoleAssignmentClass,
            ["id"] = id
        };
        var roleName = GetString(row, "roleName");
        var scope = GetString(row, "scope");
        // A readable name for the row: the role and where it applies.
        attrs["displayName"] = $"{(string.IsNullOrEmpty(roleName) ? "Unknown role" : roleName)} on {scope ?? "unknown scope"}";
        Set(attrs, "roleName", roleName);
        Set(attrs, "roleType", GetString(row, "roleType"));            // BuiltInRole or CustomRole
        Set(attrs, "roleDefinitionId", GetString(row, "roleDefinitionId"));
        // principalId is the Entra object id of the user, group or service principal holding the role; it is the
        // same value IdentityCenter keeps as that Entra object's SourceUniqueId.
        Set(attrs, "principalId", GetString(row, "principalId"));
        Set(attrs, "principalType", GetString(row, "principalType"));  // User, Group, ServicePrincipal, ...
        Set(attrs, "scope", scope);
        Set(attrs, "scopeLevel", ScopeLevel(scope));
        Set(attrs, "subscriptionId", GetString(row, "subscriptionId"));
        Set(attrs, "createdOn", GetString(row, "createdOn"));

        return new ConnectorObject { SourceId = id, ObjectClass = RoleAssignmentClass, Attributes = attrs };
    }

    /// <summary>Where an assignment applies, read from its scope path: the narrowest level named.</summary>
    internal static string? ScopeLevel(string? scope)
    {
        if (string.IsNullOrEmpty(scope)) return null;
        var s = scope.TrimEnd('/');
        if (s.Length == 0) return "Root";
        if (s.Contains("/providers/Microsoft.Management/managementGroups/", StringComparison.OrdinalIgnoreCase)) return "Management group";
        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // subscriptions/{id}[/resourceGroups/{rg}[/providers/{ns}/{type}/{name}...]]
        if (parts.Length >= 2 && parts[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length == 2) return "Subscription";
            if (parts.Length == 4 && parts[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)) return "Resource group";
            return "Resource";
        }
        return "Root";
    }

    private static ConnectorObject? ConvertResource(JsonElement row)
    {
        var id = GetString(row, "id");
        if (string.IsNullOrEmpty(id)) return null;

        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = ResourceClass,
            ["id"] = id
        };
        Set(attrs, "name", GetString(row, "name"));
        Set(attrs, "resourceType", GetString(row, "type"));
        Set(attrs, "kind", GetString(row, "kind"));
        Set(attrs, "location", GetString(row, "location"));
        Set(attrs, "subscriptionId", GetString(row, "subscriptionId"));
        Set(attrs, "resourceGroup", GetString(row, "resourceGroup"));

        // sku — compact: prefer sku.name, else serialize the object/value compactly.
        if (row.TryGetProperty("sku", out var sku) && sku.ValueKind != JsonValueKind.Null)
        {
            if (sku.ValueKind == JsonValueKind.Object)
            {
                var skuName = GetString(sku, "name");
                Set(attrs, "sku", string.IsNullOrEmpty(skuName) ? sku.GetRawText() : skuName);
            }
            else if (sku.ValueKind == JsonValueKind.String)
            {
                Set(attrs, "sku", sku.GetString());
            }
        }

        // tags — flatten object to "k=v;k=v".
        if (row.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
        {
            var flat = FlattenTags(tags);
            if (!string.IsNullOrEmpty(flat)) attrs["tags"] = flat;
        }

        ManagedIdentity(attrs, row);

        // ── Azure Hybrid Benefit extraction (RAW — no core-count math) ──
        if (row.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            Certificate(attrs, props);
            SecuritySettings(attrs, GetString(row, "type"), props);

            // AZURE-ACCESS-01: SQL Server on an Azure VM keeps its license in sqlServerLicenseType (PAYG, AHUB, DR);
            // Arc-connected SQL Server uses licenseType (Paid, PAYG, LicenseOnly) like the PaaS resources.
            var licenseType = GetString(props, "licenseType") ?? GetString(props, "sqlServerLicenseType");
            if (!string.IsNullOrEmpty(licenseType))
            {
                attrs["licenseType"] = licenseType;
                attrs["azureHybridBenefit"] = IsHybridBenefit(licenseType);
            }

            // best-effort size / vCores (null-safe, no math)
            var vmSize = GetNestedString(props, "hardwareProfile", "vmSize");
            if (!string.IsNullOrEmpty(vmSize))
            {
                attrs["size"] = vmSize;
            }
            else
            {
                var slo = GetString(props, "currentServiceObjectiveName")
                       ?? GetString(props, "requestedServiceObjectiveName");
                if (!string.IsNullOrEmpty(slo)) attrs["size"] = slo;
            }

            // SQL edition: sqlImageSku on a SQL VM (Enterprise, Standard, Developer, Express, Web), edition on Arc.
            var sqlEdition = GetString(props, "sqlImageSku") ?? GetString(props, "edition");
            if (!string.IsNullOrEmpty(sqlEdition)) attrs["sqlEdition"] = sqlEdition;

            // Arc-connected SQL Server reports its cores as a string property, vCore.
            var arcVCores = GetString(props, "vCore");
            if (!string.IsNullOrEmpty(arcVCores)) attrs["vCores"] = arcVCores;

            // sku.capacity (SQL vCores) — best-effort.
            if (row.TryGetProperty("sku", out var skuEl) && skuEl.ValueKind == JsonValueKind.Object &&
                skuEl.TryGetProperty("capacity", out var cap) && cap.ValueKind == JsonValueKind.Number)
            {
                attrs["vCores"] = cap.GetRawText();
            }
        }

        return new ConnectorObject { SourceId = id, ObjectClass = ResourceClass, Attributes = attrs };
    }

    /// <summary>
    /// AZURE-IDENTITY-CERT-01: the resource's own managed identity. identityPrincipalId is the object id of the
    /// identity's service principal in Microsoft Entra ID, the same value IdentityCenter keeps as that service
    /// principal's SourceUniqueId. A user-assigned identity is itself a resource: its principal is in its properties.
    /// </summary>
    internal static void ManagedIdentity(Dictionary<string, object?> attrs, JsonElement row)
    {
        if (string.Equals(GetString(row, "type"), "microsoft.managedidentity/userassignedidentities", StringComparison.OrdinalIgnoreCase)
            && row.TryGetProperty("properties", out var own) && own.ValueKind == JsonValueKind.Object)
        {
            attrs["identityType"] = "User-assigned identity";
            Set(attrs, "identityPrincipalId", GetString(own, "principalId"));
            Set(attrs, "identityClientId", GetString(own, "clientId"));
            return;
        }

        if (!row.TryGetProperty("identity", out var identity) || identity.ValueKind != JsonValueKind.Object) return;
        var type = GetString(identity, "type");
        if (string.IsNullOrEmpty(type) || string.Equals(type, "None", StringComparison.OrdinalIgnoreCase)) return;
        attrs["identityType"] = type;   // SystemAssigned, UserAssigned, or "SystemAssigned, UserAssigned"
        Set(attrs, "identityPrincipalId", GetString(identity, "principalId"));

        if (identity.TryGetProperty("userAssignedIdentities", out var assigned) && assigned.ValueKind == JsonValueKind.Object)
        {
            // Keys are the identities' resource ids; the name is the last segment.
            var names = assigned.EnumerateObject()
                .Select(p => p.Name.TrimEnd('/'))
                .Select(id => id[(id.LastIndexOf('/') + 1)..])
                .Where(n => n.Length > 0)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (names.Count > 0)
            {
                attrs["userAssignedIdentities"] = string.Join("; ", names);
                attrs["userAssignedIdentityCount"] = names.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>
    /// AZURE-IDENTITY-CERT-01: what a certificate is and when it runs out, and the host names a web app or a
    /// certificate answers for. Never the certificate file or its password: those are named in
    /// <see cref="SecretPropertyNames"/>, removed in the query and never read here.
    /// </summary>
    internal static void Certificate(Dictionary<string, object?> attrs, JsonElement props)
    {
        Set(attrs, "certificateExpires", GetString(props, "expirationDate"));
        Set(attrs, "certificateIssued", GetString(props, "issueDate"));
        Set(attrs, "certificateIssuer", GetString(props, "issuer"));
        Set(attrs, "certificateSubject", GetString(props, "subjectName"));
        Set(attrs, "certificateThumbprint", GetString(props, "thumbprint"));

        if (props.TryGetProperty("hostNames", out var hosts) && hosts.ValueKind == JsonValueKind.Array)
        {
            var names = hosts.EnumerateArray()
                .Where(h => h.ValueKind == JsonValueKind.String)
                .Select(h => h.GetString()!)
                .Where(h => h.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (names.Count > 0) attrs["hostNames"] = string.Join("; ", names);
        }
    }

    /// <summary>
    /// AZURE-SECURITY-SETTINGS-01: how a resource can be reached and who administers it, under one name per setting
    /// whatever the resource type calls it (SQL says minimalTlsVersion "1.2", storage minimumTlsVersion "TLS1_2").
    /// A setting the resource does not report is left out, except shared-key access on a storage account: Azure
    /// reports nothing there until someone sets it, and nothing means shared keys are allowed.
    /// </summary>
    internal static void SecuritySettings(Dictionary<string, object?> attrs, string? resourceType, JsonElement props)
    {
        Set(attrs, "publicNetworkAccess", GetString(props, "publicNetworkAccess"));
        Set(attrs, "minimumTlsVersion", TlsVersion(GetString(props, "minimalTlsVersion") ?? GetString(props, "minimumTlsVersion")));
        Set(attrs, "httpsOnly", GetBool(props, "httpsOnly") ?? GetBool(props, "supportsHttpsTrafficOnly"));
        if (props.TryGetProperty("privateEndpointConnections", out var pe) && pe.ValueKind == JsonValueKind.Array)
            attrs["privateEndpointCount"] = pe.GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture);
        Set(attrs, "networkDefaultAction", GetNestedString(props, "networkAcls", "defaultAction"));

        if (string.Equals(resourceType, "microsoft.storage/storageaccounts", StringComparison.OrdinalIgnoreCase))
        {
            Set(attrs, "allowBlobPublicAccess", GetBool(props, "allowBlobPublicAccess"));
            attrs["allowSharedKeyAccess"] = GetBool(props, "allowSharedKeyAccess") ?? true;   // unset = allowed
            Set(attrs, "allowCrossTenantReplication", GetBool(props, "allowCrossTenantReplication"));
            // The older of the two access keys: when it was made is when it was last rotated.
            if (props.TryGetProperty("keyCreationTime", out var keys) && keys.ValueKind == JsonValueKind.Object)
            {
                var oldest = keys.EnumerateObject()
                    .Select(k => k.Value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(k.Value.GetString(),
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null)
                    .Where(at => at is not null).Min();
                if (oldest is { } o) attrs["accessKeyOldestCreated"] = o.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (string.Equals(resourceType, "microsoft.sql/servers", StringComparison.OrdinalIgnoreCase))
        {
            // The server's own SQL sign-in (its name, never a password: Azure does not return one).
            Set(attrs, "sqlAdminLogin", GetString(props, "administratorLogin"));
            if (props.TryGetProperty("administrators", out var admin) && admin.ValueKind == JsonValueKind.Object)
            {
                // The Microsoft Entra administrator: sid is its object id, the same as its SourceUniqueId in IdentityCenter.
                Set(attrs, "entraAdminId", GetString(admin, "sid"));
                Set(attrs, "entraAdminLogin", GetString(admin, "login"));
                Set(attrs, "entraAdminType", GetString(admin, "principalType"));
                Set(attrs, "entraOnlyAuthentication", GetBool(admin, "azureADOnlyAuthentication"));
            }
        }
    }

    /// <summary>"1.2", "TLS1_2" and "1.2" all read "TLS 1.2"; anything else is kept as Azure says it.</summary>
    internal static string? TlsVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim();
        if (v.StartsWith("TLS", StringComparison.OrdinalIgnoreCase)) v = v[3..].TrimStart('_', ' ');
        v = v.Replace('_', '.');
        return System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d\.\d$") ? "TLS " + v : raw.Trim();
    }

    private static bool? GetBool(JsonElement el, string property) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(property, out var v)
            ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    /// <summary>
    /// Azure Hybrid Benefit flag from properties.licenseType. Windows AHB markers
    /// ("Windows_Server"/"Windows_Client") and SQL AHB markers ("BasePrice",
    /// "AHUB", "BYOL") = true. "LicenseIncluded" (PAYG) = false. Unknown = false.
    /// </summary>
    internal static bool IsHybridBenefit(string licenseType)
    {
        if (string.Equals(licenseType, "LicenseIncluded", StringComparison.OrdinalIgnoreCase))
            return false;
        return licenseType.ToLowerInvariant() switch
        {
            "windows_server" => true,
            "windows_client" => true,
            "baseprice" => true,
            "ahub" => true,
            "byol" => true,
            _ => false
        };
    }

    private static string FlattenTags(JsonElement tags)
    {
        var sb = new StringBuilder();
        foreach (var tag in tags.EnumerateObject())
        {
            if (sb.Length > 0) sb.Append(';');
            sb.Append(tag.Name).Append('=');
            sb.Append(tag.Value.ValueKind == JsonValueKind.String ? tag.Value.GetString() : tag.Value.GetRawText());
        }
        return sb.ToString();
    }

    private static string? GetString(JsonElement el, string property) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string? GetNestedString(JsonElement el, string outer, string inner) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(outer, out var o) && o.ValueKind == JsonValueKind.Object
            ? GetString(o, inner)
            : null;

    private static void Set(Dictionary<string, object?> dict, string key, object? value)
    {
        if (value is null) return;
        if (value is string s && string.IsNullOrEmpty(s)) return;
        dict[key] = value;
    }

    private sealed class ForbiddenException : Exception { }
}

/// <summary>
/// Host-allowlist helper for ARM. Kept internal + static so unit tests can call
/// <see cref="IsArmHost"/> directly. Commercial cloud ONLY — sovereign clouds
/// (US Gov, China) are rejected for this build.
/// </summary>
internal static class ArgHttp
{
    private const string CommercialArmHost = "management.azure.com";

    /// <summary>
    /// True only for HTTPS requests to the EXACT commercial ARM host
    /// (case-insensitive). Rejects subdomain-spoofing ("management.azure.com.evil.com",
    /// "evilmanagement.azure.com"), other clouds (graph.microsoft.com), sovereign
    /// ARM hosts, and any non-HTTPS scheme.
    /// </summary>
    internal static bool IsArmHost(Uri uri)
    {
        if (uri is null) return false;
        if (!uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(uri.Host, CommercialArmHost, StringComparison.OrdinalIgnoreCase);
    }
}
