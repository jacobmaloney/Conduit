using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using static Conduit.Connectors.EntraID.GraphRead;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// ENTRA-PROTECTION-01: two security streams on the Entra connection.
/// <list type="bullet">
/// <item><c>riskyuser</c>: Entra ID Protection's risky users: risk level, state and detail per person. SourceId is
///   the user's object id. Needs IdentityRiskyUser.Read.All and Entra ID P2; refused, it warns and emits nothing.</item>
/// <item><c>directoryaudit</c>: the directory audit log: who changed what in the directory, over the same window as
///   the sign-in log (30 days unless the project's query names a day count). Needs AuditLog.Read.All.</item>
/// </list>
/// </summary>
internal sealed class EntraProtectionSource
{
    public const string RiskyUser = "riskyuser";
    public const string DirectoryAudit = "directoryaudit";
    public const string RiskScope = "IdentityRiskyUser.Read.All";

    /// <summary>The licence Microsoft requires for risky users, named beside the scope when Graph refuses the read.</summary>
    public const string RiskLicence = "Microsoft Entra ID P2";
    public const string AuditScope = "AuditLog.Read.All";

    // 999 events a page, as the sign-in log: about a million events before the guard trips.
    private const int MaxPages = 1000;

    private readonly GraphServiceClient _client;
    private readonly ILogger _logger;

    public EntraProtectionSource(GraphServiceClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    public static bool Handles(string objectClass) =>
        string.Equals(objectClass, RiskyUser, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, DirectoryAudit, StringComparison.OrdinalIgnoreCase);

    public IAsyncEnumerable<ConnectorObject> ReadAsync(string objectClass, SyncProjectScope scope, CancellationToken ct) =>
        string.Equals(objectClass, RiskyUser, StringComparison.OrdinalIgnoreCase)
            ? ReadRiskyUsersAsync(ct)
            : ReadDirectoryAuditsAsync(scope, ct);

    private async IAsyncEnumerable<ConnectorObject> ReadRiskyUsersAsync([EnumeratorCancellation] CancellationToken ct)
    {
        RiskyUserCollectionResponse? page = null;
        if (!await TryAsync(_logger, RiskyUser, "identityProtection/riskyUsers", RiskScope,
                () => _client.IdentityProtection.RiskyUsers.GetAsync(r => r.QueryParameters.Top = 500, ct),
                x => page = x, licence: RiskLicence))
            yield break;

        while (page?.Value != null)
        {
            foreach (var u in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                var o = BuildRiskyUser(u);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.IdentityProtection.RiskyUsers.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? BuildRiskyUser(Microsoft.Graph.Models.RiskyUser u)
    {
        if (string.IsNullOrEmpty(u.Id)) return null;
        var a = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["objectClass"] = RiskyUser, ["id"] = u.Id };
        Set(a, "displayName", u.UserDisplayName ?? u.UserPrincipalName);
        Set(a, "userPrincipalName", u.UserPrincipalName);
        Set(a, "userSourceUniqueId", u.Id);                       // the person's Entra object id
        Set(a, "riskLevel", IntuneSource.Enum(u.RiskLevel));       // low, medium, high, hidden, none
        Set(a, "riskState", IntuneSource.Enum(u.RiskState));       // atRisk, confirmedCompromised, remediated, dismissed, ...
        Set(a, "riskDetail", IntuneSource.Enum(u.RiskDetail));
        Set(a, "riskLastUpdatedDateTime", Utc(u.RiskLastUpdatedDateTime));
        Set(a, "isDeleted", u.IsDeleted);
        Set(a, "isProcessing", u.IsProcessing);
        return new ConnectorObject { SourceId = u.Id, ObjectClass = RiskyUser, Attributes = a };
    }

    private async IAsyncEnumerable<ConnectorObject> ReadDirectoryAuditsAsync(SyncProjectScope scope, [EnumeratorCancellation] CancellationToken ct)
    {
        var windowDays = EntraSignInLogSource.ResolveWindowDays(scope);
        var since = DateTime.UtcNow.AddDays(-windowDays).ToString("yyyy-MM-ddTHH:mm:ssZ");

        DirectoryAuditCollectionResponse? page = null;
        if (!await TryAsync(_logger, DirectoryAudit, "auditLogs/directoryAudits", AuditScope,
                () => _client.AuditLogs.DirectoryAudits.GetAsync(r =>
                {
                    r.QueryParameters.Filter = $"activityDateTime ge {since}";
                    r.QueryParameters.Top = 999;
                }, ct),
                x => page = x))
            yield break;

        var pages = 0;
        var emitted = 0;
        while (page?.Value != null)
        {
            foreach (var e in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value)
                {
                    _logger.LogWarning("EntraID directoryaudit: read CAPPED after {Emitted} event(s) (maxObjects).", emitted);
                    yield break;
                }
                var o = BuildDirectoryAudit(e);
                if (o == null) continue;
                emitted++;
                yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            if (++pages >= MaxPages)
            {
                _logger.LogWarning("EntraID directoryaudit: read CAPPED after {Emitted} event(s) ({Pages} pages, window {Days}d).", emitted, MaxPages, windowDays);
                yield break;
            }
            page = await _client.AuditLogs.DirectoryAudits.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? BuildDirectoryAudit(Microsoft.Graph.Models.DirectoryAudit e)
    {
        if (string.IsNullOrEmpty(e.Id)) return null;
        var a = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["objectClass"] = DirectoryAudit, ["id"] = e.Id };
        Set(a, "displayName", e.ActivityDisplayName);
        Set(a, "activity", e.ActivityDisplayName);
        Set(a, "activityDateTime", Utc(e.ActivityDateTime));
        Set(a, "category", e.Category);
        Set(a, "operationType", e.OperationType);
        Set(a, "result", IntuneSource.Enum(e.Result));
        Set(a, "resultReason", e.ResultReason);
        Set(a, "loggedByService", e.LoggedByService);
        Set(a, "correlationId", e.CorrelationId);

        // Who did it: a person (with their object id, so it joins to them) or an application.
        var byUser = e.InitiatedBy?.User;
        var byApp = e.InitiatedBy?.App;
        Set(a, "initiatedByType", byUser?.Id != null ? "user" : byApp != null ? "app" : null);
        Set(a, "initiatedByUserSourceUniqueId", byUser?.Id);
        Set(a, "initiatedByUserPrincipalName", byUser?.UserPrincipalName);
        Set(a, "initiatedByAppName", byApp?.DisplayName);
        Set(a, "initiatedByServicePrincipalId", byApp?.ServicePrincipalId);

        // What it was done to: parallel lists, one entry per target.
        var targets = e.TargetResources ?? new List<TargetResource>();
        if (targets.Count > 0)
        {
            a["targetIds"] = string.Join(";", targets.Select(t => t.Id ?? ""));
            a["targetTypes"] = string.Join(";", targets.Select(t => t.Type ?? ""));
            a["targetNames"] = string.Join(";", targets.Select(t => t.DisplayName ?? t.UserPrincipalName ?? ""));
        }
        return new ConnectorObject { SourceId = e.Id, ObjectClass = DirectoryAudit, Attributes = a };
    }
}
