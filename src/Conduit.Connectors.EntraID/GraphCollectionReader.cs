using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Sync.Connectors;
using Conduit.Sync.Orchestration;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models.ODataErrors;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Serialization;
using Conduit.Sync.Templates;
using static Conduit.Connectors.EntraID.GraphRead;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// GRAPH-COLLECTION-01: reads one Graph collection (or single object) page by page and turns each row into a
/// ConnectorObject of class <c>graph.&lt;name&gt;</c>, every property passed through under its own name. GET only,
/// through the Graph client's own pipeline (its token, throttling and retry), and only on graph.microsoft.com: a
/// next-page link to any other host stops the read. Fields that look like a secret are never emitted.
/// <see cref="Complete"/> is true only after the last page, so a refused or broken read never counts as complete
/// and the orchestrator never removes objects because of it.
/// </summary>
internal sealed class GraphCollectionReader
{
    /// <summary>The longest value passed on; a longer one (a message body, a policy document) is cut.</summary>
    internal const int MaxValueLength = 4000;

    /// <summary>The most pages one read follows; a collection longer than this stops, and the read is not complete.</summary>
    internal const int MaxPages = 2000;

    /// <summary>The most items of a plain list kept on one field.</summary>
    internal const int MaxListItems = 500;

    private readonly GraphServiceClient _client;
    private readonly ILogger _logger;

