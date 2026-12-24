using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using static Conduit.Connectors.EntraID.GraphRead;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// Entra license-assignment stream (ObjectClass "license"). Joins the org-level SKU
/// inventory (<c>/subscribedSkus</c>) with each user's <c>assignedLicenses</c>
/// (<c>/users?$select=id,userPrincipalName,assignedLicenses</c>) and emits ONE
/// ConnectorObject per (user, SKU) pair. Each emitted object carries BOTH the pool
/// fields (SkuId/SkuName/part number + prepaidUnits capacity counts, identical
/// across every row of a SKU) and the assignee fields (UPN + objectGUID), so IC's
/// /api/objects/licenses/bulk can upsert the LicensePools inventory and the per-user
/// LicenseAssignments from the same row set.
///
/// SourceId = "{userId}:{skuId}" — a stable per-assignment key so re-runs UPDATE
/// rather than duplicate. Attribute keys are PascalCase to match the IC sink's
/// BuildLicenseRow LookupAttr calls.
///
/// Least-privilege app-registration scopes: Organization.Read.All (subscribedSkus)
/// + User.Read.All (assignedLicenses + licenseAssignmentStates). A 403 on
/// /subscribedSkus THROWS (naming the missing scope) so the run goes non-green —
/// without the SKU inventory the whole license stream is silently empty, and a
/// green run over an empty read is exactly the fake-pass this class must not
/// produce. The users call keeps the fail-soft Warning contract of the sign-in +
/// usage readers.
///
/// AssignmentSource per (user, SKU): the user's licenseAssignmentStates entry for
/// that SKU says whether the license came direct or via group-based licensing
/// (assignedByGroup) — "Direct" / "Group", or "Unknown" when Graph returned no
/// states collection (or no entry for that SKU).
/// </summary>
internal sealed class EntraLicenseSource
{
    public const string ObjectClassName = "license";

    private readonly GraphServiceClient _client;
    private readonly ILogger _logger;

    public EntraLicenseSource(GraphServiceClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    public async IAsyncEnumerable<ConnectorObject> ReadAsync(
        SyncProjectScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // 1) Pool inventory: skuId -> (name, partNumber, capacity). Without it we
        //    cannot describe the pools — required: a 403 here THROWS so the run
        //    fails visibly instead of yielding nothing and reporting green.
        SubscribedSkuCollectionResponse? skus = null;
        await TryAsync(
            () => _client.SubscribedSkus.GetAsync(cancellationToken: cancellationToken),
            r => skus = r, "Organization.Read.All", "subscribedSkus", required: true);

        var pools = new Dictionary<string, PoolInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in skus?.Value ?? new List<SubscribedSku>())
        {
            var skuId = s.SkuId?.ToString();
            if (string.IsNullOrEmpty(skuId)) continue;
            pools[skuId] = new PoolInfo(
                SkuName: s.SkuPartNumber ?? skuId,
                SkuPartNumber: s.SkuPartNumber,
                TotalUnits: s.PrepaidUnits?.Enabled ?? 0,
                ConsumedUnits: s.ConsumedUnits ?? 0,
                WarningUnits: s.PrepaidUnits?.Warning ?? 0,
                SuspendedUnits: s.PrepaidUnits?.Suspended ?? 0,
                ServicePlans: ServicePlansWire(s.ServicePlans));
        }

        if (pools.Count == 0)
        {
            _logger.LogInformation("EntraID license: tenant advertises no subscribed SKUs — nothing to sync.");
            yield break;
        }

        // LICENSE-RENEWALS-01: each product's trial flag, status and next renewal or end date, from the tenant's
        // subscriptions. Optional: a refusal skips these facts with a warning in the run log; the licences still sync.
        var subscriptions = await ReadSubscriptionsAsync(cancellationToken);

        // 2) Per-user assignedLicenses, paged. A 403 here aborts (no assignments to emit).
        UserCollectionResponse? page = null;
        if (!await TryAsync(
                () => _client.Users.GetAsync(req =>
                {
                    req.QueryParameters.Select = new[] { "id", "userPrincipalName", "assignedLicenses", "licenseAssignmentStates" };
                    req.QueryParameters.Top = 999;
                }, cancellationToken),
                r => page = r, "User.Read.All", "users"))
            yield break;

        var emitted = 0;
        var capped = false;
        var assignedSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (page?.Value != null)
        {
            foreach (var u in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (u.AssignedLicenses is null || u.AssignedLicenses.Count == 0) continue;

                foreach (var lic in u.AssignedLicenses)
                {
                    var skuId = lic.SkuId?.ToString();
                    if (string.IsNullOrEmpty(skuId) || !pools.TryGetValue(skuId, out var pool)) continue;

                    if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value)
                    {
                        capped = true;
                        break;
                    }
                    emitted++;
                    // SERVICE-PLAN-NAMES-01: the product's plan list rides on the first row of the product only.
                    var firstOfProduct = assignedSkus.Add(skuId);
                    yield return WithSubscription(WithServicePlans(Build(u, skuId, pool), pool, firstOfProduct), skuId, subscriptions);
                }
                if (capped) break;
            }

            if (capped) break;
            if (string.IsNullOrEmpty(page.OdataNextLink)) break;
            page = await _client.Users.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }

        if (capped)
        {
            _logger.LogWarning(
                "EntraID license: read CAPPED after {Emitted} assignment(s) (maxObjects={Max}). Some assignments were not emitted this run.",
                emitted, scope.MaxObjects!.Value);
            yield break;
        }

        // LICENSE-ESTATE-01: a product with nothing assigned still exists and still costs money (or is a trial about to).
        // Pools used to travel only on assignment rows, so a product bought but never assigned never reached
        // IdentityCenter. One pool-only row each: no user, so IdentityCenter upserts the pool and records no assignment.
        foreach (var (skuId, pool) in pools)
            if (!assignedSkus.Contains(skuId))
                yield return WithSubscription(WithServicePlans(BuildPoolOnly(skuId, pool), pool, true), skuId, subscriptions);
    }

    /// <summary>
    /// SERVICE-PLAN-NAMES-01: a product's service plans as one attribute, a JSON array of
    /// {"id","name","appliesTo","status"}, so IdentityCenter can name a plan id it meets on a user (assignedPlans
    /// shows ids only). Null when the product lists none. Microsoft's own plan names, e.g. EXCHANGE_S_STANDARD.
    /// </summary>
    internal static string? ServicePlansWire(IEnumerable<ServicePlanInfo>? plans)
    {
        if (plans is null) return null;
        var list = new List<Dictionary<string, string>>();
        foreach (var p in plans)
        {
            if (p?.ServicePlanId is not { } id) continue;
            var item = new Dictionary<string, string>(StringComparer.Ordinal) { ["id"] = id.ToString() };
            if (!string.IsNullOrWhiteSpace(p.ServicePlanName)) item["name"] = p.ServicePlanName!;
            if (!string.IsNullOrWhiteSpace(p.AppliesTo)) item["appliesTo"] = p.AppliesTo!;
            if (!string.IsNullOrWhiteSpace(p.ProvisioningStatus)) item["status"] = p.ProvisioningStatus!;
            list.Add(item);
        }
        return list.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(list);
    }

    /// <summary>
    /// The plan list is the same for everyone who holds the product, so it travels on ONE row of each product a run
    /// (the first assignment, or the pool-only row), not on every assignment.
    /// </summary>
    internal static ConnectorObject WithServicePlans(ConnectorObject o, PoolInfo pool, bool firstOfProduct)
    {
        if (firstOfProduct && !string.IsNullOrEmpty(pool.ServicePlans)) o.Attributes["ServicePlans"] = pool.ServicePlans;
        return o;
    }

    /// <summary>What the tenant's subscriptions say about one product (all its subscriptions together).</summary>
    internal sealed record SubscriptionFacts(bool IsTrial, string Status, DateTime? NextLifecycleAtUtc);

    private async Task<Dictionary<string, SubscriptionFacts>> ReadSubscriptionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var doc = await GetJsonAsync(_client, "https://graph.microsoft.com/v1.0/directory/subscriptions", cancellationToken);
            return doc is null ? new() : ParseSubscriptions(doc.RootElement);
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (IsForbidden(ex))
        {
            var reason = RefusalReason(ex, "LicenseAssignment.Read.All or Directory.Read.All");
            _logger.LogWarning("EntraID license: trial and renewal dates not read: {Reason}", reason);
            await Conduit.Sync.Orchestration.SourceRunLogContext.LogAsync("Warning",
                $"EntraID: licence trial and renewal dates were not read: {reason}. The licences still sync.");
            return new();
        }
    }

    // Worst first: a product with one suspended subscription is suspended, whatever its others say.
    private static readonly string[] StatusSeverity = { "Deleted", "LockedOut", "Suspended", "Warning", "Enabled" };

    /// <summary>
    /// Folds /directory/subscriptions into one fact per SKU: a trial when any of its subscriptions is a trial, the
    /// worst status, and the EARLIEST next renewal or end date (the one that needs attention first).
    /// </summary>
    internal static Dictionary<string, SubscriptionFacts> ParseSubscriptions(System.Text.Json.JsonElement root)
    {
        var result = new Dictionary<string, SubscriptionFacts>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("value", out var value) || value.ValueKind != System.Text.Json.JsonValueKind.Array)
            return result;
        foreach (var s in value.EnumerateArray())
        {
            var skuId = s.TryGetProperty("skuId", out var k) ? k.GetString() : null;
            if (string.IsNullOrEmpty(skuId)) continue;
            var trial = s.TryGetProperty("isTrial", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.True;
            var status = s.TryGetProperty("status", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.String
                ? st.GetString() ?? "Enabled" : "Enabled";
            DateTime? next = s.TryGetProperty("nextLifecycleDateTime", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String
                && DateTimeOffset.TryParse(n.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                ? dto.UtcDateTime : null;

            if (result.TryGetValue(skuId, out var prior))
            {
                var worse = Array.IndexOf(StatusSeverity, status) is var a && Array.IndexOf(StatusSeverity, prior.Status) is var b
                            && a >= 0 && (b < 0 || a < b) ? status : prior.Status;
                var earliest = prior.NextLifecycleAtUtc is null ? next
                    : next is null ? prior.NextLifecycleAtUtc
                    : (next < prior.NextLifecycleAtUtc ? next : prior.NextLifecycleAtUtc);
                result[skuId] = new SubscriptionFacts(prior.IsTrial || trial, worse, earliest);
            }
            else
            {
                result[skuId] = new SubscriptionFacts(trial, status, next);
            }
        }
        return result;
    }

    private static ConnectorObject WithSubscription(ConnectorObject o, string skuId, Dictionary<string, SubscriptionFacts> subscriptions)
    {
        if (!subscriptions.TryGetValue(skuId, out var f)) return o;
        o.Attributes["SubscriptionIsTrial"] = f.IsTrial ? "true" : "false";
        o.Attributes["SubscriptionStatus"] = f.Status;
        if (f.NextLifecycleAtUtc is { } next)
            o.Attributes["SubscriptionNextLifecycleAt"] = next.ToString("o", CultureInfo.InvariantCulture);
        return o;
    }

    /// <summary>A product with no assignment: the pool's fields only, keyed by the SKU.</summary>
    internal static ConnectorObject BuildPoolOnly(string skuId, PoolInfo pool)
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = ObjectClassName,
            ["SkuId"] = skuId,
            ["SkuName"] = pool.SkuName,
            ["TotalUnits"] = pool.TotalUnits.ToString(CultureInfo.InvariantCulture),
            ["ConsumedUnits"] = pool.ConsumedUnits.ToString(CultureInfo.InvariantCulture),
            ["WarningUnits"] = pool.WarningUnits.ToString(CultureInfo.InvariantCulture),
            ["SuspendedUnits"] = pool.SuspendedUnits.ToString(CultureInfo.InvariantCulture),
        };
        Set(attrs, "SkuPartNumber", pool.SkuPartNumber);
        return new ConnectorObject { SourceId = "pool:" + skuId, ObjectClass = ObjectClassName, Attributes = attrs };
    }

    internal readonly record struct PoolInfo(
        string SkuName, string? SkuPartNumber,
        int TotalUnits, int ConsumedUnits, int WarningUnits, int SuspendedUnits, string? ServicePlans = null);

    private static ConnectorObject Build(User u, string skuId, PoolInfo pool)
    {
        var userId = u.Id ?? string.Empty;
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = ObjectClassName,
            ["SkuId"] = skuId,
            ["SkuName"] = pool.SkuName,
            ["TotalUnits"] = pool.TotalUnits.ToString(CultureInfo.InvariantCulture),
            ["ConsumedUnits"] = pool.ConsumedUnits.ToString(CultureInfo.InvariantCulture),
            ["WarningUnits"] = pool.WarningUnits.ToString(CultureInfo.InvariantCulture),
            ["SuspendedUnits"] = pool.SuspendedUnits.ToString(CultureInfo.InvariantCulture),
            ["UserSourceUniqueId"] = userId,
            ["AssignmentSource"] = DeriveAssignmentSource(u.LicenseAssignmentStates, skuId),
        };
        Set(attrs, "SkuPartNumber", pool.SkuPartNumber);
        Set(attrs, "UserPrincipalName", u.UserPrincipalName);
        // LICENSE-GROUPS-01: the group that grants this licence, and whether Microsoft could apply it. Only when Graph
        // returned the states collection: without it nothing is known, and the row says nothing rather than "fine".
        if (u.LicenseAssignmentStates is not null)
        {
            var g = DeriveGroupFacts(u.LicenseAssignmentStates, skuId);
            Set(attrs, "SourceGroupId", g.GroupId);
            Set(attrs, "AssignmentState", g.State);
            Set(attrs, "AssignmentError", g.Error);
        }

        return new ConnectorObject
        {
            // Stable per-assignment key: a user can hold many SKUs, so key on both.
            SourceId = string.Concat(userId, ":", skuId),
            ObjectClass = ObjectClassName,
            Attributes = attrs
        };
    }

    /// <summary>
    /// Group-based vs direct licensing, from the user's licenseAssignmentStates. A
    /// state entry whose assignedByGroup is non-null came through group-based
    /// licensing; a null assignedByGroup is a direct grant (which wins when both
    /// exist for one SKU, because a direct grant is what an operator can act on).
    /// No evidence — Graph omitted the states collection, or it carries no entry
    /// for this SKU — means we do not know: "Unknown", never a fabricated
    /// "Direct". Internal-static for the unit tests.
    /// </summary>
    internal static string DeriveAssignmentSource(List<LicenseAssignmentState>? states, string skuId)
    {
        if (states is null) return "Unknown";

        var matched = false;
        foreach (var s in states)
        {
            if (!string.Equals(s.SkuId?.ToString(), skuId, StringComparison.OrdinalIgnoreCase)) continue;
            if (s.AssignedByGroup is null) return "Direct";
            matched = true;
        }
        return matched ? "Group" : "Unknown";
    }

    internal readonly record struct GroupFacts(string? GroupId, string? State, string? Error);

    /// <summary>
    /// LICENSE-GROUPS-01: for one SKU, the granting group (the lowest group id when several grant it, so re-runs agree;
    /// null when only a direct grant exists), and the worst state across the SKU's entries (Error, then
    /// ActiveWithError, then Disabled, then Active) with that entry's error code ("None" is no error). A user can hold
    /// a direct grant and a group grant of one SKU: AssignmentSource says Direct, and the group id is still given, so
    /// IdentityCenter can show the direct grant as one that can be removed. Internal-static for the unit tests.
    /// </summary>
    internal static GroupFacts DeriveGroupFacts(List<LicenseAssignmentState> states, string skuId)
    {
        string? group = null, state = null, error = null;
        var worst = -1;
        foreach (var s in states)
        {
            if (!string.Equals(s.SkuId?.ToString(), skuId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(s.AssignedByGroup)
                && (group is null || string.CompareOrdinal(s.AssignedByGroup, group) < 0))
                group = s.AssignedByGroup;
            var rank = StateRank(s.State);
            if (rank > worst)
            {
                worst = rank;
                state = string.IsNullOrWhiteSpace(s.State) ? null : s.State;
                error = string.IsNullOrWhiteSpace(s.Error) || string.Equals(s.Error, "None", StringComparison.OrdinalIgnoreCase)
                    ? null : s.Error;
            }
        }
        return new GroupFacts(group, state, error);
    }

    private static int StateRank(string? state) => state?.ToLowerInvariant() switch
    {
        "error" => 4,
        "activewitherror" => 3,
        "disabled" => 2,
        "active" => 1,
        _ => 0,
    };

    /// <summary>
    /// Run a Graph call and assign its result. Returns true to continue. A 403 (the
    /// app registration lacks <paramref name="scope"/>) is logged at Warning naming the
    /// scope and returns false (yield nothing) — unless <paramref name="required"/>,
    /// where the 403 is rethrown wrapped in a message naming the missing scope so the
    /// orchestrator marks the step (and the run) failed instead of green-empty. Any
    /// other error propagates. Never logs token/secret material. Mirrors
    /// EntraSignInLogSource.TryFirstPageAsync.
    /// </summary>
    private async Task<bool> TryAsync<T>(Func<Task<T?>> fetch, Action<T?> assign, string scope, string what, bool required = false)
        where T : class
    {
        try
        {
            assign(await fetch());
            return true;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (IsForbidden(ex))
        {
            if (required)
                throw new InvalidOperationException(
                    $"EntraID license read failed: the app registration lacks Graph scope {scope} (403 on {what}). " +
                    $"Grant {scope} (application) and admin-consent it, then re-run.", ex);

            _logger.LogWarning(
                "EntraID: skipping class {ObjectClass} ({What}): {Reason} (403)",
                ObjectClassName, what, RefusalReason(ex, scope));
            await SkipToRunLogAsync(ObjectClassName, RefusalReason(ex, scope));
            return false;
        }
    }


}
