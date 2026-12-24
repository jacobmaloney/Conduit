using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.EntraID;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Security;

namespace Conduit.Web.Services;

/// <summary>
/// ENTRA-WRITE-VIA-AGENT-01: executes an IdentityCenter "ApplyEntraWrite" agent command, one change to an Entra
/// account or group routed through this Conduit job server, which holds the Entra connection's credential.
/// IdentityCenter then needs no copy of that credential. All Graph calls live in <see cref="EntraDirectoryWriter"/>;
/// this class owns the trust boundary. IdentityCenter is a separate trust domain: nothing in the payload is taken on
/// faith, and no credential or tenant id is ever carried in it.
///
///   0  This job server's own switch (<see cref="EntraWriteSwitch"/>): off until an administrator here switches it on.
///      A credential stored for reading a tenant changes nothing in it until then.
///   1  Strict typed parse; over 16 KB fails; schemaVersion must be 1.
///   2  Closed operation list: Enable, Disable, AddGroupMember, RemoveGroupMember, SetAttributes. Anything else is
///      refused by name. SetAttributes takes a closed list of plain attributes per class (<see cref="EntraWriteGate.UserAttributes"/>,
///      <see cref="EntraWriteGate.GroupAttributes"/>): never a sign-in name, a mail address or a password.
///      Owners, client secrets, consents, roles and licences are NOT here: they are not sent until each has its own
///      check on this side.
///   3  The class must fit the operation: Enable and Disable take a user; the membership pair takes a group;
///      SetAttributes takes either.
///   4  Credentials are Conduit's: sourceConnectionName -> Conduit tenant -> 'entraid' credential, and that tenant
///      must be an Entra connection. Fail closed.
///   5  Group check, read live from Entra before a member is added or removed (<see cref="EntraWriteGate.CheckGroup"/>):
///      a group that can hold admin roles is refused, and so is one that cannot be read at all; a group Entra fills
///      by its own rule, and one synced from on-premises, are refused because Entra would refuse or undo the change.
///      Account check, read live before an account is switched on or off (<see cref="EntraWriteGate.CheckAccount"/>):
///      an account that holds an admin role, itself or through a group that can hold one, is refused, and so is one
///      whose roles cannot be read. An administrator's account is switched on or off in Entra, by an administrator.
///      Before attributes are changed the same live reads run (<see cref="EntraWriteGate.CheckAccountEdit"/>,
///      <see cref="EntraWriteGate.CheckGroupEdit"/>): an administrator's account, a group that can hold admin roles,
///      and anything synced from on-premises are refused.
///   P  The privileged five (AddOwner, RemoveOwner, RemoveCredential, RevokeOAuthGrant, UpdateOAuthGrantScopes) run
///      only while this job server's SECOND switch is on as well (<see cref="EntraWriteSwitch.PrivilegedKey"/>).
///      Each reads its target live first. Never changed: the app this job server signs in with, an app another
///      organisation owns (Microsoft's among them), an app that holds any admin role, and an app that holds any
///      application permission that is not read-only. An owner must be an enabled member user. A consent is only
///      narrowed or revoked, never widened, and never this job server's own. A new client secret is not made here.
///   6  Never throws to the caller; never logs the payload; Graph error text never crosses back.
///   7  Every change writes a structured audit line (command id, operation, target, Conduit tenant, outcome).
/// </summary>
public sealed class EntraAgentWriteExecutor
{
    private readonly CredentialProtector _protector;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    private readonly EntraWriteSwitch _switch;
    private readonly ILogger<EntraAgentWriteExecutor> _logger;

    public EntraAgentWriteExecutor(
        CredentialProtector protector,
        SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants,
        EntraWriteSwitch writeSwitch,
        ILogger<EntraAgentWriteExecutor> logger)
    {
        _switch = writeSwitch;
        _protector = protector;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _logger = logger;
    }

    public async Task<(bool Success, string Message)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        // (0) The switch, before anything else is read.
        if (!await _switch.IsEnabledAsync()) return (false, EntraWriteGate.SwitchedOff);

        // (1)-(3): everything that needs no database or Graph call.
        var (payload, refusal) = EntraWriteGate.Parse(payloadJson);
        if (payload is null) return (false, refusal!);
        var op = payload.Operation!;
        var target = payload.ObjectGuid!;

        // (P) The second switch, for the changes that can hand someone control of an app.
        if (EntraWriteGate.IsPrivileged(op) && !await _switch.IsPrivilegedEnabledAsync())
            return (false, EntraWriteGate.PrivilegedSwitchedOff);

        // (A) The third switch, for taking an account away.
        if (EntraWriteGate.IsAccountRemoval(op) && !await _switch.IsAccountsEnabledAsync())
            return (false, EntraWriteGate.AccountsSwitchedOff);

