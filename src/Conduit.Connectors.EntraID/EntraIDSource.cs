using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
// NOTE: do NOT add `using Microsoft.Graph.Users.Delta;` / `using Microsoft.Graph.Groups.Delta;`
// — both namespaces define a sibling `DeltaGetResponse` and importing both makes
// the type name ambiguous. We fully-qualify per-call below.
using GraphDirectoryObject = Microsoft.Graph.Models.DirectoryObject;
using GraphGroup = Microsoft.Graph.Models.Group;
using GraphUser = Microsoft.Graph.Models.User;
using Conduit.Sync.Orchestration;
using Conduit.Sync.Templates;
using static Conduit.Connectors.EntraID.GraphRead;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// Microsoft Graph source. Paged enumeration over Users / Groups via OData
/// nextLink. Mirrors IC's GraphQueryService attribute set + AD-compatible
/// aliasing (sn/title/sAMAccountName/etc.) so downstream sinks see consistent
/// names regardless of the upstream system.
///
/// Phase 3: incremental path via Graph delta-query (Users.Delta / Groups.Delta)
/// with @odata.deltaLink persistence. First call (cursor null) issues a fresh
/// delta — Graph paginates with nextLink and emits a deltaLink on the final
/// page. Subsequent calls reuse the deltaLink and only see changes. Deleted
/// objects come back with @removed annotation — surfaced as _deleted=true
/// markers for sink interpretation.
/// </summary>
public sealed class EntraIDSource : IConnectorSource
{
    private readonly Guid _tenantId;
    private readonly CredentialProtector _protector;
    private readonly ILogger<EntraIDSource> _logger;