    public GraphCollectionReader(GraphServiceClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>True once the last page was read. False after a refusal, an error or a stop.</summary>
    public bool Complete { get; private set; }

    public async IAsyncEnumerable<ConnectorObject> ReadAsync(
        string objectClass, GraphCollectionSpec spec, string scopeHint,
        [EnumeratorCancellation] CancellationToken cancellationToken, string? licence = null)
    {
        string? url = GraphCollections.UrlFor(spec);
        var pages = 0;
        // ASSIGNED-ROLE-NAMES-01: the ids the role definition list gave, to find an assigned role it left out.
        var listedRoles = IsWholeRoleDefinitionRead(objectClass, spec) ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        while (url is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pages >= MaxPages)
            {
                await SourceRunLogContext.LogAsync("Warning",
                    $"EntraID: {objectClass} stopped after {MaxPages} pages; the rest was not read.");
                yield break;
            }
            JsonDocument? doc;
            try
            {
                doc = await GetAsync(url, cancellationToken);
            }
            catch (ODataError ex) when (IsForbidden(ex) || IsPremiumLicenseMissing(ex))
            {
                // A plain 403 cannot say whether the permission or a licence is missing. When the collection is known
                // to need a licence, both are named: on the first live run every "lacks scope" here was a licence.
                var reason = RefusalReason(ex, scopeHint, licence);
                _logger.LogWarning("EntraID: skipping {ObjectClass} ({Path}): {Reason} (403)", objectClass, spec.Path, reason);
                await SkipToRunLogAsync(objectClass, reason);
                yield break;
            }
            catch (ODataError ex)
            {
                // A wrong path or an endpoint this tenant does not have: fail the step with Graph's own words, so it
                // is red with a reason rather than green and empty.
                throw new InvalidOperationException(
                    $"Graph collection {objectClass} ({spec.Version}{spec.Path}) failed: " +
                    $"{ex.Error?.Code ?? ex.ResponseStatusCode.ToString()}: {Trim(ex.Error?.Message, 300)}", ex);
            }

            using (doc)
            {
                if (doc is null) yield break;
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("value", out var value)
                    && value.ValueKind != JsonValueKind.Array)
                {
                    // A function's single result ({"value": ...}), not a collection. Some return decrypted secrets,
                    // so it is never stored, and the read is not complete.
                    await SourceRunLogContext.LogAsync("Warning",
                        $"EntraID: {objectClass} was not read: Graph answered with a single value, not a collection or an object.");
                    yield break;
                }
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("value", out value)
                    && value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in value.EnumerateArray())
                    {
                        var obj = ConvertRow(row, objectClass, fallbackId: null);
                        if (obj is null) continue;
                        if (listedRoles is not null && obj.Attributes.TryGetValue("id", out var listedId) && listedId is string listed) listedRoles.Add(listed);
                        yield return obj;
                    }
                    url = NextLink(root);
                    if (url is not null && !url.StartsWith(GraphCollections.GraphHost, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning("EntraID: {ObjectClass}: next page is not on graph.microsoft.com; stopped.", objectClass);
                        await SourceRunLogContext.LogAsync("Warning",
                            $"EntraID: {objectClass} stopped after page {pages + 1}: the next page was not on graph.microsoft.com.");
                        yield break;
                    }
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    // A single object (tenant settings, a policy): one row, keyed by its id or by the class itself.
                    var obj = ConvertRow(root, objectClass, fallbackId: objectClass);
                    if (obj is not null) yield return obj;
                    url = null;
                }
                else
                {
                    url = null;
                }
            }
            pages++;
        }
        if (listedRoles is not null)
        {
            var (unlisted, whole) = await AssignedRolesNotListedAsync(objectClass, listedRoles, cancellationToken);
            foreach (var role in unlisted) yield return role;
            if (unlisted.Count > 0)
                await SourceRunLogContext.LogAsync("Info",
                    $"EntraID: {unlisted.Count} assigned role(s) that Microsoft leaves out of its list of role definitions were read by id.");
            // Not complete when the assignments could not be read: a role read by id on an earlier run must not be
            // removed because this run could not ask which roles are assigned.
            if (!whole) yield break;
        }
        Complete = true;
    }

    /// <summary>The most roles read one by one because the list left them out; more than this and the read is not complete.</summary>
    internal const int MaxUnlistedRoles = 200;

    internal static bool IsWholeRoleDefinitionRead(string objectClass, GraphCollectionSpec spec) =>
        string.Equals(objectClass, GraphCollections.ClassFor("roledefinitions"), StringComparison.OrdinalIgnoreCase)
        && GraphCollections.IsWholeCatalogRead(objectClass, spec);

    /// <summary>
    /// ASSIGNED-ROLE-NAMES-01: Microsoft Graph's list of role definitions leaves some roles out (roles it keeps for its
    /// own applications), yet a role assignment can name one, and the same role answers when asked for by id. Without
    /// it IdentityCenter shows such a holder's role as a bare id. Reads every role assignment's role id, and each one
    /// the list did not give is read by id as a role definition like the rest. GET only, on graph.microsoft.com.
    /// Whole is false when the assignments could not all be read, or there were more unlisted roles than the cap.
    /// </summary>
    private async Task<(List<ConnectorObject> Rows, bool Whole)> AssignedRolesNotListedAsync(
        string objectClass, HashSet<string> listed, CancellationToken cancellationToken)
    {
        var rows = new List<ConnectorObject>();
        var missing = new List<string>();
        var seen = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);
        string? url = GraphCollections.GraphHost + "v1.0/roleManagement/directory/roleAssignments?$select=roleDefinitionId";
        try
        {
            for (var pages = 0; url is not null; pages++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pages >= MaxPages || !url.StartsWith(GraphCollections.GraphHost, StringComparison.OrdinalIgnoreCase)) return (rows, false);
                using var doc = await GetAsync(url, cancellationToken);
                if (doc is null || !doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array) return (rows, false);
                foreach (var assignment in value.EnumerateArray())
                {
                    if (assignment.ValueKind != JsonValueKind.Object || !assignment.TryGetProperty("roleDefinitionId", out var idElement)
                        || idElement.ValueKind != JsonValueKind.String) continue;
                    var id = idElement.GetString();
                    // Only a plain GUID goes into a path: the id comes from Graph, but nothing else is ever asked for.
                    if (!Guid.TryParse(id, out var guid) || !seen.Add(id!)) continue;
                    missing.Add(guid.ToString("D"));
                }
                url = NextLink(doc.RootElement);
            }
        }
        catch (ODataError ex)
        {
            _logger.LogWarning("EntraID: {ObjectClass}: the role assignments could not be read to find roles the list leaves out: {Code}",
                objectClass, ex.Error?.Code ?? ex.ResponseStatusCode.ToString());
            await SourceRunLogContext.LogAsync("Warning",
                $"EntraID: {objectClass}: the role assignments could not be read, so a role the list leaves out may be missing its name.");
            return (rows, false);
        }

        var whole = missing.Count <= MaxUnlistedRoles;
        foreach (var id in missing.Take(MaxUnlistedRoles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var doc = await GetAsync(GraphCollections.GraphHost + "v1.0/roleManagement/directory/roleDefinitions/" + id, cancellationToken);
                if (doc is not null && ConvertRow(doc.RootElement, objectClass, fallbackId: null) is { } role) rows.Add(role);
            }
            catch (ODataError ex) when (ex.ResponseStatusCode == 404)
            {
                // The assignment names a role that no longer exists: nothing to read, and nothing is missing.
            }
            catch (ODataError ex)
            {
                _logger.LogWarning("EntraID: {ObjectClass}: role {RoleId} could not be read by id: {Code}", objectClass, id, ex.Error?.Code ?? ex.ResponseStatusCode.ToString());
                whole = false;
            }
        }
        return (rows, whole);
    }

    private Task<JsonDocument?> GetAsync(string url, CancellationToken cancellationToken) =>
        GetJsonAsync(_client, url, cancellationToken);

    private static string? NextLink(JsonElement root) =>
        root.TryGetProperty("@odata.nextLink", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

    /// <summary>
    /// One row as a ConnectorObject: text, numbers and flags as they are, a list of plain values as a list, anything
    /// nested as compact JSON, each cut at <see cref="MaxValueLength"/>. OData annotations and secret-looking fields
    /// are left out. Null when the row has no id and no fallback.
    /// </summary>
    internal static ConnectorObject? ConvertRow(JsonElement row, string objectClass, string? fallbackId)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["objectClass"] = objectClass };
        foreach (var p in row.EnumerateObject())
        {
            if (p.Name.StartsWith('@') || p.Name.Contains("@odata", StringComparison.OrdinalIgnoreCase)) continue;
            if (LooksSecret(p.Name)) continue;
            var v = ValueOf(p.Value);
            if (v is not null) attrs[p.Name] = v;
        }

        var id = attrs.TryGetValue("id", out var idv) ? idv as string : null;
        id ??= fallbackId;
        if (string.IsNullOrEmpty(id)) return null;

        if (!attrs.ContainsKey("displayName"))
        {
            var name = new[] { "name", "title", "service", "description" }
                .Select(k => attrs.TryGetValue(k, out var x) ? x as string : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            attrs["displayName"] = name ?? id;
        }
        // GRAPH-COLLECTION-03: the source id is namespaced by the class. A team's id IS its group's id and a deleted
        // user's id IS the user's id, so a bare id made the first live run's team row land on the group object in
        // IdentityCenter. The raw id stays in the "id" attribute for joins.
        return new ConnectorObject { SourceId = SourceIdFor(objectClass, id), ObjectClass = objectClass, Attributes = attrs };
    }

    /// <summary>The IdentityCenter source id of a Graph collection row: its class, a slash, its Graph id.</summary>
    internal static string SourceIdFor(string objectClass, string id) => $"{objectClass.ToLowerInvariant()}/{id}";

    /// <summary>
    /// Never pass on a value under a name that suggests a secret: a BitLocker key, a client secret, a password, a
    /// credential or a token. Some of these come back only when selected, but a step's own select list could ask.
    /// </summary>
    internal static bool LooksSecret(string name) =>
        name.EndsWith("key", StringComparison.OrdinalIgnoreCase)
        || name.Contains("pfx", StringComparison.OrdinalIgnoreCase)
        || name.Contains("scriptcontent", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
        || name.Contains("privatekey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase);

    private static object? ValueOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => Trim(v.GetString(), MaxValueLength),
        JsonValueKind.Number => v.GetRawText(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array when v.EnumerateArray().All(IsPlain) =>
            v.EnumerateArray().Take(MaxListItems)
                .Select(e => e.ValueKind == JsonValueKind.String ? Trim(e.GetString(), MaxValueLength) ?? "" : e.GetRawText()).ToList(),
        _ => Trim(WithoutSecrets(v), MaxValueLength)
    };

    /// <summary>
    /// Nested JSON with every secret-looking key removed at every depth, so a secret one level down (a credential
    /// list, a policy's key) is dropped as surely as one at the top.
    /// </summary>
    internal static string WithoutSecrets(JsonElement v)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
            Write(w, v);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());

        static void Write(Utf8JsonWriter w, JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    w.WriteStartObject();
                    foreach (var p in e.EnumerateObject())
                    {
                        if (LooksSecret(p.Name) || p.Name.StartsWith('@')) continue;
                        w.WritePropertyName(p.Name);
                        Write(w, p.Value);
                    }
                    w.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    w.WriteStartArray();
                    foreach (var item in e.EnumerateArray()) Write(w, item);
                    w.WriteEndArray();
                    break;
                default:
                    e.WriteTo(w);
                    break;
            }
        }
    }

    private static bool IsPlain(JsonElement e) =>
        e.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

    private static string? Trim(string? s, int max) =>
        s is null || s.Length <= max ? s : s[..max] + "…";
}