        // (4) Conduit resolves the credential from the connection name; nothing in the payload selects it.
        var connection = payload.SourceConnectionName!.Trim();
        var noMapping = $"ApplyEntraWrite: No Conduit credential mapping for source connection '{connection}'. Run a sync from this connection to register it.";
        Guid? tenantId;
        try
        {
            tenantId = await _credentialMap.GetTenantIdByNameAsync(connection);
            if (tenantId is null || tenantId.Value == Guid.Empty) return (false, noMapping);
            var mapped = await _tenants.GetByIdAsync(tenantId.Value);
            if (mapped is null || !mapped.IsActive) return (false, noMapping);
            if (!string.Equals(mapped.SystemType, "EntraID", StringComparison.OrdinalIgnoreCase))
                return (false, $"ApplyEntraWrite: source connection '{connection}' is not an Entra ID connection.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyEntraWrite {CommandId}: failed reading the connection mapping.", commandId);
            return (false, "ApplyEntraWrite: could not read this job server's connection mapping.");
        }

        EntraDirectoryWriter? writer;
        try
        {
            writer = await EntraDirectoryWriter.CreateAsync(_protector, tenantId.Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyEntraWrite {CommandId}: failed reading the Entra credential.", commandId);
            return (false, "ApplyEntraWrite: could not read the Entra credential for this connection.");
        }
        if (writer is null) return (false, noMapping);

        try
        {
            switch (op)
            {
                case EntraWriteGate.OpEnable:
                case EntraWriteGate.OpDisable:
                {
                    var enable = op == EntraWriteGate.OpEnable;
                    // (5) Read the account live and check it is not an administrator's.
                    var account = await writer.GetAccountFactsAsync(target, ct);
                    var accountRefusal = EntraWriteGate.CheckAccount(account);
                    if (accountRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + accountRefusal);
                        return (false, accountRefusal);
                    }
                    Audit(commandId, op, target, null, tenantId.Value, "sending");
                    await writer.SetAccountEnabledAsync(target, enable, ct);
                    Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                    return (true, enable ? $"Enabled the Entra account [{target}]." : $"Disabled the Entra account [{target}].");
                }
                case EntraWriteGate.OpAddMember:
                case EntraWriteGate.OpRemoveMember:
                {
                    var member = payload.MemberObjectGuid!;
                    // (5) Read the group live and check its members may be changed from here.
                    var facts = await writer.GetGroupFactsAsync(target, ct);
                    var groupRefusal = EntraWriteGate.CheckGroup(facts);
                    if (groupRefusal is not null)
                    {
                        Audit(commandId, op, target, member, tenantId.Value, "refused: " + groupRefusal);
                        return (false, groupRefusal);
                    }
                    Audit(commandId, op, target, member, tenantId.Value, "sending");
                    if (op == EntraWriteGate.OpAddMember)
                    {
                        var added = await writer.AddGroupMemberAsync(target, member, ct);
                        Audit(commandId, op, target, member, tenantId.Value, added ? "accepted by Entra" : "already a member");
                        return (true, added
                            ? $"Added [{member}] to the Entra group [{facts!.DisplayName}]."
                            : $"[{member}] was already a member of the Entra group [{facts!.DisplayName}].");
                    }
                    var removed = await writer.RemoveGroupMemberAsync(target, member, ct);
                    Audit(commandId, op, target, member, tenantId.Value, removed ? "accepted by Entra" : "was not a member");
                    return (true, removed
                        ? $"Removed [{member}] from the Entra group [{facts!.DisplayName}]."
                        : $"[{member}] was not a member of the Entra group [{facts!.DisplayName}].");
                }
                case EntraWriteGate.OpSetAttributes:
                {
                    var isGroup = string.Equals(payload.ObjectClass?.Trim(), "group", StringComparison.OrdinalIgnoreCase);
                    var patch = EntraWriteGate.BuildPatch(isGroup, payload.Attributes!);
                    string? name;
                    string? editRefusal;
                    // (5) Read the object live before any of its attributes change.
                    if (isGroup)
                    {
                        var live = await writer.GetGroupFactsAsync(target, ct);
                        editRefusal = EntraWriteGate.CheckGroupEdit(live);
                        name = live?.DisplayName;
                    }
                    else
                    {
                        var live = await writer.GetAccountFactsAsync(target, ct);
                        editRefusal = EntraWriteGate.CheckAccountEdit(live);
                        name = live?.DisplayName;
                    }
                    if (editRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + editRefusal);
                        return (false, editRefusal);
                    }
                    // The audit line names the attributes, never their values.
                    var names = string.Join(", ", patch.Keys);
                    Audit(commandId, op, target, null, tenantId.Value, "sending " + names);
                    if (isGroup) await writer.SetGroupAttributesAsync(target, patch, ct);
                    else await writer.SetUserAttributesAsync(target, patch, ct);
                    Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                    return (true, isGroup
                        ? $"Updated {names} on the Entra group [{name}]."
                        : $"Updated {names} on the Entra account [{name}].");
                }
                case EntraWriteGate.OpSetManager:
                {
                    // (5) Read the account live: an administrator's reporting line is changed in Entra.
                    var live = await writer.GetAccountFactsAsync(target, ct);
                    var editRefusal = EntraWriteGate.CheckAccountEdit(live);
                    if (editRefusal is not null)
                    {
                        Audit(commandId, op, target, payload.ManagerObjectGuid, tenantId.Value, "refused: " + editRefusal);
                        return (false, editRefusal);
                    }
                    var managerId = payload.ManagerObjectGuid;   // Parse left it a well-formed id, or null
                    if (managerId is not null)
                    {
                        // (5) Read who is being named: a manager is a user account of this organisation.
                        var manager = await writer.GetOwnerFactsAsync(managerId, ct);
                        var managerRefusal = EntraWriteGate.CheckManager(manager);
                        if (managerRefusal is not null)
                        {
                            Audit(commandId, op, target, managerId, tenantId.Value, "refused: " + managerRefusal);
                            return (false, managerRefusal);
                        }
                    }
                    Audit(commandId, op, target, managerId, tenantId.Value, "sending");
                    await writer.SetManagerAsync(target, managerId, ct);
                    Audit(commandId, op, target, managerId, tenantId.Value, "accepted by Entra");
                    return (true, managerId is null
                        ? $"Cleared the manager of the Entra account [{live!.DisplayName}]."
                        : $"Set the manager of the Entra account [{live!.DisplayName}] to [{managerId}].");
                }
                case EntraWriteGate.OpDeleteUser:
                {
                    // (A) Read the account live: never an administrator's, never one that is still switched on.
                    var live = await writer.GetAccountFactsAsync(target, ct);
                    var deleteRefusal = EntraWriteGate.CheckAccountDelete(live);
                    if (deleteRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + deleteRefusal);
                        return (false, deleteRefusal);
                    }
                    // (A) What the account check cannot see. A read that fails throws, and nothing is deleted.
                    var removalRefusal = EntraWriteGate.CheckAccountRemoval(await writer.GetRemovalFactsAsync(target, ct));
                    if (removalRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + removalRefusal);
                        return (false, removalRefusal);
                    }
                    // (A) A ceiling on how many accounts leave in an hour, whoever asks.
                    if (!DeleteCeiling.TryTake(DateTime.UtcNow))
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + EntraWriteGate.DeleteCeilingReached);
                        return (false, EntraWriteGate.DeleteCeilingReached);
                    }
                    Audit(commandId, op, target, null, tenantId.Value, "sending");
                    await writer.DeleteUserAsync(target, ct);
                    Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                    return (true, $"Deleted the Entra account [{live!.DisplayName}]. Entra keeps it for 30 days, and it can be restored there.");
                }
                case EntraWriteGate.OpAddOwner:
                case EntraWriteGate.OpRemoveOwner:
                case EntraWriteGate.OpRemoveCredential:
                {
                    var isApplication = string.Equals(payload.ObjectClass?.Trim(), "application", StringComparison.OrdinalIgnoreCase);
                    // (P) Read the app live: never this job server's own app, never one that can run the tenant.
                    var app = await writer.GetAppFactsAsync(isApplication, target, ct);
                    var appRefusal = EntraWriteGate.CheckApp(app);
                    if (appRefusal is not null)
                    {
                        Audit(commandId, op, target, payload.OwnerObjectGuid ?? payload.KeyId, tenantId.Value, "refused: " + appRefusal);
                        return (false, appRefusal);
                    }
                    if (op == EntraWriteGate.OpRemoveCredential)
                    {
                        var keyId = payload.KeyId!;
                        Audit(commandId, op, target, keyId, tenantId.Value, "sending");
                        await writer.RemovePasswordAsync(isApplication, target, keyId, ct);
                        Audit(commandId, op, target, keyId, tenantId.Value, "accepted by Entra");
                        return (true, $"Removed the client secret [{keyId}] from the Entra app [{app!.DisplayName}].");
                    }
                    var owner = payload.OwnerObjectGuid!;
                    if (op == EntraWriteGate.OpAddOwner)
                    {
                        // (P) Read who is being made an owner: an owner can make secrets for the app.
                        var ownerRefusal = EntraWriteGate.CheckOwner(await writer.GetOwnerFactsAsync(owner, ct));
                        if (ownerRefusal is not null)
                        {
                            Audit(commandId, op, target, owner, tenantId.Value, "refused: " + ownerRefusal);
                            return (false, ownerRefusal);
                        }
                    }
                    Audit(commandId, op, target, owner, tenantId.Value, "sending");
                    if (op == EntraWriteGate.OpAddOwner)
                    {
                        var added = await writer.AddOwnerAsync(isApplication, target, owner, ct);
                        Audit(commandId, op, target, owner, tenantId.Value, added ? "accepted by Entra" : "already an owner");
                        return (true, added
                            ? $"Added [{owner}] as an owner of the Entra app [{app!.DisplayName}]."
                            : $"[{owner}] was already an owner of the Entra app [{app!.DisplayName}].");
                    }
                    var removed = await writer.RemoveOwnerAsync(isApplication, target, owner, ct);
                    Audit(commandId, op, target, owner, tenantId.Value, removed ? "accepted by Entra" : "was not an owner");
                    return (true, removed
                        ? $"Removed [{owner}] as an owner of the Entra app [{app!.DisplayName}]."
                        : $"[{owner}] was not an owner of the Entra app [{app!.DisplayName}].");
                }
                case EntraWriteGate.OpRevokeGrant:
                case EntraWriteGate.OpGrantScopes:
                {
                    // (P) Read the consent live: it must exist, and its scopes may only shrink.
                    var grant = await writer.GetGrantFactsAsync(target, ct);
                    var grantRefusal = EntraWriteGate.CheckGrant(grant);
                    if (grantRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + grantRefusal);
                        return (false, grantRefusal);
                    }
                    if (op == EntraWriteGate.OpRevokeGrant)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "sending");
                        await writer.RevokeGrantAsync(target, ct);
                        Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                        return (true, "Revoked the consent in Entra.");
                    }
                    var (narrowed, scopeRefusal) = EntraWriteGate.NarrowedScopes(grant!.Scope, payload.Scopes);
                    if (narrowed is null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + scopeRefusal);
                        return (false, scopeRefusal!);
                    }
                    Audit(commandId, op, target, null, tenantId.Value, "sending");
                    await writer.SetGrantScopesAsync(target, narrowed, ct);
                    Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                    return (true, $"The consent now allows: {narrowed}.");
                }
                default:
                    return (false, $"ApplyEntraWrite: operation '{op}' is not allowed.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (EntraWriteRejectedException ex)
        {
            // The writer's own validation text; any other exception's text (the Graph SDK's included) stays local.
            return (false, $"ApplyEntraWrite: {op} rejected: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Graph error text can carry tenant and principal detail: it stays in the local log.
            _logger.LogError(ex, "ApplyEntraWrite {CommandId} ({Operation}) threw.", commandId, op);
            return (false, $"ApplyEntraWrite: {op} failed (see the Conduit agent log).");
        }
    }

    private static readonly SlidingCeiling DeleteCeiling = new(EntraWriteGate.MaxDeletesPerHour, TimeSpan.FromHours(1));

    private void Audit(Guid commandId, string operation, string target, string? member, Guid tenantId, string outcome) =>
        _logger.LogWarning(
            "ENTRA WRITE command {CommandId}: {Operation} on {Target} (member {Member}) for Conduit tenant {TenantId}: {Outcome}",
            commandId, operation, target, member ?? "-", tenantId, outcome);
}