    public EntraIDSource(Guid tenantId, CredentialProtector protector, ILogger<EntraIDSource> logger)
    {
        _tenantId = tenantId;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>
    /// The closed set of object classes this source can read. Anything else is
    /// refused up front by <see cref="EnsureSupportedObjectClass"/> rather than
    /// silently enumerating users.
    /// </summary>
    public static readonly IReadOnlyList<string> SupportedObjectClasses = new[]
    {
        "user", "group", "ManagerRefresh", "GroupMemberships",
        M365UsageReportSource.ObjectClassName, EntraSignInLogSource.ObjectClassName,
        EntraLicenseSource.ObjectClassName, EntraAppRoleSource.ObjectClassName,
        "application", "servicePrincipal", "directoryRole", "device",
        "administrativeUnit", "conditionalAccessPolicy", "oAuth2PermissionGrant", "domain",
        // INTUNE-READ-01 / MFA-REGISTRATION-01
        IntuneSource.ManagedDevice, IntuneSource.DetectedApp, IntuneSource.CompliancePolicy,
        IntuneSource.ConfigurationProfile, IntuneSource.App, IntuneSource.AutopilotDevice, IntuneSource.RoleAssignment,
        EntraMfaRegistrationSource.ObjectClassName,
        // ENTRA-PROTECTION-01
        EntraProtectionSource.RiskyUser, EntraProtectionSource.DirectoryAudit
    };

    public static void EnsureSupportedObjectClass(string objectClass)
    {
        // GRAPH-COLLECTION-01: any graph.<name> class, read by the generic Graph collection reader.
        if (GraphCollections.IsGraphClass(objectClass)) return;
        foreach (var supported in SupportedObjectClasses)
            if (string.Equals(objectClass, supported, StringComparison.OrdinalIgnoreCase)) return;
        throw new NotSupportedException(
            $"EntraID source does not support object class '{objectClass}'. Supported: {string.Join(", ", SupportedObjectClasses)}.");
    }

    public async IAsyncEnumerable<ConnectorObject> ReadAsync(
        string objectClass,
        SyncProjectScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        EnsureSupportedObjectClass(objectClass);
        var client = await CreateClientAsync();
        var filter = string.IsNullOrWhiteSpace(scope.QueryExpression) ? null : scope.QueryExpression;
        var pageSize = scope.PageSize > 0 && scope.PageSize <= 999 ? scope.PageSize : 999;
        var emitted = 0;

        if (GraphCollections.IsGraphClass(objectClass))
        {
            await foreach (var obj in NewGraphCollectionRead(client, objectClass, scope, out _, out _).WithCancellation(cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        if (string.Equals(objectClass, "Group", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var obj in EnumerateGroupsAsync(client, filter, pageSize, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // Phase 4: dedicated manager-refresh enumeration. Graph delta endpoints
        // forbid $expand=manager, so the user-delta path can never resolve manager
        // links. Operators wire a second sync project with ObjectClass="ManagerRefresh"
        // pointed at the same Entra tenant + same downstream sink to keep the
        // manager links fresh on a separate cadence. Emits one ConnectorObject per
        // user containing ONLY {id, objectGuid, manager?} — sinks treat absent
        // attributes as "do not touch" so this is a true partial update.
        if (string.Equals(objectClass, "ManagerRefresh", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var obj in EnumerateManagerRefreshAsync(client, filter, pageSize, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // Phase 4: per-group membership-delta enumeration. Walks the existing group
        // list and, for each, fetches /groups/{id}/members/delta with its own per-
        // group cursor stored in SyncRuns.Cursor (JSON map). Each yielded object
        // has the full reconstructed member list in `members` so the existing
        // full-replace sink path works unchanged.
        if (string.Equals(objectClass, "GroupMemberships", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var obj in EnumerateGroupMembershipsAsync(client, filter, pageSize, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // M365 per-user usage stream. Joins five Graph usage reports by UPN into
        // one ConnectorObject per user. Uses raw HTTP with a bearer token (the
        // Graph SDK report endpoints are awkward) and enforces the anonymization
        // gate. Least-priv scope: Reports.Read.All.
        if (string.Equals(objectClass, M365UsageReportSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            var usageSource = new M365UsageReportSource(await CreateCredentialAsync(), _logger);
            await foreach (var obj in usageSource.ReadAsync(scope, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // Sign-in EVENT stream. Pages /auditLogs/signIns over a recent window and
        // emits one ConnectorObject per sign-in. High-volume + append-only; least-
        // priv scope: AuditLog.Read.All. A missing scope warns and yields nothing.
        if (string.Equals(objectClass, EntraSignInLogSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            var signInSource = new EntraSignInLogSource(client, _logger);
            await foreach (var obj in signInSource.ReadAsync(scope, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // License-assignment stream. Joins /subscribedSkus (pool inventory) with each
        // user's assignedLicenses and emits one ConnectorObject per (user, SKU). The IC
        // sink routes "license" batches to /api/objects/licenses/bulk. Least-priv
        // scopes: Organization.Read.All + User.Read.All; a 403 warns and yields nothing.
        if (string.Equals(objectClass, EntraLicenseSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            var licenseSource = new EntraLicenseSource(client, _logger);
            await foreach (var obj in licenseSource.ReadAsync(scope, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // Enterprise-app role-assignment stream. Pages service principals then each
        // app's appRoleAssignedTo and emits one ConnectorObject per assignment. The IC
        // sink routes "approleassignment" batches to /api/objects/app-role-assignments/bulk.
        // Least-priv scopes: Application.Read.All + Directory.Read.All; a 403 on the SP
        // listing aborts, a 403 on one app skips that app.
        // INTUNE-READ-01: the Intune classes, and MFA-REGISTRATION-01. No delta endpoints: full read each run.
        if (IntuneSource.Handles(objectClass) || EntraProtectionSource.Handles(objectClass) ||
            string.Equals(objectClass, EntraMfaRegistrationSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            var stream = IntuneSource.Handles(objectClass)
                ? new IntuneSource(client, _logger).ReadAsync(objectClass, cancellationToken)
                : EntraProtectionSource.Handles(objectClass)
                    ? new EntraProtectionSource(client, _logger).ReadAsync(objectClass, scope, cancellationToken)
                    : new EntraMfaRegistrationSource(client, _logger).ReadAsync(cancellationToken);
            await foreach (var obj in stream)
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        if (string.Equals(objectClass, EntraAppRoleSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            var appRoleSource = new EntraAppRoleSource(client, _logger);
            await foreach (var obj in appRoleSource.ReadAsync(scope, cancellationToken))
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // Directory object types beyond User/Group. These already have attribute
        // templates (AttributeTemplateCatalog) and are advertised by
        // SyncProjectGenerator (EntraFull/EntraSecurity) but were previously
        // falling through to the User enumeration. Each routes to a dedicated
        // enumerator that pages the matching Graph collection and emits
        // ObjectClass = the generator's exact native string.
        var directoryStream = DispatchDirectoryClass(objectClass, client, filter, pageSize, cancellationToken);
        if (directoryStream is not null)
        {
            await foreach (var obj in directoryStream)
            {
                if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
                emitted++;
                yield return obj;
            }
            yield break;
        }

        // Only "user" remains after EnsureSupportedObjectClass.
        await foreach (var obj in EnumerateUsersAsync(client, filter, pageSize, cancellationToken))
        {
            if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value) yield break;
            emitted++;
            yield return obj;
        }
    }

    /// <summary>
    /// Routes the 8 extended Entra directory object classes to their dedicated
    /// enumerator. Returns null when objectClass is none of them (caller falls
    /// through to the User default). Matching is OrdinalIgnoreCase against the
    /// generator's native strings; the emitted ObjectClass preserves the
    /// generator's exact camelCase (e.g. "servicePrincipal", "oAuth2PermissionGrant")
    /// so the wizard &lt;select&gt; binds without crashing.
    /// </summary>
    private IAsyncEnumerable<ConnectorObject>? DispatchDirectoryClass(
        string objectClass, GraphServiceClient client, string? filter, int pageSize,
        CancellationToken cancellationToken)
    {
        if (string.Equals(objectClass, "application", StringComparison.OrdinalIgnoreCase))
            return EnumerateApplicationsAsync(client, filter, pageSize, cancellationToken);
        if (string.Equals(objectClass, "servicePrincipal", StringComparison.OrdinalIgnoreCase))
            return EnumerateServicePrincipalsAsync(client, filter, pageSize, cancellationToken);
        if (string.Equals(objectClass, "directoryRole", StringComparison.OrdinalIgnoreCase))
            return EnumerateDirectoryRolesAsync(client, filter, pageSize, cancellationToken);
        if (string.Equals(objectClass, "device", StringComparison.OrdinalIgnoreCase))
            return EnumerateDevicesAsync(client, filter, pageSize, cancellationToken);
        if (string.Equals(objectClass, "administrativeUnit", StringComparison.OrdinalIgnoreCase))
            return EnumerateAdministrativeUnitsAsync(client, filter, pageSize, cancellationToken);
        if (string.Equals(objectClass, "conditionalAccessPolicy", StringComparison.OrdinalIgnoreCase))
            return EnumerateConditionalAccessPoliciesAsync(client, pageSize, cancellationToken);
        if (string.Equals(objectClass, "oAuth2PermissionGrant", StringComparison.OrdinalIgnoreCase))
            return EnumerateOAuth2PermissionGrantsAsync(client, filter, pageSize, cancellationToken);
        if (string.Equals(objectClass, "domain", StringComparison.OrdinalIgnoreCase))
            return EnumerateDomainsAsync(client, cancellationToken);
        return null;
    }

    /// <summary>
    /// Phase 4: enumerate all users with $expand=manager($select=id). Emits one
    /// ConnectorObject per user containing only {id, objectGuid, manager?}. Users
    /// with no manager get `manager=null` so the sink can choose to clear; users
    /// with a manager get the manager's objectId. Cheaper than the full user
    /// enumeration because we strip the select to just identity-shaped fields.
    /// </summary>
    private async IAsyncEnumerable<ConnectorObject> EnumerateManagerRefreshAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var page = await client.Users.GetAsync(req =>
        {
            req.QueryParameters.Top = pageSize;
            req.QueryParameters.Select = new[] { "id", "userPrincipalName" };
            req.QueryParameters.Expand = new[] { "manager($select=id)" };
            if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
        }, cancellationToken);

        while (page?.Value != null)
        {
            foreach (var u in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(u.Id)) continue;
                var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id"] = u.Id,
                    ["objectGuid"] = u.Id
                };
                if (!string.IsNullOrEmpty(u.UserPrincipalName)) attrs["userPrincipalName"] = u.UserPrincipalName;
                attrs["manager"] = u.Manager is { Id: { Length: > 0 } mid } ? (object?)mid : null;
                yield return new ConnectorObject
                {
                    SourceId = u.Id,
                    ObjectClass = "User",
                    Attributes = attrs
                };
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Users.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Phase 4: per-group membership enumeration. For each enumerated group we
    /// fetch the full member list (cheap for incremental visibility — Graph has
    /// /groups/{id}/members/delta but its cursor would have to be persisted per-
    /// group, requiring a multi-cursor schema). We picked the simpler full-replace
    /// path here: each yielded group carries `members` so the existing sink
    /// reconciliation logic works unchanged.
    /// </summary>
    private async IAsyncEnumerable<ConnectorObject> EnumerateGroupMembershipsAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var page = await client.Groups.GetAsync(req =>
        {
            req.QueryParameters.Top = pageSize;
            req.QueryParameters.Select = new[] { "id", "displayName" };
            if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
        }, cancellationToken);

        while (page?.Value != null)
        {
            foreach (var g in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(g.Id)) continue;

                var members = await TryGetGroupMembersAsync(client, g.Id, cancellationToken);
                var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id"] = g.Id,
                    ["objectGuid"] = g.Id,
                    ["members"] = members
                };
                if (!string.IsNullOrEmpty(g.DisplayName)) attrs["displayName"] = g.DisplayName;
                yield return new ConnectorObject
                {
                    SourceId = g.Id,
                    ObjectClass = "Group",
                    Attributes = attrs
                };
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Groups.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Phase 3 incremental enumeration. When cursor is null we initiate a fresh
    /// delta call; Graph returns a deltaLink on the LAST page which we capture
    /// via the watermark holder and persist for the next run. When cursor is
    /// present we resume with WithUrl(cursor.Token).
    ///
    /// Delta has a hard restriction: $select limits, $expand=manager unavailable,
    /// $filter unsupported beyond a small whitelist. We accept the reduced
    /// fidelity in exchange for incremental — a periodic full ReadAsync can be
    /// scheduled separately to backfill the omitted attributes.
    /// </summary>
    public Task<SyncEnumerationResult> EnumerateAsync(
        string objectClass,
        SyncProjectScope scope,
        SyncCursor? cursor,
        CancellationToken cancellationToken)
    {
        EnsureSupportedObjectClass(objectClass);
        var holder = new DeltaLinkHolder();
        var isIncremental = cursor is not null && !string.IsNullOrWhiteSpace(cursor.Token);
        // Complete-read sentinel. Starts FALSE. The drain-wrapper below flips it true
        // ONLY after the inner stream falls off its natural terminus with no exception
        // and no cancellation. A throw or a cancellation never reaches the set-site, so
        // the orchestrator never tombstones (and the membership second pass never
        // mis-reports) against a partial read. Mirrors ActiveDirectorySource.ReadCompletion.
        var completion = new ReadCompletion();
        IAsyncEnumerable<ConnectorObject> stream;

        if (GraphCollections.IsGraphClass(objectClass))
        {
            // GRAPH-COLLECTION-01: no delta; a full read each run, complete only when the reader reached the last page.
            return EnumerateGraphCollectionAsync(objectClass, scope, cancellationToken);
        }
        if (string.Equals(objectClass, "Group", StringComparison.OrdinalIgnoreCase))
        {
            stream = EnumerateGroupsDeltaAsync(cursor?.Token, holder, cancellationToken);
        }
        else if (string.Equals(objectClass, M365UsageReportSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            // Usage reports have no delta endpoint — always full-read, never advertise a cursor.
            return EnumerateFullForExtendedClassAsync(objectClass, scope, cancellationToken);
        }
        else if (string.Equals(objectClass, EntraSignInLogSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            // Sign-in events have no delta endpoint — windowed full-read each run,
            // never advertise a cursor (the windowed read is the incremental story).
            return EnumerateFullForExtendedClassAsync(objectClass, scope, cancellationToken);
        }
        else if (string.Equals(objectClass, EntraLicenseSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            // License assignments have no delta endpoint — full-read each run (the IC
            // ingest upserts in place), never advertise a cursor.
            return EnumerateFullForExtendedClassAsync(objectClass, scope, cancellationToken);
        }
        else if (IntuneSource.Handles(objectClass) || EntraProtectionSource.Handles(objectClass) ||
                 string.Equals(objectClass, EntraMfaRegistrationSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            // Intune collections, the registration report, risky users and the audit log have no delta endpoint:
            // full (or windowed) read, no cursor.
            return EnumerateFullForExtendedClassAsync(objectClass, scope, cancellationToken);
        }
        else if (string.Equals(objectClass, EntraAppRoleSource.ObjectClassName, StringComparison.OrdinalIgnoreCase))
        {
            // App-role assignments have no delta endpoint — full-read each run (the IC
            // ingest is idempotent on assignment id), never advertise a cursor.
            return EnumerateFullForExtendedClassAsync(objectClass, scope, cancellationToken);
        }
        else if (IsExtendedDirectoryClass(objectClass))
        {
            // The 8 extended directory classes do not implement delta cursors in
            // this connector. directoryRole / conditionalAccessPolicy /
            // oAuth2PermissionGrant / domain have NO Graph delta endpoint at all;
            // application / servicePrincipal / device / administrativeUnit do but
            // we deliberately full-read each run rather than persist 8 separate
            // cursors now. Route the delta path to the same full enumerator and
            // never advertise a new cursor (IsIncremental stays false).
            return EnumerateFullForExtendedClassAsync(objectClass, scope, cancellationToken);
        }
        else
        {
            stream = EnumerateUsersDeltaAsync(cursor?.Token, holder, cancellationToken);
        }

        return Task.FromResult(new SyncEnumerationResult
        {
            // The delta enumerators yield-break only at their natural terminus (delta
            // link reached or empty next link) or propagate a throw; they have no
            // MaxObjects truncation, so a clean full drain is a complete read.
            Objects = DrainWithCompletionAsync(stream, completion, cancellationToken),
            ResolveNewCursor = () => string.IsNullOrEmpty(holder.DeltaLink)
                ? null
                : new SyncCursor { Token = holder.DeltaLink! },
            IsIncremental = isIncremental,
            WasCompleteRead = () => completion.IsComplete
        });
    }

    /// <summary>
    /// Mutable complete-read flag threaded through the chosen enumerator. Defaults to
    /// FALSE; only the natural terminus of the active read path sets it true. A throw
    /// or a cancellation propagates out of the drain-wrapper before the set-site, so
    /// the flag faithfully reports a clean, full drain — the precondition the
    /// orchestrator requires before any delete-delta. Mirrors AD's ReadCompletion.
    /// </summary>
    private sealed class ReadCompletion
    {
        public bool IsComplete { get; set; }
    }

    /// <summary>
    /// Wraps an inner object stream that has NO MaxObjects truncation (the delta
    /// enumerators) and flips <paramref name="completion"/> true ONLY after it drains
    /// to its natural end. If the inner stream throws or the consumer cancels, the
    /// set-site is never reached and the flag stays false.
    /// </summary>
    private static async IAsyncEnumerable<ConnectorObject> DrainWithCompletionAsync(
        IAsyncEnumerable<ConnectorObject> inner,
        ReadCompletion completion,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var obj in inner.WithCancellation(cancellationToken))
            yield return obj;
        completion.IsComplete = true;
    }

    /// <summary>
    /// Wraps the full-read stream (which routes through <see cref="ReadAsync"/> and so
    /// CAN truncate on scope.MaxObjects) and flips <paramref name="completion"/> true
    /// only when the read drained naturally AND was not truncated by the cap. A
    /// MaxObjects truncation inside ReadAsync is a clean yield-break that would
    /// otherwise look like a natural end, so count emitted objects and treat hitting
    /// the cap as a truncated (incomplete) read — mirroring AD's MaxObjects handling.
    /// </summary>
    private static async IAsyncEnumerable<ConnectorObject> DrainFullWithCompletionAsync(
        IAsyncEnumerable<ConnectorObject> inner,
        SyncProjectScope scope,
        ReadCompletion completion,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long emitted = 0;
        await foreach (var obj in inner.WithCancellation(cancellationToken))
        {
            emitted++;
            yield return obj;
        }
        var truncated = scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value;
        if (!truncated)
            completion.IsComplete = true;
    }

    /// <summary>
    /// True for the 8 directory classes that have no delta implementation here
    /// and must be full-read on every run.
    /// </summary>
    internal static bool IsExtendedDirectoryClass(string objectClass) =>
        string.Equals(objectClass, "application", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "servicePrincipal", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "directoryRole", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "device", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "administrativeUnit", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "conditionalAccessPolicy", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "oAuth2PermissionGrant", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(objectClass, "domain", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GRAPH-COLLECTION-01: a Graph collection step. The read is complete only when the reader reached the last page
    /// and the run did not stop it at MaxObjects: a refused read (403, missing licence) emits nothing and is NOT
    /// complete, so delete-detection never removes what IdentityCenter already holds because of it.
    /// </summary>
    private async Task<SyncEnumerationResult> EnumerateGraphCollectionAsync(
        string objectClass, SyncProjectScope scope, CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync();
        var read = NewGraphCollectionRead(client, objectClass, scope, out var reader, out var spec);
        var completion = new ReadCompletion();
        // Security review: a filtered read, or a path of the step's own, is never the whole collection, so nothing it
        // did not see is treated as deleted.
        var whole = GraphCollections.IsWholeCatalogRead(objectClass, spec);
        return new SyncEnumerationResult
        {
            Objects = DrainFullWithCompletionAsync(read, scope, completion, cancellationToken),
            ResolveNewCursor = () => null,
            IsIncremental = false,
            WasCompleteRead = () => whole && completion.IsComplete && reader.Complete
        };
    }

    /// <summary>
    /// Resolves what the step reads (its own settings, else the catalog) and starts the reader. A step whose path is
    /// missing or refused throws with the reason, so it fails visibly instead of reading nothing.
    /// </summary>
    private IAsyncEnumerable<ConnectorObject> NewGraphCollectionRead(
        GraphServiceClient client, string objectClass, SyncProjectScope scope, out GraphCollectionReader reader,
        out GraphCollectionSpec spec)
    {
        spec = GraphCollections.Resolve(objectClass, scope.StepConfiguration, out var error)
               ?? throw new InvalidOperationException(error);
        var entry = GraphCollections.Find(objectClass);
        var scopeHint = entry?.Scope ?? "the permission this Graph path needs";
        reader = new GraphCollectionReader(client, _logger);
        return reader.ReadAsync(objectClass, spec, scopeHint, CancellationToken.None, entry?.Licence);
    }

    /// <summary>
    /// Delta-path entry for the extended directory classes: defers to the full
    /// ReadAsync enumeration and reports IsIncremental=false with no new cursor.
    /// </summary>
    private Task<SyncEnumerationResult> EnumerateFullForExtendedClassAsync(
        string objectClass, SyncProjectScope scope, CancellationToken cancellationToken)
    {
        var completion = new ReadCompletion();
        return Task.FromResult(new SyncEnumerationResult
        {
            Objects = DrainFullWithCompletionAsync(
                ReadAsync(objectClass, scope, cancellationToken), scope, completion, cancellationToken),
            ResolveNewCursor = () => null,
            IsIncremental = false,
            WasCompleteRead = () => completion.IsComplete
        });
    }

    public async Task<ConnectorTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var creds = await EntraIDCredentialReader.ReadAsync(_protector, _tenantId);
            if (creds is null)
                return new ConnectorTestResult { IsSuccessful = false, Message = "No 'entraid' credential stored." };

            var client = await CreateClientAsync();
            // Probe — get one user.
            var probe = await client.Users.GetAsync(req =>
            {
                req.QueryParameters.Top = 1;
                req.QueryParameters.Select = new[] { "id", "displayName" };
            }, cancellationToken);

            var sample = probe?.Value?.Count > 0 ? probe.Value[0].DisplayName : "(no users)";
            return new ConnectorTestResult
            {
                IsSuccessful = true,
                Message = $"Connected to tenant {creds.TenantId}. Sample: {sample}."
            };
        }
        catch (Exception ex)
        {
            return new ConnectorTestResult { IsSuccessful = false, Message = ex.Message };
        }
    }

    // ─── enumeration ──────────────────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> EnumerateUsersAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var page = await FirstUserPageAsync(client, pageSize, filter, cancellationToken);

        while (page?.Value != null)
        {
            foreach (var u in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ConvertUser(u);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Users.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// The first page of users. ENTRA-SYNC-FIDELITY-01: without Entra ID P1/P2 Graph refuses the WHOLE user read when
    /// signInActivity is selected, so users are read without the last sign-in time. ENTRA-READ-GAPS-01: when Microsoft
    /// answers that the wider list of fields is not valid (400) or not permitted (403, ENTRA-LEAVE-DATE-01), users are
    /// read with the fields read before it. Each
    /// step down is said in the run log; any other refusal is not hidden.
    /// </summary>
    private async Task<Microsoft.Graph.Models.UserCollectionResponse?> FirstUserPageAsync(
        GraphServiceClient client, int pageSize, string? filter, CancellationToken cancellationToken)
    {
        var withoutSignIn = false;
        var coreOnly = false;
        while (true)
        {
            var select = (coreOnly, withoutSignIn) switch
            {
                (false, false) => UserSelectFields,
                (false, true) => UserSelectFieldsWithoutSignIn,
                (true, false) => UserCoreFields,
                (true, true) => UserCoreDeltaFields
            };
            try
            {
                return await client.Users.GetAsync(req => ConfigureUserRead(req.QueryParameters, select, pageSize, filter), cancellationToken);
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (!withoutSignIn && IsPremiumLicenseMissing(ex))
            {
                const string reason = "the tenant has no Microsoft Entra ID P1 or P2 licence, so users are read without their last sign-in time";
                _logger.LogWarning("EntraID: {Reason}", reason);
                await SourceRunLogContext.LogAsync("Warning", $"EntraID: {reason}.");
                withoutSignIn = true;
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (!coreOnly && UserFieldListRefused(ex))
            {
                await WiderListRefusedAsync("user", ex);
                coreOnly = true;
            }
        }
    }

    // ENTRA-LEAVE-DATE-01: the wider user list holds the leave date and the custom security attributes, which need their
    // own permissions. A tenant that has not granted them is refused with 403, not 400, so the user read steps down on
    // either. A refusal of the fields read before is still not hidden: the second read fails as it always did.
    internal static bool UserFieldListRefused(Microsoft.Graph.Models.ODataErrors.ODataError ex) => ex.ResponseStatusCode is 400 or 403;

    private async Task WiderListRefusedAsync(string objectClass, Microsoft.Graph.Models.ODataErrors.ODataError ex)
    {
        var reason = $"Microsoft refused the wider list of fields for {objectClass} ({ex.Error?.Code ?? "400"}: {ex.Error?.Message ?? ex.Message}), so it is read with the fields read before";
        _logger.LogWarning("EntraID: {Reason}", reason);
        await SourceRunLogContext.LogAsync("Warning", $"EntraID: {reason}.");
    }

    private static void ConfigureUserRead(
        Microsoft.Graph.Users.UsersRequestBuilder.UsersRequestBuilderGetQueryParameters q,
        string[] select, int pageSize, string? filter)
    {
        q.Top = pageSize;
        q.Select = select;
        q.Expand = new[] { "manager($select=id)" };
        if (!string.IsNullOrWhiteSpace(filter)) q.Filter = filter;
    }

    private async IAsyncEnumerable<ConnectorObject> EnumerateGroupsAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        GroupCollectionResponse? page;
        try
        {
            page = await client.Groups.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = GroupSelectFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken);
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (ex.ResponseStatusCode == 400)
        {
            await WiderListRefusedAsync("group", ex);
            page = await client.Groups.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = GroupCoreFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken);
        }

        var ownerState = new OwnerFetchState();
        while (page?.Value != null)
        {
            foreach (var g in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var members = await TryGetGroupMembersAsync(client, g.Id, cancellationToken);
                var owners = await TryGetGroupOwnersAsync(client, g.Id, ownerState, cancellationToken);
                yield return ConvertGroup(g, members, owners);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Groups.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    // ─── extended directory object enumerators ────────────────────────────
    // Each pages the matching Graph collection, projects ONLY the template
    // attributes ($select), and emits ObjectClass = the generator's native
    // camelCase string. A per-class 403 (missing app-registration scope) is
    // swallowed with a clear WARNING and yields nothing rather than failing the
    // whole run; any non-403 Graph error propagates.

    private async IAsyncEnumerable<ConnectorObject> EnumerateApplicationsAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ApplicationCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.Applications.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = ApplicationSelectFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            // ENTRA-READ-GAPS-01: the fields before the wider read, asked for when Microsoft refuses the wider list.
            () => client.Applications.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = ApplicationCoreFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            r => page = r, "application", "Application.Read.All"))
            yield break;

        var ownerState = new OwnerFetchState();
        var now = DateTimeOffset.UtcNow;
        while (page?.Value != null)
        {
            foreach (var a in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(a.Id)) continue;
                var owners = await TryGetOwnersAsync(
                    () => client.Applications[a.Id].Owners.GetAsync(req =>
                    {
                        req.QueryParameters.Top = 999;
                        req.QueryParameters.Select = EntraOwnerMetadata.OwnerSelect;
                    }, cancellationToken),
                    link => client.Applications[a.Id].Owners.WithUrl(link).GetAsync(cancellationToken: cancellationToken),
                    ownerState, "application", a.Id, "Application.Read.All");
                yield return ConvertApplication(a, owners, now);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Applications.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    private async IAsyncEnumerable<ConnectorObject> EnumerateServicePrincipalsAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ServicePrincipalCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.ServicePrincipals.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = ServicePrincipalSelectFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            // ENTRA-READ-GAPS-01: the fields before the wider read, asked for when Microsoft refuses the wider list.
            () => client.ServicePrincipals.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = ServicePrincipalCoreFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            r => page = r, "servicePrincipal", "Application.Read.All"))
            yield break;

        var ownerState = new OwnerFetchState();
        var now = DateTimeOffset.UtcNow;
        while (page?.Value != null)
        {
            foreach (var sp in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(sp.Id)) continue;
                var owners = await TryGetOwnersAsync(
                    () => client.ServicePrincipals[sp.Id].Owners.GetAsync(req =>
                    {
                        req.QueryParameters.Top = 999;
                        req.QueryParameters.Select = EntraOwnerMetadata.OwnerSelect;
                    }, cancellationToken),
                    link => client.ServicePrincipals[sp.Id].Owners.WithUrl(link).GetAsync(cancellationToken: cancellationToken),
                    ownerState, "servicePrincipal", sp.Id, "Application.Read.All");
                yield return ConvertServicePrincipal(sp, owners, now);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.ServicePrincipals.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    // Only ACTIVATED directory roles return rows from /directoryRoles.
    private async IAsyncEnumerable<ConnectorObject> EnumerateDirectoryRolesAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        DirectoryRoleCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.DirectoryRoles.GetAsync(req =>
            {
                req.QueryParameters.Select = DirectoryRoleSelectFields;
            }, cancellationToken),
            r => page = r, "directoryRole", "RoleManagement.Read.Directory"))
            yield break;

        while (page?.Value != null)
        {
            foreach (var r in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(r.Id)) continue;
                var members = await TryGetDirectoryRoleMembersAsync(client, r.Id, cancellationToken);
                yield return ConvertDirectoryRole(r, members);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.DirectoryRoles.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    private async IAsyncEnumerable<ConnectorObject> EnumerateDevicesAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        DeviceCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.Devices.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = DeviceSelectFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            // ENTRA-READ-GAPS-01: the fields before the wider read, asked for when Microsoft refuses the wider list.
            () => client.Devices.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = DeviceCoreFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            r => page = r, "device", "Device.Read.All"))
            yield break;

        // DEVICE-OWNERS-01: a device's registered owners (the person who joined or registered it), the same owner fields
        // apps carry, so IdentityCenter can show a person's devices. A refused owner read stamps nothing (unknown, not none).
        var ownerState = new OwnerFetchState();
        while (page?.Value != null)
        {
            foreach (var d in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(d.Id)) continue;
                var owners = await TryGetOwnersAsync(
                    () => client.Devices[d.Id].RegisteredOwners.GetAsync(req =>
                    {
                        req.QueryParameters.Top = 999;
                        req.QueryParameters.Select = EntraOwnerMetadata.OwnerSelect;
                    }, cancellationToken),
                    link => client.Devices[d.Id].RegisteredOwners.WithUrl(link).GetAsync(cancellationToken: cancellationToken),
                    ownerState, "device", d.Id, "Device.Read.All");
                yield return ConvertDevice(d, owners);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Devices.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    // AdministrativeUnits hang off /directory, not the top-level client.
    private async IAsyncEnumerable<ConnectorObject> EnumerateAdministrativeUnitsAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        AdministrativeUnitCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.Directory.AdministrativeUnits.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = AdministrativeUnitSelectFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            r => page = r, "administrativeUnit", "AdministrativeUnit.Read.All"))
            yield break;

        while (page?.Value != null)
        {
            foreach (var au in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(au.Id)) continue;
                yield return ConvertAdministrativeUnit(au);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Directory.AdministrativeUnits.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    private async IAsyncEnumerable<ConnectorObject> EnumerateConditionalAccessPoliciesAsync(
        GraphServiceClient client, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ConditionalAccessPolicyCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.Identity.ConditionalAccess.Policies.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = ConditionalAccessPolicySelectFields;
            }, cancellationToken),
            r => page = r, "conditionalAccessPolicy", "Policy.Read.All"))
            yield break;

        while (page?.Value != null)
        {
            foreach (var p in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(p.Id)) continue;
                yield return ConvertConditionalAccessPolicy(p);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Identity.ConditionalAccess.Policies.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    private async IAsyncEnumerable<ConnectorObject> EnumerateOAuth2PermissionGrantsAsync(
        GraphServiceClient client, string? filter, int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        OAuth2PermissionGrantCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.Oauth2PermissionGrants.GetAsync(req =>
            {
                req.QueryParameters.Top = pageSize;
                req.QueryParameters.Select = OAuth2PermissionGrantSelectFields;
                if (!string.IsNullOrWhiteSpace(filter)) req.QueryParameters.Filter = filter;
            }, cancellationToken),
            r => page = r, "oAuth2PermissionGrant", "Directory.Read.All"))
            yield break;

        while (page?.Value != null)
        {
            foreach (var g in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(g.Id)) continue;
                yield return ConvertOAuth2PermissionGrant(g);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Oauth2PermissionGrants.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    // Domain's id IS the domain name (Graph keys domains by name). No $top/$filter
    // — the domains collection is small and unpaged in practice.
    private async IAsyncEnumerable<ConnectorObject> EnumerateDomainsAsync(
        GraphServiceClient client,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        DomainCollectionResponse? page = null;
        if (!await TryFirstPageAsync(
            () => client.Domains.GetAsync(req =>
            {
                req.QueryParameters.Select = DomainSelectFields;
            }, cancellationToken),
            () => client.Domains.GetAsync(req =>
            {
                req.QueryParameters.Select = DomainCoreFields;
            }, cancellationToken),
            r => page = r, "domain", "Domain.Read.All"))
            yield break;

        while (page?.Value != null)
        {
            foreach (var d in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(d.Id)) continue;
                yield return ConvertDomain(d);
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Domains.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Runs the first-page Graph fetch and assigns the result via <paramref name="assign"/>.
    /// Returns true if the caller should continue paging. A 403 / Forbidden /
    /// Authorization_RequestDenied ODataError (app registration lacks the scope)
    /// is logged at Warning with the scope hint and returns false (yield nothing);
    /// any other error propagates. Never logs token/secret material.
    /// </summary>
    /// <summary>
    /// ENTRA-READ-GAPS-01: the first page with the wider list of fields, and with the fields read before it when
    /// Microsoft answers that the wider list is not valid (400). One field the directory will not give must not cost
    /// the whole class; the run log names the class so the list can be corrected.
    /// </summary>
    private async Task<bool> TryFirstPageAsync<TResponse>(
        Func<Task<TResponse?>> fetch, Func<Task<TResponse?>> fetchCoreFields, Action<TResponse?> assign,
        string objectClass, string scopeHint)
    {
        try
        {
            return await TryFirstPageAsync(fetch, assign, objectClass, scopeHint);
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (ex.ResponseStatusCode == 400)
        {
            var reason = $"Microsoft refused the wider list of fields for {objectClass} ({ex.Error?.Code ?? "400"}: {ex.Error?.Message ?? ex.Message}), so it is read with the fields read before";
            _logger.LogWarning("EntraID: {Reason}", reason);
            await SourceRunLogContext.LogAsync("Warning", $"EntraID: {reason}.");
            return await TryFirstPageAsync(fetchCoreFields, assign, objectClass, scopeHint);
        }
    }

    private async Task<bool> TryFirstPageAsync<TResponse>(
        Func<Task<TResponse?>> fetch, Action<TResponse?> assign,
        string objectClass, string scopeHint)
    {
        try
        {
            assign(await fetch());
            return true;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (IsForbidden(ex))
        {
            _logger.LogWarning(
                "EntraID: skipping class {ObjectClass}: {Reason} (403)",
                objectClass, RefusalReason(ex, scopeHint));
            await SkipToRunLogAsync(objectClass, RefusalReason(ex, scopeHint));
            return false;
        }
    }


    private async IAsyncEnumerable<ConnectorObject> EnumerateUsersDeltaAsync(
        string? deltaLink,
        DeltaLinkHolder holder,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync();
        Microsoft.Graph.Users.Delta.DeltaGetResponse? page;

        if (!string.IsNullOrWhiteSpace(deltaLink))
        {
            page = await client.Users.Delta.WithUrl(deltaLink).GetAsDeltaGetResponseAsync(cancellationToken: cancellationToken);
        }
        else
        {
            try
            {
                page = await client.Users.Delta.GetAsDeltaGetResponseAsync(req =>
                {
                    req.QueryParameters.Select = UserDeltaSelectFields;
                }, cancellationToken);
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (UserFieldListRefused(ex))
            {
                // ENTRA-READ-GAPS-01: the changes read keeps the fields read before when Microsoft refuses the wider list.
                await WiderListRefusedAsync("user", ex);
                page = await client.Users.Delta.GetAsDeltaGetResponseAsync(req =>
                {
                    req.QueryParameters.Select = UserCoreDeltaFields;
                }, cancellationToken);
            }
        }

        while (page?.Value != null)
        {
            foreach (var u in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ConvertUserDelta(u);
            }

            // Last page in delta sequence carries deltaLink; intermediate pages carry nextLink.
            if (!string.IsNullOrEmpty(page.OdataDeltaLink))
            {
                holder.DeltaLink = page.OdataDeltaLink;
                yield break;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Users.Delta.WithUrl(page.OdataNextLink).GetAsDeltaGetResponseAsync(cancellationToken: cancellationToken);
        }
    }

    private async IAsyncEnumerable<ConnectorObject> EnumerateGroupsDeltaAsync(
        string? deltaLink,
        DeltaLinkHolder holder,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync();
        Microsoft.Graph.Groups.Delta.DeltaGetResponse? page;

        if (!string.IsNullOrWhiteSpace(deltaLink))
        {
            page = await client.Groups.Delta.WithUrl(deltaLink).GetAsDeltaGetResponseAsync(cancellationToken: cancellationToken);
        }
        else
        {
            try
            {
                page = await client.Groups.Delta.GetAsDeltaGetResponseAsync(req =>
                {
                    req.QueryParameters.Select = GroupDeltaSelectFields;
                }, cancellationToken);
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (ex.ResponseStatusCode == 400)
            {
                await WiderListRefusedAsync("group", ex);
                page = await client.Groups.Delta.GetAsDeltaGetResponseAsync(req =>
                {
                    req.QueryParameters.Select = GroupCoreDeltaFields;
                }, cancellationToken);
            }
        }

        var ownerState = new OwnerFetchState();
        while (page?.Value != null)
        {
            foreach (var g in page.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Delta surfaces members as a changing list (member@delta) but the SDK
                // collapses it, so fetch the live roster per group (N+1, mirrors the
                // legacy full path) to stamp attrs["members"] for membership capture.
                // Removed/tombstoned groups are being deleted — skip the member fetch.
                var removed = IsRemoved(g.AdditionalData);
                var members = removed
                    ? new List<string>()
                    : await TryGetGroupMembersAsync(client, g.Id, cancellationToken);
                var owners = removed
                    ? null
                    : await TryGetGroupOwnersAsync(client, g.Id, ownerState, cancellationToken);
                yield return ConvertGroupDelta(g, members, owners);
            }

            if (!string.IsNullOrEmpty(page.OdataDeltaLink))
            {
                holder.DeltaLink = page.OdataDeltaLink;
                yield break;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await client.Groups.Delta.WithUrl(page.OdataNextLink).GetAsDeltaGetResponseAsync(cancellationToken: cancellationToken);
        }
    }

    private static async Task<List<string>> TryGetGroupMembersAsync(
        GraphServiceClient client, string? groupId, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        if (string.IsNullOrEmpty(groupId)) return ids;
        try
        {
            var page = await client.Groups[groupId].Members.GetAsync(req =>
            {
                req.QueryParameters.Top = 999;
                req.QueryParameters.Select = new[] { "id" };
            }, cancellationToken);
            while (page?.Value != null)
            {
                foreach (var m in page.Value)
                    if (!string.IsNullOrEmpty(m.Id)) ids.Add(m.Id);
                if (string.IsNullOrEmpty(page.OdataNextLink)) break;
                page = await client.Groups[groupId].Members.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
            }
        }
        catch { /* swallow — membership is best-effort */ }
        return ids;
    }

    // Directory-role holders (the role is the container). Returns null when the fetch FAILED
    // (403 / throttle) so the converter can emit NO memberCount and IC reads the role as "not
    // collected yet" — never a false "no holders" for what may be a populated privileged role. A
    // non-null empty list is a genuine zero. Unlike a group's best-effort empty, a role's holders
    // are crown-jewel data: hiding them behind a swallowed error is the wrong direction to fail.
    private static async Task<List<string>?> TryGetDirectoryRoleMembersAsync(
        GraphServiceClient client, string? roleId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(roleId)) return new List<string>();
        var ids = new List<string>();
        try
        {
            var page = await client.DirectoryRoles[roleId].Members.GetAsync(req =>
            {
                req.QueryParameters.Top = 999;
                req.QueryParameters.Select = new[] { "id" };
            }, cancellationToken);
            while (page?.Value != null)
            {
                foreach (var m in page.Value)
                    if (!string.IsNullOrEmpty(m.Id)) ids.Add(m.Id);
                if (string.IsNullOrEmpty(page.OdataNextLink)) break;
                page = await client.DirectoryRoles[roleId].Members.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: cancellationToken);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        return ids;
    }

    /// <summary>
    /// Per-enumeration owner-fetch guard: the first 403 on an owners collection, or
    /// <see cref="MaxConsecutiveFailures"/> non-403 Graph errors in a row (throttling),
    /// disables further owner fetches for that class — one warning, not one per object.
    /// </summary>
    private sealed class OwnerFetchState
    {
        public const int MaxConsecutiveFailures = 5;
        public bool Disabled { get; set; }
        public int ConsecutiveFailures { get; set; }
    }

    private Task<IReadOnlyList<GraphDirectoryObject>?> TryGetGroupOwnersAsync(
        GraphServiceClient client, string? groupId, OwnerFetchState state, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(groupId)) return Task.FromResult<IReadOnlyList<GraphDirectoryObject>?>(null);
        return TryGetOwnersAsync(
            () => client.Groups[groupId].Owners.GetAsync(req =>
            {
                req.QueryParameters.Top = 999;
                req.QueryParameters.Select = EntraOwnerMetadata.OwnerSelect;
            }, cancellationToken),
            link => client.Groups[groupId].Owners.WithUrl(link).GetAsync(cancellationToken: cancellationToken),
            state, "group", groupId, "Group.Read.All");
    }

    /// <summary>
    /// Pages an /owners collection. Null means the fetch did not happen (403, already
    /// forbidden this run, or a Graph error on this object) so the converter stamps
    /// nothing rather than a false ownerCount=0. Never logs token/secret material.
    /// </summary>
    private async Task<IReadOnlyList<GraphDirectoryObject>?> TryGetOwnersAsync(
        Func<Task<DirectoryObjectCollectionResponse?>> fetchFirst,
        Func<string, Task<DirectoryObjectCollectionResponse?>> fetchNext,
        OwnerFetchState state, string objectClass, string objectId, string scopeHint)
    {
        if (state.Disabled) return null;
        var owners = new List<GraphDirectoryObject>();
        try
        {
            var page = await fetchFirst();
            while (page?.Value != null)
            {
                owners.AddRange(page.Value);
                if (string.IsNullOrEmpty(page.OdataNextLink)) break;
                page = await fetchNext(page.OdataNextLink);
            }
            state.ConsecutiveFailures = 0;
            return owners;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (IsForbidden(ex))
        {
            state.Disabled = true;
            _logger.LogWarning(
                "EntraID: owners not collected for class {ObjectClass} — app registration lacks scope {Scope} (403)",
                objectClass, scopeHint);
            return null;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex)
        {
            var code = ex.Error?.Code ?? ex.ResponseStatusCode.ToString();
            if (++state.ConsecutiveFailures >= OwnerFetchState.MaxConsecutiveFailures)
            {
                state.Disabled = true;
                _logger.LogWarning(
                    "EntraID: owners not collected for the rest of class {ObjectClass} — {Count} consecutive Graph errors (last: {Code})",
                    objectClass, state.ConsecutiveFailures, code);
            }
            else
            {
                _logger.LogWarning(
                    "EntraID: owners fetch failed for {ObjectClass} {ObjectId}: {Code}",
                    objectClass, objectId, code);
            }
            return null;
        }
    }

    // ─── converters (parity with IC GraphQueryService) ────────────────────

    internal static readonly string[] UserCoreFields = new[]
    {
        "id", "displayName", "userPrincipalName", "mail", "givenName", "surname",
        "department", "jobTitle", "companyName", "officeLocation",
        "mobilePhone", "businessPhones", "streetAddress", "city", "state",
        "postalCode", "country", "employeeId", "employeeType",
        "accountEnabled", "onPremisesSamAccountName", "onPremisesDistinguishedName",
        "onPremisesImmutableId", "onPremisesSyncEnabled",
        "createdDateTime", "mailNickname", "proxyAddresses", "faxNumber",
        // ENTRA-USER-FIELDS-01: guest or member and how the account came to be, where it is licensed,
        // the HR dates and organisation, and the fifteen extension attributes. All are readable with
        // User.Read.All. employeeLeaveDateTime is left out on purpose: it needs
        // User-LifeCycleInfo.Read.All, and a $select the app may not read fails the whole user read.
        "userType", "externalUserState", "creationType", "usageLocation", "preferredLanguage",
        "employeeHireDate", "employeeOrgData", "lastPasswordChangeDateTime", "onPremisesExtensionAttributes",
        // signInActivity requires the AuditLog.Read.All app scope (consented) and
        // Entra ID P1+ — if the scope were missing Graph 403s the whole user read.
        "signInActivity"
    };

    // ENTRA-READ-GAPS-01 (Jacob 2026-12-25: "compare to what microsoft uses"): what Microsoft documents for a user and
    // the sync did not ask for, readable with User.Read.All. Left out on purpose: the profile fields Microsoft serves
    // one person at a time (aboutMe, birthday, skills, interests, schools, pastProjects, responsibilities, mySite),
    // mailboxSettings (Microsoft serves it one person at a time) and passwordProfile (never read). employeeLeaveDateTime
    // and customSecurityAttributes are read since ENTRA-LEAVE-DATE-01, once their permissions were granted.
    internal static readonly string[] UserMoreFields = new[]
    {
        "otherMails", "identities", "passwordPolicies", "onPremisesLastSyncDateTime", "onPremisesDomainName",
        "onPremisesUserPrincipalName", "onPremisesSecurityIdentifier", "securityIdentifier", "imAddresses", "ageGroup",
        "preferredDataLocation", "externalUserStateChangeDateTime", "signInSessionsValidFromDateTime",
        "assignedLicenses", "licenseAssignmentStates", "onPremisesProvisioningErrors", "serviceProvisioningErrors",
        // ENTRA-LEAVE-DATE-01 (2026-12-26): User-LifeCycleInfo.Read.All is granted now, and CustomSecAttributeAssignment
        // was already. Among the wider fields, so a tenant that has not granted them still reads its people.
        "employeeLeaveDateTime", "customSecurityAttributes"
    };

    internal static readonly string[] UserSelectFields = UserCoreFields.Concat(UserMoreFields).ToArray();

    /// <summary>The fields read before ENTRA-READ-GAPS-01 without the sign-in time: the last list a user read falls back to.</summary>
    internal static readonly string[] UserCoreDeltaFields = UserCoreFields.Where(f => f != "signInActivity").ToArray();

    // ENTRA-SYNC-FIDELITY-01: the delta read is the DEFAULT read (every project is incremental), so it must
    // carry the same fields as the full read. It used to keep only 15, so every incremental run dropped phones,
    // proxy addresses, user type, usage location, the password date and the extension attributes. Proven live on
    // 2026-12-20: /users/delta accepts every field below. Only signInActivity is left out: Graph rejects it on
    // delta (it flows on the full read, and only on tenants with Entra ID P1/P2).
    internal static readonly string[] UserDeltaSelectFields =
        UserSelectFields.Where(f => f != "signInActivity").ToArray();

    // The full read without signInActivity: used when the tenant has no Entra ID P1/P2 licence, where Graph
    // refuses the WHOLE user read if signInActivity is selected.
    internal static readonly string[] UserSelectFieldsWithoutSignIn = UserDeltaSelectFields;

    internal static readonly string[] GroupCoreFields = new[]
    {
        "id", "displayName", "description", "mail", "mailEnabled",
        "securityEnabled", "groupTypes", "createdDateTime",
        // ENTRA-GROUP-FACTS-01: whether the group can hold admin roles, and whether it is copied from Active Directory.
        // IdentityCenter decides from these what may be offered for request; the write gate still reads both live.
        "isAssignableToRole", "onPremisesSyncEnabled",
        "onPremisesSamAccountName", "onPremisesDistinguishedName",
        "proxyAddresses", "mailNickname"
    };

    // ENTRA-READ-GAPS-01: what Microsoft documents for a group and the sync did not ask for. Left out on purpose: the
    // ones Microsoft returns only when one group is read by itself (allowExternalSenders, autoSubscribeNewMembers,
    // hideFromAddressLists, hideFromOutlookClients, isSubscribedByMail, unseen counts), which a list read refuses.
    internal static readonly string[] GroupMoreFields = new[]
    {
        "visibility", "membershipRule", "membershipRuleProcessingState", "expirationDateTime", "renewedDateTime",
        "classification", "onPremisesLastSyncDateTime", "onPremisesDomainName", "onPremisesNetBiosName",
        "onPremisesSecurityIdentifier", "securityIdentifier", "preferredDataLocation", "preferredLanguage",
        "resourceProvisioningOptions", "resourceBehaviorOptions", "assignedLicenses", "assignedLabels",
        "onPremisesProvisioningErrors", "serviceProvisioningErrors", "theme"
    };

    internal static readonly string[] GroupSelectFields = GroupCoreFields.Concat(GroupMoreFields).ToArray();

    internal static readonly string[] GroupCoreDeltaFields = GroupCoreFields.Where(f => f != "onPremisesDistinguishedName").ToArray();

    // ENTRA-SYNC-FIDELITY-01: same fields as the full group read, so an incremental run keeps groupTypes,
    // createdDateTime and proxyAddresses. Proven live on 2026-12-20: /groups/delta rejects only
    // onPremisesDistinguishedName ("Invalid property").
    internal static readonly string[] GroupDeltaSelectFields =
        GroupSelectFields.Where(f => f != "onPremisesDistinguishedName").ToArray();

    // ─── extended directory $select sets (template attributes only) ────────
    // keyCredentials / passwordCredentials ARE selected on application and
    // servicePrincipal, but only their EXPIRY METADATA is emitted (keyId,
    // displayName, type, usage, start/endDateTime, customKeyIdentifier — see
    // EntraCredentialMetadata). KeyCredential.Key (the cert blob),
    // PasswordCredential.SecretText and PasswordCredential.Hint (secret prefix) are
    // never read, emitted, or logged.
    private static readonly string[] ApplicationCoreFields = new[]
    {
        "id", "displayName", "appId", "signInAudience", "publisherDomain",
        "description", "identifierUris", "tags", "createdDateTime",
        "passwordCredentials", "keyCredentials"
    };

    // ENTRA-READ-GAPS-01 (Jacob 2026-12-25: "compare to what microsoft uses"): what Microsoft documents for the class
    // and the sync did not ask for. All readable with the permission the class already needs.
    internal static readonly string[] ApplicationMoreFields = new[]
    {
        "requiredResourceAccess", "appRoles", "api", "web", "spa", "publicClient", "isFallbackPublicClient",
        "verifiedPublisher", "notes", "serviceManagementReference", "disabledByMicrosoftStatus",
        "groupMembershipClaims", "applicationTemplateId", "isDeviceOnlyAuthSupported", "samlMetadataUrl"
    };
    private static readonly string[] ApplicationSelectFields = ApplicationCoreFields.Concat(ApplicationMoreFields).ToArray();

    internal static readonly string[] ServicePrincipalMoreFields = new[]
    {
        "appRoleAssignmentRequired", "tags", "homepage", "loginUrl", "logoutUrl", "replyUrls", "notes",
        "notificationEmailAddresses", "preferredSingleSignOnMode", "verifiedPublisher", "disabledByMicrosoftStatus",
        "signInAudience", "description", "alternativeNames", "applicationTemplateId", "appRoles", "oauth2PermissionScopes"
    };
    private static string[] ServicePrincipalSelectFields => ServicePrincipalCoreFields.Concat(ServicePrincipalMoreFields).ToArray();

    private static readonly string[] ServicePrincipalCoreFields = new[]
    {
        "id", "displayName", "appId", "servicePrincipalType", "appDisplayName",
        "servicePrincipalNames", "accountEnabled",
        // NHI-FIRST-PARTY-01: the organisation that owns the application. Microsoft's own applications are owned by
        // Microsoft's tenant; IdentityCenter uses it to keep them out of the list of the organisation's own identities.
        "appOwnerOrganizationId",
        "passwordCredentials", "keyCredentials"
        // NOTE: createdDateTime (template WhenCreated) is not a property on the
        // Graph 5.61 ServicePrincipal model — omitted; template field stays unset.
    };

    private static readonly string[] DirectoryRoleSelectFields = new[]
    {
        "id", "displayName", "description", "roleTemplateId"
    };

    internal static readonly string[] DeviceMoreFields = new[]
    {
        "deviceOwnership", "enrollmentType", "enrollmentProfileName", "deviceCategory", "profileType", "isRooted",
        "mdmAppId", "complianceExpirationDateTime", "onPremisesSyncEnabled", "onPremisesLastSyncDateTime",
        "systemLabels", "deviceVersion"
    };
    private static string[] DeviceSelectFields => DeviceCoreFields.Concat(DeviceMoreFields).ToArray();

    private static readonly string[] DeviceCoreFields = new[]
    {
        "id", "displayName", "deviceId", "operatingSystem", "operatingSystemVersion",
        "trustType", "managementType", "manufacturer", "model",
        "isManaged", "isCompliant", "accountEnabled",
        // The Graph device entity has no lastSignInDateTime / createdDateTime; its
        // approximateLastSignInDateTime / registrationDateTime are emitted under the
        // template's names (lastSignInDateTime → LastLogonTimestamp, createdDateTime →
        // WhenCreated) so the existing mappings land them.
        "approximateLastSignInDateTime", "registrationDateTime"
    };

    private static readonly string[] AdministrativeUnitSelectFields = new[]
    {
        "id", "displayName", "description", "visibility"
    };

    private static readonly string[] ConditionalAccessPolicySelectFields = new[]
    {
        "id", "displayName", "state", "createdDateTime", "modifiedDateTime"
    };

    private static readonly string[] OAuth2PermissionGrantSelectFields = new[]
    {
        "id", "clientId", "consentType", "principalId", "resourceId", "scope"
    };

    internal static readonly string[] DomainMoreFields = new[]
    {
        "availabilityStatus", "isAdminManaged", "isRoot", "passwordNotificationWindowInDays", "passwordValidityPeriodInDays", "state"
    };
    private static string[] DomainSelectFields => DomainCoreFields.Concat(DomainMoreFields).ToArray();

    private static readonly string[] DomainCoreFields = new[]
    {
        "id", "authenticationType", "isDefault", "isVerified",
        "isInitial", "supportedServices"
    };

    internal static ConnectorObject ConvertUser(GraphUser u)
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = "user"
        };

        if (!string.IsNullOrEmpty(u.Id))
        {
            attrs["id"] = u.Id;
            attrs["objectGuid"] = u.Id;
        }

        Set(attrs, "displayName", u.DisplayName);
        Set(attrs, "userPrincipalName", u.UserPrincipalName);
        Set(attrs, "mail", u.Mail);
        Set(attrs, "email", u.Mail);
        Set(attrs, "givenName", u.GivenName);
        Set(attrs, "surname", u.Surname);
        Set(attrs, "sn", u.Surname);                     // AD alias
        Set(attrs, "familyName", u.Surname);             // SCIM alias
        Set(attrs, "department", u.Department);
        Set(attrs, "jobTitle", u.JobTitle);
        Set(attrs, "title", u.JobTitle);                 // AD alias
        Set(attrs, "companyName", u.CompanyName);
        Set(attrs, "company", u.CompanyName);            // AD alias
        Set(attrs, "officeLocation", u.OfficeLocation);
        Set(attrs, "physicalDeliveryOfficeName", u.OfficeLocation);
        Set(attrs, "mobilePhone", u.MobilePhone);
        Set(attrs, "mobile", u.MobilePhone);             // AD alias
        if (u.BusinessPhones is { Count: > 0 })
        {
            attrs["telephoneNumber"] = u.BusinessPhones[0];
            attrs["businessPhones"] = string.Join(";", u.BusinessPhones);
        }
        Set(attrs, "faxNumber", u.FaxNumber);
        Set(attrs, "facsimileTelephoneNumber", u.FaxNumber);
        Set(attrs, "streetAddress", u.StreetAddress);
        Set(attrs, "city", u.City);
        Set(attrs, "l", u.City);
        Set(attrs, "state", u.State);
        Set(attrs, "st", u.State);
        Set(attrs, "postalCode", u.PostalCode);
        Set(attrs, "country", u.Country);
        Set(attrs, "co", u.Country);
        Set(attrs, "employeeId", u.EmployeeId);
        Set(attrs, "employeeNumber", u.EmployeeId);
        Set(attrs, "employeeType", u.EmployeeType);
        Set(attrs, "mailNickname", u.MailNickname);
        Set(attrs, "onPremisesSamAccountName", u.OnPremisesSamAccountName);
        Set(attrs, "sAMAccountName", u.OnPremisesSamAccountName);
        Set(attrs, "userName", u.OnPremisesSamAccountName ?? u.UserPrincipalName);
        Set(attrs, "onPremisesDistinguishedName", u.OnPremisesDistinguishedName);
        if (!string.IsNullOrEmpty(u.OnPremisesDistinguishedName))
            attrs["distinguishedName"] = u.OnPremisesDistinguishedName;
        // Hybrid-twin correlation keys: ImmutableId is base64(AD objectGUID) for a synced user.
        Set(attrs, "onPremisesImmutableId", u.OnPremisesImmutableId);
        if (u.OnPremisesSyncEnabled.HasValue)
            attrs["onPremisesSyncEnabled"] = u.OnPremisesSyncEnabled.Value;
        var cn = u.MailNickname ?? u.DisplayName ?? u.UserPrincipalName;
        if (!string.IsNullOrEmpty(cn)) attrs["cn"] = cn;
        if (u.AccountEnabled.HasValue)
        {
            attrs["accountEnabled"] = u.AccountEnabled.Value;
            attrs["active"] = u.AccountEnabled.Value;
            attrs["userAccountControl"] = u.AccountEnabled.Value ? 512 : 514;
        }
        if (u.Manager is { Id: { Length: > 0 } managerId })
            attrs["manager"] = managerId;
        if (u.ProxyAddresses is { Count: > 0 })
            attrs["proxyAddresses"] = string.Join(";", u.ProxyAddresses);
        if (u.CreatedDateTime.HasValue)
            attrs["whenCreated"] = u.CreatedDateTime.Value.ToString("o");
        Set(attrs, "lastSignInDateTime", u.SignInActivity?.LastSignInDateTime?.ToString("o"));
        Set(attrs, "lastNonInteractiveSignInDateTime", u.SignInActivity?.LastNonInteractiveSignInDateTime?.ToString("o"));

        // ENTRA-USER-FIELDS-01. Dates go out in UTC: IdentityCenter's import converts them with
        // TRY_CONVERT(datetime2, ...), which drops an offset rather than applying it.
        Set(attrs, "userType", u.UserType);
        Set(attrs, "externalUserState", u.ExternalUserState);
        Set(attrs, "creationType", u.CreationType);
        Set(attrs, "usageLocation", u.UsageLocation);
        Set(attrs, "preferredLanguage", u.PreferredLanguage);
        Set(attrs, "employeeHireDate", u.EmployeeHireDate?.UtcDateTime.ToString("o"));
        Set(attrs, "lastPasswordChangeDateTime", u.LastPasswordChangeDateTime?.UtcDateTime.ToString("o"));
        Set(attrs, "division", u.EmployeeOrgData?.Division);
        Set(attrs, "costCenter", u.EmployeeOrgData?.CostCenter);
        var ext = u.OnPremisesExtensionAttributes;
        if (ext != null)
        {
            string?[] values =
            {
                ext.ExtensionAttribute1, ext.ExtensionAttribute2, ext.ExtensionAttribute3, ext.ExtensionAttribute4,
                ext.ExtensionAttribute5, ext.ExtensionAttribute6, ext.ExtensionAttribute7, ext.ExtensionAttribute8,
                ext.ExtensionAttribute9, ext.ExtensionAttribute10, ext.ExtensionAttribute11, ext.ExtensionAttribute12,
                ext.ExtensionAttribute13, ext.ExtensionAttribute14, ext.ExtensionAttribute15
            };
            for (var i = 0; i < values.Length; i++)
                Set(attrs, "extensionAttribute" + (i + 1).ToString(CultureInfo.InvariantCulture), values[i]);
        }
        EntraReadGaps.Apply(attrs, u);

        return new ConnectorObject
        {
            SourceId = u.Id ?? string.Empty,
            ObjectClass = "User",
            Attributes = attrs
        };
    }

    /// <summary>
    /// Delta variant — same attribute mapping but checks AdditionalData for the
    /// @removed annotation Graph emits when an object is deleted/soft-deleted in
    /// the source. Emits a sentinel _deleted=true so sinks know to DELETE.
    /// </summary>
    private static ConnectorObject ConvertUserDelta(GraphUser u)
    {
        var obj = ConvertUser(u);
        if (IsRemoved(u.AdditionalData))
        {
            obj.Attributes["_deleted"] = true;
        }
        return obj;
    }

    private static ConnectorObject ConvertGroup(
        GraphGroup g, List<string> memberIds, IReadOnlyList<GraphDirectoryObject>? owners)
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = "group"
        };
        if (!string.IsNullOrEmpty(g.Id))
        {
            attrs["id"] = g.Id;
            attrs["objectGuid"] = g.Id;
        }
        Set(attrs, "displayName", g.DisplayName);
        Set(attrs, "description", g.Description);
        Set(attrs, "mail", g.Mail);
        Set(attrs, "mailNickname", g.MailNickname);
        var cn = g.MailNickname ?? g.DisplayName;
        if (!string.IsNullOrEmpty(cn)) attrs["cn"] = cn;
        if (g.SecurityEnabled.HasValue)
        {
            attrs["securityEnabled"] = g.SecurityEnabled.Value;
            attrs["groupType"] = g.SecurityEnabled.Value ? -2147483646 : 8;
            attrs["Type"] = g.SecurityEnabled.Value ? "Security" : "Distribution";
        }
        if (g.GroupTypes is { Count: > 0 })
            attrs["groupTypes"] = string.Join(";", g.GroupTypes);
        if (g.MailEnabled.HasValue)
            attrs["mailEnabled"] = g.MailEnabled.Value;
        // Both are null on most groups in Graph; null is reported as false so a flag that was true and is cleared is cleared in the catalog too.
        attrs["isAssignableToRole"] = g.IsAssignableToRole == true;
        attrs["onPremisesSyncEnabled"] = g.OnPremisesSyncEnabled == true;
        Set(attrs, "onPremisesSamAccountName", g.OnPremisesSamAccountName);
        Set(attrs, "sAMAccountName", g.OnPremisesSamAccountName);
        if (g.ProxyAddresses is { Count: > 0 })
            attrs["proxyAddresses"] = string.Join(";", g.ProxyAddresses);
        if (g.CreatedDateTime.HasValue)
            attrs["whenCreated"] = g.CreatedDateTime.Value.ToString("o");
        if (memberIds.Count > 0)
            attrs["members"] = memberIds;
        EntraReadGaps.Apply(attrs, g);
        EntraOwnerMetadata.Apply(attrs, owners);

        return new ConnectorObject
        {
            SourceId = g.Id ?? string.Empty,
            ObjectClass = "Group",
            Attributes = attrs
        };
    }

    private static ConnectorObject ConvertGroupDelta(
        GraphGroup g, List<string> memberIds, IReadOnlyList<GraphDirectoryObject>? owners)
    {
        var obj = ConvertGroup(g, memberIds, owners);
        if (IsRemoved(g.AdditionalData))
        {
            obj.Attributes["_deleted"] = true;
        }
        return obj;
    }

    // ─── extended directory converters ────────────────────────────────────
    // SourceId is the directory object id for every type (stable across runs so
    // re-runs UPDATE, not duplicate). For application/servicePrincipal that is
    // `id`, NOT appId. For domain `id` is the domain name (Graph's natural key).
    // Attributes["objectClass"] mirrors the generator's native camelCase string.

    internal static ConnectorObject ConvertApplication(
        Application a, IReadOnlyList<GraphDirectoryObject>? owners, DateTimeOffset now)
    {
        var attrs = NewDirectoryAttrs("application", a.Id);
        Set(attrs, "displayName", a.DisplayName);
        Set(attrs, "appId", a.AppId);
        Set(attrs, "signInAudience", a.SignInAudience);
        Set(attrs, "publisherDomain", a.PublisherDomain);
        Set(attrs, "description", a.Description);
        if (a.IdentifierUris is { Count: > 0 })
            attrs["identifierUris"] = string.Join(";", a.IdentifierUris);
        if (a.Tags is { Count: > 0 })
            attrs["tags"] = string.Join(";", a.Tags);
        if (a.CreatedDateTime.HasValue)
            attrs["createdDateTime"] = a.CreatedDateTime.Value.ToString("o");
        EntraReadGaps.Apply(attrs, a);
        EntraCredentialMetadata.Apply(attrs, a.PasswordCredentials, a.KeyCredentials, now);
        EntraOwnerMetadata.Apply(attrs, owners);
        return DirectoryObject("application", a.Id, attrs);
    }

    internal static ConnectorObject ConvertServicePrincipal(
        ServicePrincipal sp, IReadOnlyList<GraphDirectoryObject>? owners, DateTimeOffset now)
    {
        var attrs = NewDirectoryAttrs("servicePrincipal", sp.Id);
        Set(attrs, "displayName", sp.DisplayName);
        Set(attrs, "appId", sp.AppId);
        Set(attrs, "servicePrincipalType", sp.ServicePrincipalType);
        Set(attrs, "appDisplayName", sp.AppDisplayName);
        Set(attrs, "appOwnerOrganizationId", sp.AppOwnerOrganizationId?.ToString());
        if (sp.ServicePrincipalNames is { Count: > 0 })
            attrs["servicePrincipalNames"] = string.Join(";", sp.ServicePrincipalNames);
        if (sp.AccountEnabled.HasValue)
            attrs["accountEnabled"] = sp.AccountEnabled.Value;
        EntraReadGaps.Apply(attrs, sp);
        EntraCredentialMetadata.Apply(attrs, sp.PasswordCredentials, sp.KeyCredentials, now);
        EntraOwnerMetadata.Apply(attrs, owners);
        return DirectoryObject("servicePrincipal", sp.Id, attrs);
    }

    private static ConnectorObject ConvertDirectoryRole(DirectoryRole r, List<string>? memberIds)
    {
        var attrs = NewDirectoryAttrs("directoryRole", r.Id);
        Set(attrs, "displayName", r.DisplayName);
        Set(attrs, "description", r.Description);
        Set(attrs, "roleTemplateId", r.RoleTemplateId);
        // memberIds == null means the holder fetch FAILED — emit NO memberCount so IC reads the role
        // as "not collected yet", never a false "no holders" for a role that may be populated. A
        // non-null list is authoritative: members (capture-only, dropped by the resolver like a
        // group's) drives the role -> holder second pass; memberCount + roleMemberIds are templated
        // so the IC pane can tell "no holders" from "not collected" and surface an unsynced holder.
        if (memberIds != null)
        {
            attrs["memberCount"] = memberIds.Count;
            if (memberIds.Count > 0)
            {
                attrs["members"] = memberIds;
                attrs["roleMemberIds"] = string.Join(";", memberIds.Select(id => id.ToUpperInvariant()));
            }
        }
        return DirectoryObject("directoryRole", r.Id, attrs);
    }

    internal static ConnectorObject ConvertDevice(Device d, IReadOnlyList<DirectoryObject>? owners = null)
    {
        var attrs = NewDirectoryAttrs("device", d.Id);
        Set(attrs, "displayName", d.DisplayName);
        Set(attrs, "deviceId", d.DeviceId);
        Set(attrs, "operatingSystem", d.OperatingSystem);
        Set(attrs, "operatingSystemVersion", d.OperatingSystemVersion);
        Set(attrs, "trustType", d.TrustType);
        Set(attrs, "managementType", d.ManagementType);
        Set(attrs, "manufacturer", d.Manufacturer);
        Set(attrs, "model", d.Model);
        if (d.IsManaged.HasValue) attrs["isManaged"] = d.IsManaged.Value;
        if (d.IsCompliant.HasValue) attrs["isCompliant"] = d.IsCompliant.Value;
        if (d.AccountEnabled.HasValue) attrs["accountEnabled"] = d.AccountEnabled.Value;
        if (d.ApproximateLastSignInDateTime.HasValue)
            attrs["lastSignInDateTime"] = d.ApproximateLastSignInDateTime.Value.ToString("o");
        if (d.RegistrationDateTime.HasValue)
        {
            attrs["registrationDateTime"] = d.RegistrationDateTime.Value.ToString("o");
            attrs["createdDateTime"] = d.RegistrationDateTime.Value.ToString("o");
        }
        EntraReadGaps.Apply(attrs, d);
        EntraOwnerMetadata.Apply(attrs, owners);
        return DirectoryObject("device", d.Id, attrs);
    }

    private static ConnectorObject ConvertAdministrativeUnit(AdministrativeUnit au)
    {
        var attrs = NewDirectoryAttrs("administrativeUnit", au.Id);
        Set(attrs, "displayName", au.DisplayName);
        Set(attrs, "description", au.Description);
        Set(attrs, "visibility", au.Visibility);
        return DirectoryObject("administrativeUnit", au.Id, attrs);
    }

    private static ConnectorObject ConvertConditionalAccessPolicy(ConditionalAccessPolicy p)
    {
        var attrs = NewDirectoryAttrs("conditionalAccessPolicy", p.Id);
        Set(attrs, "displayName", p.DisplayName);
        if (p.State.HasValue) attrs["state"] = p.State.Value.ToString();
        if (p.CreatedDateTime.HasValue)
            attrs["createdDateTime"] = p.CreatedDateTime.Value.ToString("o");
        if (p.ModifiedDateTime.HasValue)
            attrs["modifiedDateTime"] = p.ModifiedDateTime.Value.ToString("o");
        return DirectoryObject("conditionalAccessPolicy", p.Id, attrs);
    }

    // No displayName on this Graph type — template's DisplayName stays unset.
    // clientId / resourceId ARE the client and resource service principals' object
    // ids (= their SourceUniqueId on IC), and principalId is the consenting user's;
    // re-emitted under join-named attributes so the read side can JOIN to the SP /
    // user rows without a Graph call. scope is a space-delimited string — split too.
    internal static ConnectorObject ConvertOAuth2PermissionGrant(OAuth2PermissionGrant g)
    {
        var attrs = NewDirectoryAttrs("oAuth2PermissionGrant", g.Id);
        Set(attrs, "clientId", g.ClientId);
        Set(attrs, "consentType", g.ConsentType);
        Set(attrs, "principalId", g.PrincipalId);
        Set(attrs, "resourceId", g.ResourceId);
        Set(attrs, "scope", g.Scope);
        Set(attrs, "clientServicePrincipalSourceUniqueId", g.ClientId);
        Set(attrs, "resourceServicePrincipalSourceUniqueId", g.ResourceId);
        Set(attrs, "principalUserSourceUniqueId", g.PrincipalId);
        var scopes = SplitScopes(g.Scope);
        if (scopes.Count > 0) attrs["scopes"] = scopes;
        return DirectoryObject("oAuth2PermissionGrant", g.Id, attrs);
    }

    internal static List<string> SplitScopes(string? scope) =>
        string.IsNullOrWhiteSpace(scope)
            ? new List<string>()
            : new List<string>(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    // Domain's id IS the domain name; mirror it to displayName so the template's
    // DisplayName mapping has a value (the Graph type has no displayName).
    private static ConnectorObject ConvertDomain(Domain d)
    {
        var attrs = NewDirectoryAttrs("domain", d.Id);
        Set(attrs, "displayName", d.Id);
        Set(attrs, "authenticationType", d.AuthenticationType);
        if (d.IsDefault.HasValue) attrs["isDefault"] = d.IsDefault.Value;
        if (d.IsVerified.HasValue) attrs["isVerified"] = d.IsVerified.Value;
        if (d.IsInitial.HasValue) attrs["isInitial"] = d.IsInitial.Value;
        if (d.SupportedServices is { Count: > 0 })
            attrs["supportedServices"] = string.Join(";", d.SupportedServices);
        EntraReadGaps.Apply(attrs, d);
        return DirectoryObject("domain", d.Id, attrs);
    }

    private static Dictionary<string, object?> NewDirectoryAttrs(string nativeClass, string? id)
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = nativeClass
        };
        if (!string.IsNullOrEmpty(id)) attrs["id"] = id;
        return attrs;
    }

    private static ConnectorObject DirectoryObject(string nativeClass, string? id, Dictionary<string, object?> attrs) =>
        new ConnectorObject
        {
            SourceId = id ?? string.Empty,
            ObjectClass = nativeClass,
            Attributes = attrs
        };

    private static bool IsRemoved(IDictionary<string, object>? additional)
    {
        if (additional is null) return false;
        return additional.ContainsKey("@removed");
    }


    private async Task<GraphServiceClient> CreateClientAsync()
    {
        var credential = await CreateCredentialAsync();
        return new GraphServiceClient(credential, new[] { "https://graph.microsoft.com/.default" });
    }

    private async Task<ClientSecretCredential> CreateCredentialAsync()
    {
        var creds = await EntraIDCredentialReader.ReadAsync(_protector, _tenantId)
            ?? throw new InvalidOperationException($"No 'entraid' credential stored for tenant {_tenantId}.");
        return new ClientSecretCredential(creds.TenantId, creds.ClientId, creds.ClientSecret);
    }

    private sealed class DeltaLinkHolder
    {
        public string? DeltaLink { get; set; }
    }
}