/// <summary>
/// The checks of <see cref="EntraAgentWriteExecutor"/> that need neither a database nor Graph, kept apart so each
/// refusal is proven by a test with its reason.
/// </summary>
public static class EntraWriteGate
{
    // The same operation names an Active Directory write carries, so IdentityCenter settles both the same way.
    public const string OpEnable = "Enable";
    public const string OpDisable = "Disable";
    public const string OpAddMember = "AddGroupMember";
    public const string OpRemoveMember = "RemoveGroupMember";
    public const string OpSetAttributes = "SetAttributes";

    /// <summary>
    /// ENTRA-USER-MANAGER-01: who an account reports to. One of the privileged changes: a manager can be the approver
    /// of an access request or a review, and Entra can send a new starter's first sign-in pass to their manager.
    /// </summary>
    public const string OpSetManager = "SetManager";

    /// <summary>ENTRA-USER-DELETE-01: runs only while the third switch is on.</summary>
    public const string OpDeleteUser = "DeleteUser";

    public static bool IsAccountRemoval(string operation) => operation == OpDeleteUser;

    /// <summary>What IdentityCenter is told while the third switch is off.</summary>
    public const string AccountsSwitchedOff =
        "ApplyEntraWrite: this job server does not delete accounts yet. An administrator switches that on in Conduit, under Configuration, General.";

    /// <summary>The live check of the account being named as a manager. Null when it may be; otherwise the refusal.</summary>
    public static string? CheckManager(EntraDirectoryWriter.OwnerFacts? live)
    {
        // One sentence for every case, so the answer does not tell IdentityCenter which kind of account an id is.
        return live is { IsMember: true, Enabled: true }
            ? null
            : "ApplyEntraWrite: refused: a manager must be a switched-on member account of this organisation.";
    }

    /// <summary>
    /// The live account check before an account is deleted. Null when it may be; otherwise the refusal. An account
    /// that is still switched on is refused: switching it off first is the step that shows nobody is using it.
    /// </summary>
    public static string? CheckAccountDelete(EntraDirectoryWriter.AccountFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        if (live.HoldsAdminRole)
            return "ApplyEntraWrite: refused: this account holds an admin role. An administrator's account is deleted in Microsoft Entra.";
        if (live.InAdminRoleGroup)
            return "ApplyEntraWrite: refused: this account is in a group that can be given admin roles. It is deleted in Microsoft Entra.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this account is synced from on-premises Active Directory; delete it there.";
        if (live.Enabled != false)
            return "ApplyEntraWrite: refused: this account is still switched on. Switch it off first, then delete it.";
        return null;
    }

    /// <summary>The second half of the delete check: what only a delete asks. Null when it may proceed.</summary>
    public static string? CheckAccountRemoval(EntraDirectoryWriter.RemovalFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account's roles and what it owns could not be read.";
        if (live.EligibleForRole)
            return "ApplyEntraWrite: refused: this account can switch an admin role on for itself. It is deleted in Microsoft Entra.";
        if (live.OwnsSomething)
            return "ApplyEntraWrite: refused: this account owns an app or a group. Give that another owner first, then delete it.";
        return null;
    }

    /// <summary>How many accounts this job server deletes in an hour, across every connection and whoever asks.</summary>
    public const int MaxDeletesPerHour = 10;

    public const string DeleteCeilingReached =
        "ApplyEntraWrite: refused: this job server has deleted as many accounts as it deletes in one hour. Try again later, or delete the account in Microsoft Entra.";

    // The privileged five. They run only while the second switch is on.
    public const string OpAddOwner = "AddOwner";
    public const string OpRemoveOwner = "RemoveOwner";
    public const string OpRemoveCredential = "RemoveCredential";
    public const string OpRevokeGrant = "RevokeOAuthGrant";
    public const string OpGrantScopes = "UpdateOAuthGrantScopes";

    private static readonly HashSet<string> Privileged = new(StringComparer.Ordinal)
        { OpAddOwner, OpRemoveOwner, OpRemoveCredential, OpRevokeGrant, OpGrantScopes, OpSetManager };

    public static bool IsPrivileged(string operation) => Privileged.Contains(operation);

    /// <summary>What IdentityCenter is told while the second switch is off.</summary>
    public const string PrivilegedSwitchedOff =
        "ApplyEntraWrite: this job server does not change app owners, client secrets, consents or an account's manager yet. An administrator switches that on in Conduit, under Configuration, General.";

    /// <summary>The live app check before its owners or secrets change. Null when the change may proceed; otherwise the refusal.</summary>
    public static string? CheckApp(EntraDirectoryWriter.AppFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the app was not found in Entra.";
        if (live.IsOwnApp)
            return "ApplyEntraWrite: refused: this is the app this job server signs in to Entra with. Its owners and secrets are changed in Microsoft Entra.";
        if (live.OwnedElsewhere)
            return "ApplyEntraWrite: refused: this app belongs to another organisation or to Microsoft. Only your own organisation's apps are changed from here.";
        if (live.HoldsAdminRole)
            return "ApplyEntraWrite: refused: this app holds an admin role. Its owners and secrets are changed in Microsoft Entra.";
        if (live.ChangingPermission is { } permission)
            return $"ApplyEntraWrite: refused: this app can change things on its own ({permission}). Only apps whose permissions are read-only are changed from here; change this one in Microsoft Entra.";
        return null;
    }

    /// <summary>The live check of the account being made an owner. Null when it may be; otherwise the refusal.</summary>
    public static string? CheckOwner(EntraDirectoryWriter.OwnerFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: an owner must be a user account in this organisation, and no such user was found.";
        if (!live.IsMember) return "ApplyEntraWrite: refused: a guest is not made an owner of an app from here.";
        if (!live.Enabled) return "ApplyEntraWrite: refused: a switched-off account is not made an owner of an app.";
        return null;
    }

    /// <summary>The live consent check. Null when it may be revoked or narrowed; otherwise the refusal.</summary>
    public static string? CheckGrant(EntraDirectoryWriter.GrantFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the consent was not found in Entra.";
        if (live.ClientIsOwnApp)
            return "ApplyEntraWrite: refused: this consent belongs to the app this job server signs in to Entra with. It is changed in Microsoft Entra.";
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex ScopeToken =
        new(@"\A[A-Za-z0-9_.\-]{1,100}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The scope list to send, or null and the refusal. The asked list must be well formed, must name at least one
    /// scope, and every scope in it must be one the consent allows now: a consent is narrowed from here, never widened.
    /// </summary>
    public static (string? Scopes, string? Refusal) NarrowedScopes(string? live, string? asked)
    {
        var want = (asked ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (want.Length is 0 or > 50 || want.Any(t => !ScopeToken.IsMatch(t)))
            return (null, "ApplyEntraWrite: refused: the scope list is not well formed. To remove every scope, revoke the consent.");
        // Keyed by the scope, holding Entra's own spelling of it: what is sent back is what Entra already held.
        var has = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in (live ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            has.TryAdd(scope, scope);
        var extra = want.Where(t => !has.ContainsKey(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (extra.Count > 0)
            return (null, $"ApplyEntraWrite: refused: a consent is only narrowed from here, and this would add {string.Join(", ", extra)}. Grant more in Microsoft Entra.");
        return (string.Join(' ', want.Distinct(StringComparer.OrdinalIgnoreCase).Select(t => has[t])), null);
    }

    /// <summary>
    /// The account attributes this job server changes, by the directory name IdentityCenter sends, with the Graph
    /// property each one is. Closed: a sign-in name, a mail address, a mail nickname and anything else not listed is
    /// refused by name. IdentityCenter holds the same list (EntraAgentRoute).
    ///
    /// The mobile and office phone are NOT here, on purpose: Entra can send a password reset code to the phone on an
    /// account's profile, so whoever can set that number can take the account over, and the live check cannot see
    /// every kind of administrator (a role that is only eligible, an owner of an app). They are changed in Entra.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> UserAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["displayName"] = "displayName",
        ["givenName"] = "givenName",
        ["sn"] = "surname",
        ["department"] = "department",
        ["title"] = "jobTitle",
        ["company"] = "companyName",
        ["facsimileTelephoneNumber"] = "faxNumber",
        ["streetAddress"] = "streetAddress",
        ["l"] = "city",
        ["st"] = "state",
        ["postalCode"] = "postalCode",
        ["co"] = "country",
        ["physicalDeliveryOfficeName"] = "officeLocation",
        ["employeeID"] = "employeeId",
        ["employeeType"] = "employeeType",
    };

    /// <summary>The group attributes this job server changes. A group's mail address and its kind are not among them.</summary>
    public static readonly IReadOnlyDictionary<string, string> GroupAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["displayName"] = "displayName",
        ["description"] = "description",
    };

    public const int MaxAttributes = 20;
    public const int MaxValueLength = 256;
    public const int MaxDescriptionLength = 1024;

    /// <summary>Null when the attribute set may be sent for the class; otherwise the refusal.</summary>
    public static string? CheckAttributes(bool isGroup, IReadOnlyDictionary<string, string?>? attributes)
    {
        if (attributes is null || attributes.Count == 0) return "ApplyEntraWrite: SetAttributes names no attribute.";
        if (attributes.Count > MaxAttributes) return $"ApplyEntraWrite: SetAttributes takes at most {MaxAttributes} attributes.";
        var allowed = isGroup ? GroupAttributes : UserAttributes;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in attributes)
        {
            if (string.IsNullOrEmpty(name) || !allowed.TryGetValue(name, out var graph))
                return $"ApplyEntraWrite: refused: '{name}' is not an attribute this job server changes on {(isGroup ? "a group" : "an account")}.";
            if (!seen.Add(graph)) return $"ApplyEntraWrite: refused: '{name}' is named twice.";
            var cap = graph == "description" ? MaxDescriptionLength : MaxValueLength;
            if (value is { Length: > 0 })
            {
                if (value.Length > cap) return $"ApplyEntraWrite: refused: the value of '{name}' is longer than {cap} characters.";
                foreach (var ch in value)
                {
                    if (char.IsControl(ch)) return $"ApplyEntraWrite: refused: the value of '{name}' holds a control character.";
                    // Characters that are not shown, or that reverse the reading order, make one name pass for another.
                    if (char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)
                        return $"ApplyEntraWrite: refused: the value of '{name}' holds a character that is not shown.";
                }
            }
            if (graph == "displayName" && string.IsNullOrWhiteSpace(value))
                return "ApplyEntraWrite: refused: a display name cannot be emptied.";
        }
        return null;
    }

    /// <summary>
    /// The Graph patch for a checked attribute set: Graph property name to value. An empty value clears the property (null).
    /// </summary>
    public static Dictionary<string, object?> BuildPatch(bool isGroup, IReadOnlyDictionary<string, string?> attributes)
    {
        var allowed = isGroup ? GroupAttributes : UserAttributes;
        var patch = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in attributes)
        {
            var graph = allowed[name];
            patch[graph] = string.IsNullOrEmpty(value) ? null : value;
        }
        return patch;
    }

    /// <summary>The live account check before its attributes change. Null when the change may proceed; otherwise the refusal.</summary>
    public static string? CheckAccountEdit(EntraDirectoryWriter.AccountFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        // An administrator's name and details are what people trust when they act on a request: they stay in Entra.
        if (live.HoldsAdminRole)
            return "ApplyEntraWrite: refused: this account holds an admin role. Change an administrator's details in Microsoft Entra.";
        if (live.InAdminRoleGroup)
            return "ApplyEntraWrite: refused: this account is in a group that can be given admin roles. Change its details in Microsoft Entra.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this account is synced from on-premises Active Directory; change it there.";
        return null;
    }

    /// <summary>The live group check before its name or description changes. Null when the change may proceed; otherwise the refusal.</summary>
    public static string? CheckGroupEdit(EntraDirectoryWriter.GroupFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the group was not found in Entra.";
        if (live.IsAssignableToRole == true)
            return "ApplyEntraWrite: refused: this group can be given admin roles, so it is not changed from here.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this group is synced from on-premises Active Directory; change it there.";
        return null;
    }

    private const int MaxPayloadBytes = 16 * 1024;

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { OpEnable, OpDisable, OpAddMember, OpRemoveMember, OpSetAttributes, OpAddOwner, OpRemoveOwner, OpRemoveCredential, OpRevokeGrant, OpGrantScopes, OpSetManager, OpDeleteUser };

    /// <summary>What IdentityCenter is told while this job server's switch is off.</summary>
    public const string SwitchedOff =
        "ApplyEntraWrite: this job server does not make Microsoft Entra changes yet. An administrator switches that on in Conduit, under Configuration, General.";

    /// <summary>
    /// The live account check before an account is switched on or off. Null when the change may proceed; otherwise the refusal.
    /// </summary>
    public static string? CheckAccount(EntraDirectoryWriter.AccountFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        if (live.HoldsAdminRole)
            return "ApplyEntraWrite: refused: this account holds an admin role. Switch an administrator's account on or off in Microsoft Entra.";
        if (live.InAdminRoleGroup)
            return "ApplyEntraWrite: refused: this account is in a group that can be given admin roles. Switch it on or off in Microsoft Entra.";
        return null;
    }

    public static bool IsMembership(string operation) => operation is OpAddMember or OpRemoveMember;

    /// <summary>Parses and checks a payload. Returns the payload, or null and the reason it was refused.</summary>
    public static (ApplyEntraWritePayload? Payload, string? Refusal) Parse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return (null, "ApplyEntraWrite: empty payload.");
        if (System.Text.Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
            return (null, $"ApplyEntraWrite: payload exceeds {MaxPayloadBytes / 1024} KB cap.");

        ApplyEntraWritePayload? p;
        try { p = JsonSerializer.Deserialize<ApplyEntraWritePayload>(payloadJson, StrictJson); }
        catch (JsonException) { return (null, "ApplyEntraWrite: malformed payload JSON."); }
        if (p is null) return (null, "ApplyEntraWrite: payload deserialized to null.");
        if (p.SchemaVersion != 1) return (null, $"ApplyEntraWrite: unsupported schemaVersion {p.SchemaVersion}.");

        var op = p.Operation?.Trim();
        if (string.IsNullOrEmpty(op) || !Allowed.Contains(op))
            return (null, $"ApplyEntraWrite: operation '{p.Operation}' is not allowed.");
        p.Operation = op;

        if (string.IsNullOrWhiteSpace(p.SourceConnectionName))
            return (null, "ApplyEntraWrite: sourceConnectionName is missing.");

        var cls = p.ObjectClass?.Trim();
        if (op is OpRevokeGrant or OpGrantScopes)
        {
            // A consent's id is Entra's own token, not a GUID.
            if (!string.Equals(cls, "oauth2permissiongrant", StringComparison.OrdinalIgnoreCase))
                return (null, $"ApplyEntraWrite: {op} applies to a consent, not to '{p.ObjectClass}'.");
            if (!EntraDirectoryWriter.IsValidGrantId(p.ObjectGuid))
                return (null, "ApplyEntraWrite: objectGuid is not a valid consent id.");
            if (op == OpGrantScopes && string.IsNullOrWhiteSpace(p.Scopes))
                return (null, "ApplyEntraWrite: UpdateOAuthGrantScopes names no scope.");
            return (p, null);
        }
        if (!EntraDirectoryWriter.IsValidId(p.ObjectGuid))
            return (null, "ApplyEntraWrite: objectGuid is not a valid id.");
        if (op is OpAddOwner or OpRemoveOwner or OpRemoveCredential)
        {
            if (!string.Equals(cls, "application", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cls, "serviceprincipal", StringComparison.OrdinalIgnoreCase))
                return (null, $"ApplyEntraWrite: {op} applies to an application or a service principal, not to '{p.ObjectClass}'.");
            if (op == OpRemoveCredential)
            {
                if (!EntraDirectoryWriter.IsValidId(p.KeyId)) return (null, "ApplyEntraWrite: keyId is not a valid id.");
            }
            else if (!EntraDirectoryWriter.IsValidId(p.OwnerObjectGuid))
            {
                return (null, "ApplyEntraWrite: ownerObjectGuid is not a valid id.");
            }
            return (p, null);
        }
        if (IsMembership(op))
        {
            if (!string.Equals(cls, "group", StringComparison.OrdinalIgnoreCase))
                return (null, $"ApplyEntraWrite: {op} applies to a group, not to '{p.ObjectClass}'.");
            if (!EntraDirectoryWriter.IsValidId(p.MemberObjectGuid))
                return (null, "ApplyEntraWrite: memberObjectGuid is not a valid id.");
            if (string.Equals(p.MemberObjectGuid, p.ObjectGuid, StringComparison.OrdinalIgnoreCase))
                return (null, "ApplyEntraWrite: a group cannot be a member of itself.");
        }
        else if (op == OpSetAttributes)
        {
            var isGroup = string.Equals(cls, "group", StringComparison.OrdinalIgnoreCase);
            if (!isGroup && !string.Equals(cls, "user", StringComparison.OrdinalIgnoreCase))
                return (null, $"ApplyEntraWrite: {op} applies to a user account or a group, not to '{p.ObjectClass}'.");
            if (CheckAttributes(isGroup, p.Attributes) is { } attributeRefusal) return (null, attributeRefusal);
        }
        else if (!string.Equals(cls, "user", StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"ApplyEntraWrite: {op} applies to a user account, not to '{p.ObjectClass}'.");
        }
        else if (op == OpSetManager && string.IsNullOrWhiteSpace(p.ManagerObjectGuid))
        {
            p.ManagerObjectGuid = null;   // absent, empty and blank are one thing: clear the manager
        }
        else if (op == OpSetManager)
        {
            // An absent or empty manager clears it; anything else must be a well-formed id of another account.
            if (!EntraDirectoryWriter.IsValidId(p.ManagerObjectGuid))
                return (null, "ApplyEntraWrite: managerObjectGuid is not a valid id.");
            if (string.Equals(p.ManagerObjectGuid, p.ObjectGuid, StringComparison.OrdinalIgnoreCase))
                return (null, "ApplyEntraWrite: an account cannot be its own manager.");
        }
        return (p, null);
    }

    /// <summary>
    /// The live group check before a member is added or removed. Null when the change may proceed; otherwise the refusal.
    /// </summary>
    public static string? CheckGroup(EntraDirectoryWriter.GroupFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the group was not found in Entra.";
        // A group that can hold admin roles gives its members those roles. The flag is set only when a group is created
        // and never changes; Entra reports it as true for such a group and as nothing at all for every other group
        // (observed on the first live write, 2026-12-21: an ordinary group read back with the flag absent). So an absent
        // flag on a group that was read is "no". A read that fails never reaches here: it throws, and the change is refused.
        if (live.IsAssignableToRole == true)
            return "ApplyEntraWrite: refused: this group can be given admin roles, so its members are not changed from here.";
        if (live.IsDynamic)
            return "ApplyEntraWrite: refused: Entra fills this group by its own rule, so members cannot be added or removed by hand.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this group is synced from on-premises Active Directory; change its members there.";
        return null;
    }

    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };
}

/// <summary>
/// The ApplyEntraWrite payload, schemaVersion 1. No credential, token or tenant id exists here by design.
/// </summary>
public sealed class ApplyEntraWritePayload
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("sourceConnectionName")] public string? SourceConnectionName { get; set; }
    /// <summary>IdentityCenter's id for the connection. Carried for IdentityCenter's own settlement; never used to pick a credential.</summary>
    [JsonPropertyName("connectionId")] public string? ConnectionId { get; set; }
    [JsonPropertyName("operation")] public string? Operation { get; set; }
    /// <summary>The Entra object id of the account or group being changed.</summary>
    [JsonPropertyName("objectGuid")] public string? ObjectGuid { get; set; }
    [JsonPropertyName("objectClass")] public string? ObjectClass { get; set; }
    /// <summary>The Entra object id of the member, for the membership pair.</summary>
    [JsonPropertyName("memberObjectGuid")] public string? MemberObjectGuid { get; set; }
    [JsonPropertyName("memberDisplayName")] public string? MemberDisplayName { get; set; }
    /// <summary>When the membership ends. IdentityCenter keeps and enforces it and reads it back at settlement; it is not sent to Entra.</summary>
    [JsonPropertyName("icMembershipExpiresAt")] public string? IcMembershipExpiresAt { get; set; }
    /// <summary>SetAttributes only: directory attribute name to its new value; an empty or null value clears it.</summary>
    [JsonPropertyName("attributes")] public Dictionary<string, string?>? Attributes { get; set; }
    /// <summary>AddOwner, RemoveOwner: the Entra object id of the owner.</summary>
    [JsonPropertyName("ownerObjectGuid")] public string? OwnerObjectGuid { get; set; }
    [JsonPropertyName("ownerDisplayName")] public string? OwnerDisplayName { get; set; }
    /// <summary>SetManager: the Entra object id of the manager; absent or empty clears the manager.</summary>
    [JsonPropertyName("managerObjectGuid")] public string? ManagerObjectGuid { get; set; }
    [JsonPropertyName("managerDisplayName")] public string? ManagerDisplayName { get; set; }
    /// <summary>RemoveCredential: the key id of the client secret to remove. Never a secret's value.</summary>
    [JsonPropertyName("keyId")] public string? KeyId { get; set; }
    /// <summary>UpdateOAuthGrantScopes: the scopes the consent is to keep, separated by spaces.</summary>
    [JsonPropertyName("scopes")] public string? Scopes { get; set; }
}

/// <summary>
/// A ceiling on how often something may happen in a moving window, held in memory: a restart empties it, which only
/// ever allows the ceiling's worth again.
/// </summary>
public sealed class SlidingCeiling
{
    private readonly int _max;
    private readonly TimeSpan _window;
    private readonly Queue<DateTime> _taken = new();
    private readonly object _lock = new();

    public SlidingCeiling(int max, TimeSpan window) { _max = max; _window = window; }

    /// <summary>True, and one is counted, while fewer than the ceiling were taken in the window ending now.</summary>
    public bool TryTake(DateTime nowUtc)
    {
        lock (_lock)
        {
            while (_taken.Count > 0 && nowUtc - _taken.Peek() >= _window) _taken.Dequeue();
            if (_taken.Count >= _max) return false;
            _taken.Enqueue(nowUtc);
            return true;
        }
    }
}
