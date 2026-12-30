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
///      Roles are NOT here. Owners, client secrets and consents came with the second switch (P), and assigning a
///      licence with a switch of its own (W); taking a licence away is not sent from here.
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

    /// <summary>
    /// What a password reset or a new account returns beside its message: the new password sealed to the key of
    /// whoever asked (and, for a new account, its id and sign-in name). A licence assignment returns what happened:
    /// the product, whether the account already had it, and whether its usage location was set. Null for every
    /// other change. Never logged.
    /// </summary>
    public string? LastResultJson { get; private set; }

    public async Task<(bool Success, string Message)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        LastResultJson = null;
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

        // (W) A switch each for a new password and for a new account.
        if (op == EntraWriteGate.OpResetPassword && !await _switch.IsOnAsync(EntraWriteSwitch.Passwords))
            return (false, EntraWriteGate.PasswordsSwitchedOff);
        if (op == EntraWriteGate.OpCreateUser && !await _switch.IsOnAsync(EntraWriteSwitch.Create))
            return (false, EntraWriteGate.CreateSwitchedOff);
        if (op == EntraWriteGate.OpDeleteGroup && !await _switch.IsOnAsync(EntraWriteSwitch.GroupRemoval))
            return (false, EntraWriteGate.GroupRemovalSwitchedOff);
        if (op == EntraWriteGate.OpDeleteDevice && !await _switch.IsOnAsync(EntraWriteSwitch.DeviceRemoval))
            return (false, EntraWriteGate.DeviceRemovalSwitchedOff);
        if (op == EntraWriteGate.OpAssignLicence && !await _switch.IsOnAsync(EntraWriteSwitch.Licences))
            return (false, EntraWriteGate.LicencesSwitchedOff);
        // ENTRA-LEAVER-STEPS-01: taking licences away runs under the licences switch; ending sessions under the first one alone, as switching an account off does.
        if (op == EntraWriteGate.OpRemoveLicences && !await _switch.IsOnAsync(EntraWriteSwitch.Licences))
            return (false, EntraWriteGate.LicencesSwitchedOff);
        // ENTRA-FIRST-SIGN-IN-01: a first password is a password set here; it runs under the passwords switch.
        if (op == EntraWriteGate.OpFirstPassword && !await _switch.IsOnAsync(EntraWriteSwitch.Passwords))
            return (false, EntraWriteGate.PasswordsSwitchedOff);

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
                    if (EntraWriteGate.IsDeviceClass(payload.ObjectClass))
                    {
                        // (5) ENTRA-DEVICE-SWITCH-01: read the device live, then everyone registered on it.
                        var device = await writer.GetDeviceFactsAsync(target, ct);
                        var deviceRefusal = EntraWriteGate.CheckDevice(device, enable);
                        foreach (var person in deviceRefusal is null ? device!.PeopleIds : Array.Empty<string>())
                        {
                            var personFacts = await writer.GetAccountFactsAsync(person, ct);
                            var eligible = personFacts is not null && (await ReadReachAsync(writer, person, commandId, op, tenantId.Value, ct)).EligibleForRole;
                            deviceRefusal = EntraWriteGate.CheckDevicePerson(personFacts, eligible);
                            if (deviceRefusal is not null) break;
                        }
                        // A device already in the asked state is answered without a send and without a place under the ceiling.
                        if (deviceRefusal is null && device!.Enabled == enable)
                        {
                            Audit(commandId, op, target, null, tenantId.Value, "device: already in that state, nothing sent");
                            return (true, enable ? $"The Entra device [{device.DisplayName}] was already enabled." : $"The Entra device [{device.DisplayName}] was already disabled.");
                        }
                        if (deviceRefusal is null && !DeviceCeiling.TryTake(DateTime.UtcNow)) deviceRefusal = EntraWriteGate.DeviceCeilingReached;
                        if (deviceRefusal is not null)
                        {
                            Audit(commandId, op, target, null, tenantId.Value, "device: refused: " + deviceRefusal);
                            return (false, deviceRefusal);
                        }
                        Audit(commandId, op, target, null, tenantId.Value, "device: sending");
                        await writer.SetDeviceEnabledAsync(target, enable, ct);
                        Audit(commandId, op, target, null, tenantId.Value, "device: accepted by Entra");
                        return (true, enable ? $"Enabled the Entra device [{device!.DisplayName}]." : $"Disabled the Entra device [{device!.DisplayName}].");
                    }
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
                case EntraWriteGate.OpRevokeSessions:
                case EntraWriteGate.OpRemoveLicences:
                {
                    // (5) ENTRA-LEAVER-STEPS-01: read the account live; an administrator's is handled in Microsoft Entra, as for a switch off.
                    var leaver = await writer.GetAccountFactsAsync(target, ct);
                    var leaverRefusal = EntraWriteGate.CheckLeaverStep(leaver, op);
                    if (leaverRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + leaverRefusal);
                        return (false, leaverRefusal);
                    }
                    if (op == EntraWriteGate.OpRevokeSessions)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "sending");
                        if (!await writer.RevokeSignInSessionsAsync(target, ct))
                        {
                            Audit(commandId, op, target, null, tenantId.Value, "Entra answered that the sessions were not ended");
                            return (false, EntraWriteGate.SessionsNotRevoked);
                        }
                        Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                        return (true, $"Ended the sign-in sessions of the Entra account [{leaver!.DisplayName}]. It has to sign in again everywhere.");
                    }
                    var own = await writer.GetOwnLicenceFactsAsync(target, ct);
                    if (own is null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: the account was not found");
                        return (false, "ApplyEntraWrite: refused: the account was not found in Entra.");
                    }
                    // ENTRA-POLICY-LICENCES-01: one named product (a deprovisioning policy takes them one at a time, so each
                    // can be given back), or every one the account holds of its own.
                    IReadOnlyList<Guid> taking = own.Direct;
                    if (payload.SkuId is { Length: > 0 } named)
                    {
                        var one = Guid.Parse(named);   // Parse proved it an id
                        taking = own.Direct.Where(s => s == one).ToList();
                    }
                    // Nothing of its own to take: answered without a send.
                    if (taking.Count > 0)
                    {
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "sending");
                        await writer.RemoveLicencesAsync(target, taking, ct);
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "accepted by Entra");
                    }
                    else Audit(commandId, op, target, payload.SkuId, tenantId.Value, "holds no such licence of its own, nothing sent");
                    LastResultJson = EntraWriteGate.LicencesRemovedResult(taking, own.ThroughGroups);
                    return (true, EntraWriteGate.LicencesRemovedMessage(leaver!.DisplayName, taking.Count, own.ThroughGroups));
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
                    var removalRefusal = EntraWriteGate.CheckAccountRemoval(await ReadReachAsync(writer, target, commandId, op, tenantId.Value, ct));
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
                case EntraWriteGate.OpDeleteGroup:
                {
                    // (W) ENTRA-GROUP-DELETE-01: read the group live, twice over. Never one that can hold admin roles,
                    //     never a synced one, never one with anything in it, never one with a mail address. A read
                    //     that fails throws, and nothing is deleted.
                    var group = await writer.GetGroupFactsAsync(target, ct);
                    var groupDeleteRefusal = EntraWriteGate.CheckGroupDelete(group, group is null ? null : await writer.GetGroupRemovalFactsAsync(target, ct));
                    if (groupDeleteRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + groupDeleteRefusal);
                        return (false, groupDeleteRefusal);
                    }
                    if (!GroupDeleteCeiling.TryTake(DateTime.UtcNow))
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + EntraWriteGate.GroupDeleteCeilingReached);
                        return (false, EntraWriteGate.GroupDeleteCeilingReached);
                    }
                    Audit(commandId, op, target, null, tenantId.Value, "sending");
                    await writer.DeleteGroupAsync(target, ct);
                    Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                    return (true, $"Deleted the Entra group [{group!.DisplayName}].");
                }
                case EntraWriteGate.OpDeleteDevice:
                {
                    // (W) ENTRA-DEVICE-DELETE-01: read the device live, then everyone registered on it. Never one that
                    //     is still switched on, one a management service holds, one joined on-premises, or an
                    //     administrator's. A read that fails throws, and nothing is deleted.
                    var device = await writer.GetDeviceFactsAsync(target, ct);
                    var deviceDeleteRefusal = EntraWriteGate.CheckDeviceDelete(device, DateTimeOffset.UtcNow);
                    foreach (var person in deviceDeleteRefusal is null ? device!.PeopleIds : Array.Empty<string>())
                    {
                        var personFacts = await writer.GetAccountFactsAsync(person, ct);
                        var eligible = personFacts is not null && (await ReadReachAsync(writer, person, commandId, op, tenantId.Value, ct)).EligibleForRole;
                        deviceDeleteRefusal = EntraWriteGate.CheckDevicePerson(personFacts, eligible, deleting: true);
                        if (deviceDeleteRefusal is not null) break;
                    }
                    // Two ceilings, the day's first: a slot of the hour is never spent on a delete the day refuses.
                    if (deviceDeleteRefusal is null && !DeviceDeleteDayCeiling.TryTake(DateTime.UtcNow)) deviceDeleteRefusal = EntraWriteGate.DeviceDeleteDayCeilingReached;
                    if (deviceDeleteRefusal is null && !DeviceDeleteCeiling.TryTake(DateTime.UtcNow)) deviceDeleteRefusal = EntraWriteGate.DeviceDeleteCeilingReached;
                    if (deviceDeleteRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "device: refused: " + deviceDeleteRefusal);
                        return (false, deviceDeleteRefusal);
                    }
                    Audit(commandId, op, target, null, tenantId.Value, "device: sending");
                    await writer.DeleteDeviceAsync(target, ct);
                    Audit(commandId, op, target, null, tenantId.Value, "device: accepted by Entra");
                    return (true, $"Deleted the Entra device [{device!.DisplayName}].");
                }
                case EntraWriteGate.OpResetPassword:
                {
                    // (W) Read the account live: never an administrator's, never one whose password a directory keeps.
                    var live = await writer.GetAccountFactsAsync(target, ct);
                    var resetRefusal = EntraWriteGate.CheckPasswordReset(live);
                    if (resetRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + resetRefusal);
                        return (false, resetRefusal);
                    }
                    // (W) What the account check cannot see: a role it can switch on for itself, an app or a group it
                    //     owns. Whoever holds its new password holds those. A read that fails throws, and nothing is reset.
                    var reachRefusal = EntraWriteGate.CheckPasswordResetReach(await ReadReachAsync(writer, target, commandId, op, tenantId.Value, ct));
                    if (reachRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + reachRefusal);
                        return (false, reachRefusal);
                    }
                    if (!ResetCeiling.TryTake(DateTime.UtcNow))
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + EntraWriteGate.ResetCeilingReached);
                        return (false, EntraWriteGate.ResetCeilingReached);
                    }
                    var password = AgentPasswordGenerator.Generate(AgentPasswordGenerator.DefaultLength);
                    try
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "sending");
                        await writer.ResetPasswordAsync(target, password, ct);
                        Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                        LastResultJson = AdAgentWriteExecutor.SealToRecipient(password, payload.RecipientPublicKeyJwk!, payload.RecipientKeyFp);
                    }
                    finally { password = null!; }   // the only reference; never logged, never in a message
                    return (true, $"Reset the password of the Entra account [{live!.DisplayName}]; sealed to recipient key {payload.RecipientKeyFp}. The account chooses a new one at its next sign-in.");
                }
                case EntraWriteGate.OpFirstPassword:
                {
                    // (W) ENTRA-FIRST-SIGN-IN-01: everything a reset reads, and that the account has never been used.
                    var live = await writer.GetAccountFactsAsync(target, ct);
                    var firstRefusal = EntraWriteGate.CheckPasswordReset(live)
                        ?? EntraWriteGate.CheckPasswordResetReach(await ReadReachAsync(writer, target, commandId, op, tenantId.Value, ct))
                        ?? EntraWriteGate.CheckFirstUse(await writer.GetFirstUseFactsAsync(target, ct), DateTimeOffset.UtcNow);
                    if (firstRefusal is not null)
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + firstRefusal);
                        return (false, firstRefusal);
                    }
                    // The same ceiling a reset is under: a first password is a new password.
                    if (!ResetCeiling.TryTake(DateTime.UtcNow))
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "refused: " + EntraWriteGate.ResetCeilingReached);
                        return (false, EntraWriteGate.ResetCeilingReached);
                    }
                    var password = AgentPasswordGenerator.Generate(AgentPasswordGenerator.DefaultLength);
                    try
                    {
                        Audit(commandId, op, target, null, tenantId.Value, "sending");
                        // One change: the account is never on with a password nobody was given, nor given one and left off.
                        await writer.SetFirstPasswordAsync(target, password, ct);
                        Audit(commandId, op, target, null, tenantId.Value, "accepted by Entra");
                        LastResultJson = AdAgentWriteExecutor.SealToRecipient(password, payload.RecipientPublicKeyJwk!, payload.RecipientKeyFp);
                    }
                    finally { password = null!; }   // the only reference; never logged, never in a message
                    return (true, $"Set the first password of the Entra account [{live!.DisplayName}] and switched it on; sealed to recipient key {payload.RecipientKeyFp}. The account chooses a new one at its first sign-in.");
                }
                case EntraWriteGate.OpCreateUser:
                {
                    var (account, _) = EntraWriteGate.NewAccountFrom(payload.Attributes);   // Parse proved it whole
                    // (W) Read the organisation live: the sign-in name ends in a domain it has verified, and is free.
                    var domainRefusal = EntraWriteGate.CheckNewAccountDomain(account!.UserPrincipalName, await writer.GetVerifiedDomainsAsync(ct));
                    if (domainRefusal is not null)
                    {
                        Audit(commandId, op, account.UserPrincipalName, null, tenantId.Value, "refused: " + domainRefusal);
                        return (false, domainRefusal);
                    }
                    if (await writer.SignInNameTakenAsync(account.UserPrincipalName, ct))
                    {
                        Audit(commandId, op, account.UserPrincipalName, null, tenantId.Value, "refused: " + EntraWriteGate.SignInNameTaken);
                        return (false, EntraWriteGate.SignInNameTaken);
                    }
                    if (!CreateCeiling.TryTake(DateTime.UtcNow))
                    {
                        Audit(commandId, op, account.UserPrincipalName, null, tenantId.Value, "refused: " + EntraWriteGate.CreateCeilingReached);
                        return (false, EntraWriteGate.CreateCeilingReached);
                    }
                    var password = AgentPasswordGenerator.Generate(AgentPasswordGenerator.DefaultLength);
                    try
                    {
                        Audit(commandId, op, account.UserPrincipalName, null, tenantId.Value, "sending");
                        var newId = await writer.CreateUserAsync(account, password, ct);
                        Audit(commandId, op, newId, null, tenantId.Value, "accepted by Entra");
                        LastResultJson = EntraWriteGate.CreatedResult(
                            AdAgentWriteExecutor.SealToRecipient(password, payload.RecipientPublicKeyJwk!, payload.RecipientKeyFp), newId, account);
                    }
                    finally { password = null!; }
                    return (true, $"Created the Entra account [{account.DisplayName}] ({account.UserPrincipalName}), switched off. Its first password is sealed to recipient key {payload.RecipientKeyFp}.");
                }
                case EntraWriteGate.OpAssignLicence:
                {
                    var skuId = Guid.Parse(payload.SkuId!);   // Parse proved it an id
                    // (W) M365-LICENCE-IN-RUN-01: read the account live, then what the organisation holds. A read
                    //     that fails throws, and nothing is assigned.
                    var holder = await writer.GetAccountLicenceFactsAsync(target, ct);
                    var (plan, licenceRefusal) = EntraWriteGate.PlanLicence(holder, holder is null ? null : await writer.GetProductsAsync(ct), skuId, payload.UsageLocation);
                    if (plan is null)
                    {
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "refused: " + licenceRefusal);
                        return (false, licenceRefusal!);
                    }
                    // An account that already holds it is answered without a send and without a place under the ceiling.
                    if (plan.AlreadyAssigned)
                    {
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "already assigned, nothing sent");
                        LastResultJson = EntraWriteGate.LicenceResult(skuId, plan.PartNumber, alreadyAssigned: true, usageLocationSet: false);
                        return (true, $"The Entra account [{holder!.DisplayName}] already had a licence of {plan.PartNumber}.");
                    }
                    // (5) Security review 2026-12-28: setting a usage location is an attribute change, and follows the
                    //     rule every attribute change follows. Read only when one would be set; the licence itself
                    //     is still assigned to an administrator's or a synced account that has a usage location.
                    string? ceilingRefusal = plan.UsageLocationToSet is null ? null
                        : EntraWriteGate.CheckUsageLocationEdit(await writer.GetAccountFactsAsync(target, ct));
                    // Two ceilings, the day's first: a slot of the hour is never spent on an assignment the day refuses.
                    if (ceilingRefusal is null && !LicenceDayCeiling.TryTake(DateTime.UtcNow)) ceilingRefusal = EntraWriteGate.LicenceDayCeilingReached;
                    if (ceilingRefusal is null && !LicenceCeiling.TryTake(DateTime.UtcNow)) ceilingRefusal = EntraWriteGate.LicenceCeilingReached;
                    if (ceilingRefusal is not null)
                    {
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "refused: " + ceilingRefusal);
                        return (false, ceilingRefusal);
                    }
                    // Only for an account that has none: a usage location it already has is never changed.
                    if (plan.UsageLocationToSet is { } location)
                    {
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "sending usage location " + location);
                        await writer.SetUsageLocationAsync(target, location, ct);
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "usage location accepted by Entra");
                    }
                    Audit(commandId, op, target, payload.SkuId, tenantId.Value, "sending");
                    try
                    {
                        // LICENCE-USAGE-LOCATION-WAIT-01 (first live licence, 2026-12-30: "License assignment cannot be
                        // done for user with invalid usage location", one second after the location was accepted):
                        // Microsoft Entra takes a moment to register a usage location it has just been given. Only
                        // after this command set one, only for that answer, and only so many times.
                        for (var attempt = 0; ; attempt++)
                        {
                            try
                            {
                                await writer.AssignLicenceAsync(target, skuId, ct);
                                break;
                            }
                            catch (Exception notYet) when (plan.UsageLocationToSet is not null && attempt < EntraWriteGate.UsageLocationWaits.Count
                                                           && EntraWriteGate.IsUsageLocationNotRegisteredYet(notYet))
                            {
                                Audit(commandId, op, target, payload.SkuId, tenantId.Value, "usage location not registered by Entra yet, asking again");
                                await Task.Delay(EntraWriteGate.UsageLocationWaits[attempt], ct);
                            }
                        }
                    }
                    catch (Exception ex) when (plan.UsageLocationToSet is not null && !(ex is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        // Half was done: say so. Graph's own error text stays in the local log, as for every failure.
                        _logger.LogError(ex, "ApplyEntraWrite {CommandId} ({Operation}) threw after the usage location was set.", commandId, op);
                        Audit(commandId, op, target, payload.SkuId, tenantId.Value, "usage location set, licence NOT assigned");
                        return (false, EntraWriteGate.LicenceNotAssignedAfterUsageLocation(plan));
                    }
                    Audit(commandId, op, target, payload.SkuId, tenantId.Value, "accepted by Entra");
                    LastResultJson = EntraWriteGate.LicenceResult(skuId, plan.PartNumber, alreadyAssigned: false, usageLocationSet: plan.UsageLocationToSet is not null);
                    return (true, EntraWriteGate.LicenceAssignedMessage(holder!.DisplayName, plan));
                }
                case EntraWriteGate.OpAddOwner when EntraWriteGate.IsGroupClass(payload.ObjectClass):
                case EntraWriteGate.OpRemoveOwner when EntraWriteGate.IsGroupClass(payload.ObjectClass):
                {
                    // (P) ENTRA-GROUP-OWNERS-01: read the group live. An owner decides who is in the group, so a group
                    //     that can hold admin roles is never given one from here, and a synced group is owned in its directory.
                    var group = await writer.GetGroupFactsAsync(target, ct);
                    var groupOwner = payload.OwnerObjectGuid!;
                    var groupRefusal = EntraWriteGate.CheckGroupOwnerChange(group);
                    if (groupRefusal is null && op == EntraWriteGate.OpAddOwner)
                        groupRefusal = EntraWriteGate.CheckOwner(await writer.GetOwnerFactsAsync(groupOwner, ct))?.Replace("of an app", "of a group");
                    if (groupRefusal is not null)
                    {
                        Audit(commandId, op, target, groupOwner, tenantId.Value, "refused: " + groupRefusal);
                        return (false, groupRefusal);
                    }
                    Audit(commandId, op, target, groupOwner, tenantId.Value, "sending");
                    if (op == EntraWriteGate.OpAddOwner)
                    {
                        var addedOwner = await writer.AddGroupOwnerAsync(target, groupOwner, ct);
                        Audit(commandId, op, target, groupOwner, tenantId.Value, addedOwner ? "accepted by Entra" : "already an owner");
                        return (true, addedOwner
                            ? $"Added [{groupOwner}] as an owner of the Entra group [{group!.DisplayName}]."
                            : $"[{groupOwner}] was already an owner of the Entra group [{group!.DisplayName}].");
                    }
                    var removedOwner = await writer.RemoveGroupOwnerAsync(target, groupOwner, ct);
                    Audit(commandId, op, target, groupOwner, tenantId.Value, removedOwner ? "accepted by Entra" : "was not an owner");
                    return (true, removedOwner
                        ? $"Removed [{groupOwner}] as an owner of the Entra group [{group!.DisplayName}]."
                        : $"[{groupOwner}] was not an owner of the Entra group [{group!.DisplayName}].");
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
    private static readonly SlidingCeiling ResetCeiling = new(EntraWriteGate.MaxPasswordResetsPerHour, TimeSpan.FromHours(1));
    private static readonly SlidingCeiling GroupDeleteCeiling = new(EntraWriteGate.MaxGroupDeletesPerHour, TimeSpan.FromHours(1));
    private static readonly SlidingCeiling CreateCeiling = new(EntraWriteGate.MaxCreatesPerHour, TimeSpan.FromHours(1));
    private static readonly SlidingCeiling LicenceCeiling = new(EntraWriteGate.MaxLicenceAssignmentsPerHour, TimeSpan.FromHours(1));
    private static readonly SlidingCeiling LicenceDayCeiling = new(EntraWriteGate.MaxLicenceAssignmentsPerDay, TimeSpan.FromDays(1));
    private static readonly SlidingCeiling DeviceCeiling = new(EntraWriteGate.MaxDeviceSwitchesPerHour, TimeSpan.FromHours(1));
    private static readonly SlidingCeiling DeviceDeleteCeiling = new(EntraWriteGate.MaxDeviceDeletesPerHour, TimeSpan.FromHours(1));
    private static readonly SlidingCeiling DeviceDeleteDayCeiling = new(EntraWriteGate.MaxDeviceDeletesPerDay, TimeSpan.FromDays(1));

    /// <summary>
    /// What the account check cannot see, with one audit line when the eligibility half was answered by "this
    /// organisation has no licence for role eligibility" and so taken as nobody eligible (security review 2026-12-24).
    /// </summary>
    private async Task<EntraDirectoryWriter.RemovalFacts> ReadReachAsync(EntraDirectoryWriter writer, string accountId, Guid commandId, string op, Guid tenantId, CancellationToken ct)
    {
        var reach = await writer.GetRemovalFactsAsync(accountId, ct);
        if (reach.EligibilityUnlicensed)
            Audit(commandId, op, accountId, null, tenantId, "role eligibility not read: no licence for it in this organisation; taken as none");
        return reach;
    }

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

    /// <summary>ENTRA-USER-PASSWORD-01: a new password, made here and returned sealed. Runs only while its own switch is on.</summary>
    public const string OpResetPassword = "ResetPassword";

    /// <summary>ENTRA-USER-CREATE-01: a new member account, made switched off. Runs only while its own switch is on.</summary>
    public const string OpCreateUser = "CreateUser";

    /// <summary>ENTRA-LEAVER-STEPS-01: ends every sign-in session of a user account. Runs while the first switch is on, as a switch off does.</summary>
    public const string OpRevokeSessions = "RevokeSignInSessions";

    /// <summary>ENTRA-LEAVER-STEPS-01: takes away every licence a user account holds of its own. Runs only while the licences switch is on.</summary>
    public const string OpRemoveLicences = "RemoveLicenses";

    public const string SessionsNotRevoked =
        "ApplyEntraWrite: Microsoft Entra answered that the sign-in sessions were not ended. Ask again, or end them in Microsoft Entra.";

    /// <summary>The live account check before a leaver's sessions are ended or its licences taken away. Null when it may proceed.</summary>
    public static string? CheckLeaverStep(EntraDirectoryWriter.AccountFacts? live, string operation)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        var what = operation == OpRevokeSessions ? "End its sign-in sessions" : "Remove its licences";
        if (live.HoldsAdminRole) return $"ApplyEntraWrite: refused: this account holds an admin role. {what} in Microsoft Entra.";
        if (live.InAdminRoleGroup) return $"ApplyEntraWrite: refused: this account is in a group that can be given admin roles. {what} in Microsoft Entra.";
        return null;
    }

    public static string LicencesRemovedMessage(string? displayName, int removed, int throughGroups)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? "the account" : $"[{displayName}]";
        var said = removed == 0 ? $"The Entra account {name} held no licence of its own, so none was removed."
            : $"Removed {removed} licence{(removed == 1 ? "" : "s")} from the Entra account {name}.";
        return throughGroups == 0 ? said
            : string.Concat(said, $" It still holds {throughGroups} through a group; taking it out of the group takes {(throughGroups == 1 ? "that" : "those")} away.");
    }

    public static string LicencesRemovedResult(IReadOnlyCollection<Guid> removed, int throughGroups) =>
        JsonSerializer.Serialize(new { removedSkuIds = removed.Select(s => s.ToString("D")).ToArray(), throughGroups });

    /// <summary>
    /// ENTRA-FIRST-SIGN-IN-01: the first password of an account that has never been used, and switching it on, in one
    /// change. Runs only while the passwords switch is on. A job server that does not know the name refuses it.
    /// </summary>
    public const string OpFirstPassword = "SetFirstPassword";

    /// <summary>How long after it was made an account can still be given its first password here.</summary>
    public const int FirstUseDays = 30;

    /// <summary>How far apart Microsoft Entra may record an account's making and the setting of the password it was made with.</summary>
    public static readonly TimeSpan FirstUseSlack = TimeSpan.FromMinutes(10);

    /// <summary>
    /// ENTRA-FIRST-SIGN-IN-01: the live check that an account has never been used: it is switched off, it was made
    /// lately, and its password is the one it was made with. Anything not known is not taken as so. Null when the
    /// first password may be set; otherwise the refusal.
    /// </summary>
    public static string? CheckFirstUse(EntraDirectoryWriter.FirstUseFacts? live, DateTimeOffset now)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        if (live.Enabled != false)
            return "ApplyEntraWrite: refused: this account is switched on already, so its first sign-in is not handed over. Reset its password instead.";
        if (live.CreatedAt is not { } made || live.LastPasswordChangeAt is not { } changed)
            return "ApplyEntraWrite: refused: Microsoft Entra did not say when this account was made or when its password was last set, so it is not known to be unused. Reset its password and switch it on in Microsoft Entra.";
        if (now - made > TimeSpan.FromDays(FirstUseDays))
            return $"ApplyEntraWrite: refused: this account was made more than {FirstUseDays} days ago, so its first sign-in is not handed over. Reset its password and switch it on in Microsoft Entra.";
        if ((changed - made).Duration() > FirstUseSlack)
            return "ApplyEntraWrite: refused: this account's password was set again after the account was made, so somebody may hold it. Reset its password and switch it on in Microsoft Entra.";
        return null;
    }

    /// <summary>ENTRA-GROUP-DELETE-01: an empty group with no mail address is deleted. Runs only while its own switch is on.</summary>
    public const string OpDeleteGroup = "DeleteGroup";

    public const int MaxGroupDeletesPerHour = 10;

    /// <summary>
    /// M365-LICENCE-IN-RUN-01: one licence of one product the organisation holds, given to an account. Runs only
    /// while its own switch is on. The name is the one IdentityCenter sends.
    /// </summary>
    public const string OpAssignLicence = "AssignLicense";

    /// <summary>How many licences this job server assigns in an hour, whoever asks: three for each account it may create in one.</summary>
    public const int MaxLicenceAssignmentsPerHour = 30;

    /// <summary>Security review 2026-12-28: and in a day, so an hour's worth every hour does not empty a product.</summary>
    public const int MaxLicenceAssignmentsPerDay = 100;

    /// <summary>
    /// LICENCE-USAGE-LOCATION-WAIT-01: how long a licence is asked for again after this job server has just set the
    /// account's usage location and Microsoft Entra answers that it has none: one wait before each further ask, a
    /// minute in all.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> UsageLocationWaits =
        new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30) };

    /// <summary>True for Microsoft Entra's answer that the account has no valid usage location, and for nothing else.</summary>
    public static bool IsUsageLocationNotRegisteredYet(Exception? answer) =>
        answer is Microsoft.Graph.Models.ODataErrors.ODataError && answer.Message.Contains("invalid usage location", StringComparison.OrdinalIgnoreCase);

    public const string LicenceDayCeilingReached =
        "ApplyEntraWrite: refused: this job server has assigned as many licences as it assigns in one day. Try again tomorrow, or assign it in Microsoft Entra.";
    public const string GuestNotLicensed =
        "ApplyEntraWrite: refused: this account is a guest, not a member of this organisation. A guest is given a licence in Microsoft Entra, not from here.";

    /// <summary>
    /// The live check before a usage location is set on an account that has none: the rule of every attribute change
    /// (<see cref="CheckAccountEdit"/>), in words that say what to do about the licence. Null when it may be set.
    /// </summary>
    public static string? CheckUsageLocationEdit(EntraDirectoryWriter.AccountFacts? live)
    {
        if (CheckAccountEdit(live) is null) return null;
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        return live.HoldsAdminRole || live.InAdminRoleGroup
            ? "ApplyEntraWrite: refused: this account has no usage location, and an administrator's details are not changed from here. Set its usage location in Microsoft Entra, then assign the licence again."
            : "ApplyEntraWrite: refused: this account has no usage location, and it is synced from on-premises Active Directory. Set its usage location there or in Microsoft Entra, then assign the licence again.";
    }

    /// <summary>What is said when the usage location was set and the licence then was not assigned: both halves, plainly.</summary>
    public static string LicenceNotAssignedAfterUsageLocation(LicencePlan plan) =>
        $"ApplyEntraWrite: AssignLicense failed: the account's usage location was set to {plan.UsageLocationToSet}, and the licence of {plan.PartNumber} was not assigned (see the Conduit agent log). Assign the licence again.";

    public const string LicencesSwitchedOff =
        "ApplyEntraWrite: this job server does not assign licences yet. An administrator switches that on in Conduit, under Configuration, General.";
    public const string LicenceCeilingReached =
        "ApplyEntraWrite: refused: this job server has assigned as many licences as it assigns in an hour. Try again later, or assign it in Microsoft Entra.";
    public const string UsageLocationNeeded =
        "ApplyEntraWrite: refused: this account has no usage location, and one is needed before a licence can be assigned. Set the account's usage location (a two-letter country code), then assign the licence again.";
    public const string UsageLocationMalformed =
        "ApplyEntraWrite: the usage location is a two-letter country code.";

    /// <summary>True for exactly two letters, which is all a usage location may be.</summary>
    public static bool IsUsageLocation(string? value) => value is { Length: 2 } && value.All(char.IsAsciiLetter);

    /// <summary>
    /// What a licence assignment is to do, once the live reads allow it. <paramref name="UsageLocationToSet"/> is
    /// null unless the account has no usage location and one was given. <paramref name="InGracePeriod"/>: the
    /// organisation's subscription has run out and Microsoft still lets its licences be used and assigned.
    /// </summary>
    public sealed record LicencePlan(string PartNumber, bool AlreadyAssigned, string? UsageLocationToSet, bool InGracePeriod);

    /// <summary>
    /// The live check before a licence is assigned: the plan, or null and the refusal. In order: the account exists
    /// and is a member (a guest is licensed in Microsoft Entra);
    /// the organisation holds the product; an account that already holds it has nothing to do (asked before the
    /// seats are counted, so asking again never fails on a full product); the subscription is active or in its grace
    /// period; a licence of it is free; the account has a usage location or is given one.
    ///
    /// NOT refused: an administrator's account. A licence gives an account services (a mailbox, apps); it gives
    /// nobody a way into the account and changes nothing people trust about it, which is what the switch-off and
    /// the details checks protect. The usage location is set only where there was none, and that write has the
    /// attribute rule of its own (<see cref="CheckUsageLocationEdit"/>).
    /// </summary>
    public static (LicencePlan? Plan, string? Refusal) PlanLicence(EntraDirectoryWriter.AccountLicenceFacts? account,
        IReadOnlyList<EntraDirectoryWriter.ProductFacts>? products, Guid skuId, string? usageLocation)
    {
        if (account is null) return (null, "ApplyEntraWrite: refused: the account was not found in Entra.");
        if (!account.IsMember) return (null, GuestNotLicensed);
        if (products is null) return (null, "ApplyEntraWrite: refused: the organisation's products could not be read.");
        var product = products.FirstOrDefault(p => p.SkuId == skuId);
        if (product is null)
            return (null, $"ApplyEntraWrite: refused: this organisation does not hold the product with id {skuId:D}.");
        // The part number is Microsoft's own name for the product ("O365_BUSINESS_PREMIUM"); without one, its id.
        var part = string.IsNullOrWhiteSpace(product.PartNumber) || product.PartNumber.Any(char.IsControl) ? skuId.ToString("D") : product.PartNumber.Trim();
        var status = product.CapabilityStatus?.Trim();
        var grace = string.Equals(status, "Warning", StringComparison.OrdinalIgnoreCase);
        if (account.SkuIds.Contains(skuId)) return (new LicencePlan(part, true, null, grace), null);
        if (!grace && !string.Equals(status, "Enabled", StringComparison.OrdinalIgnoreCase))
        {
            var reported = status is { Length: > 0 and <= 32 } && status.All(char.IsAsciiLetter) ? status : "unknown";
            return (null, $"ApplyEntraWrite: refused: the organisation's subscription for {part} is not active (Microsoft reports it as {reported}). Renew it, then assign the licence again.");
        }
        if (product.Seats <= 0)
            return (null, $"ApplyEntraWrite: refused: the organisation has no licence of {part} to assign.");
        if (product.Consumed >= product.Seats)
            return (null, $"ApplyEntraWrite: refused: no licence of {part} is free: {(product.Consumed == product.Seats ? "all " : "")}{product.Consumed} of {product.Seats} are in use.");
        if (account.UsageLocation is not null) return (new LicencePlan(part, false, null, grace), null);
        return IsUsageLocation(usageLocation)
            ? (new LicencePlan(part, false, usageLocation!.ToUpperInvariant(), grace), null)
            : (null, UsageLocationNeeded);
    }

    /// <summary>What is said when a licence was assigned: the account, the product, and anything done or found on the way.</summary>
    public static string LicenceAssignedMessage(string? displayName, LicencePlan plan) => string.Concat(
        $"Assigned a licence of {plan.PartNumber} to the Entra account [{displayName}].",
        plan.UsageLocationToSet is null ? "" : $" The account had no usage location, so it was set to {plan.UsageLocationToSet} first.",
        plan.InGracePeriod ? $" The organisation's subscription for {plan.PartNumber} has run out and is in its grace period: renew it, or this licence stops working." : "");

    /// <summary>The result a licence assignment returns, so IdentityCenter records what happened without reading the message.</summary>
    public static string LicenceResult(Guid skuId, string partNumber, bool alreadyAssigned, bool usageLocationSet) =>
        new System.Text.Json.Nodes.JsonObject
        {
            ["skuId"] = skuId.ToString("D"),
            ["skuPartNumber"] = partNumber,
            ["alreadyAssigned"] = alreadyAssigned,
            ["usageLocationSet"] = usageLocationSet,
        }.ToJsonString();

    /// <summary>ENTRA-DEVICE-SWITCH-01: how many devices this job server switches on or off in an hour, whoever asks.</summary>
    public const int MaxDeviceSwitchesPerHour = 20;

    /// <summary>More people than this registered on one device are not read one by one; the device is refused.</summary>
    public const int MaxDevicePeople = 10;

    public const string DeviceCeilingReached =
        "ApplyEntraWrite: refused: this job server has switched as many devices on or off as it does in one hour. Try again later, or switch the device in Microsoft Entra.";

    public static bool IsDeviceClass(string? objectClass) => string.Equals(objectClass?.Trim(), "device", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ENTRA-DEVICE-SWITCH-01: the live check before a device is switched on or off. Null when the people registered
    /// on it may be read next; otherwise the refusal. Entra lets an app switch a Windows device only, and a device
    /// joined to an on-premises domain takes its state from there.
    /// </summary>
    public static string? CheckDevice(EntraDirectoryWriter.DeviceFacts? live, bool enable)
    {
        if (live is null) return "ApplyEntraWrite: refused: the device was not found in Entra.";
        if (live.SyncedFromOnPremises || string.Equals(live.TrustType?.Trim(), "ServerAd", StringComparison.OrdinalIgnoreCase))
            return "ApplyEntraWrite: refused: this device is joined to an on-premises domain. Switch its computer account on or off in Active Directory.";
        if (!string.Equals(live.OperatingSystem?.Trim(), "Windows", StringComparison.OrdinalIgnoreCase))
            return "ApplyEntraWrite: refused: Microsoft Entra lets a job server switch only a Windows device on or off. Switch this one in Microsoft Entra.";
        if (!string.IsNullOrWhiteSpace(live.ProfileType) && !string.Equals(live.ProfileType.Trim(), "RegisteredDevice", StringComparison.OrdinalIgnoreCase))
            return "ApplyEntraWrite: refused: this is not a person's registered device (it is a printer, a shared device or another kind). Switch it on or off in Microsoft Entra.";
        if (live.PeopleUnread || live.PeopleIds.Count > MaxDevicePeople)
            return "ApplyEntraWrite: refused: the people registered on this device could not all be read. Switch it on or off in Microsoft Entra.";
        // Security review: with nobody registered there is no one to read, so whose device it was is not known.
        // Switching it off is the safe direction; switching it on is not done from here.
        if (enable && live.PeopleIds.Count == 0)
            return "ApplyEntraWrite: refused: nobody is registered on this device, so whose it was cannot be checked. Enable it in Microsoft Entra.";
        return null;
    }

    /// <summary>
    /// One person registered on the device, read live. A device an administrator signs in on is not switched from
    /// here: switching it off locks that administrator out of it, and switching it on gives it back unexamined.
    /// </summary>
    public static string? CheckDevicePerson(EntraDirectoryWriter.AccountFacts? person, bool eligibleForRole, bool deleting = false)
    {
        var there = deleting ? "Delete it in Microsoft Entra." : "Switch it on or off in Microsoft Entra.";
        if (person is null)
            return "ApplyEntraWrite: refused: someone registered on this device could not be read. " + there;
        if (person.HoldsAdminRole || person.InAdminRoleGroup || eligibleForRole)
            return "ApplyEntraWrite: refused: this device is registered to an administrator. " + there;
        return null;
    }

    /// <summary>ENTRA-DEVICE-DELETE-01: the job server's name for deleting a device's record.</summary>
    public const string OpDeleteDevice = "DeleteDevice";

    public const int MaxDeviceDeletesPerHour = 10;
    public const int MaxDeviceDeletesPerDay = 30;

    /// <summary>
    /// Security review 2026-12-25: the one condition IdentityCenter cannot bring about. A device is deleted only when
    /// Entra itself says nobody has signed in on it for this many days; switching it off first is not enough, since
    /// the same caller can do that a moment earlier.
    /// </summary>
    public const int DeviceStaleDays = 30;

    public const string DeviceDeleteDayCeilingReached =
        "ApplyEntraWrite: refused: this job server has deleted as many devices as it deletes in one day. Try again tomorrow, or delete the device in Microsoft Entra.";

    public const string DeviceRemovalSwitchedOff =
        "ApplyEntraWrite: this job server does not delete devices yet. An administrator switches that on in Conduit, under Configuration, General.";
    public const string DeviceDeleteCeilingReached =
        "ApplyEntraWrite: refused: this job server has deleted as many devices as it deletes in one hour. Try again later, or delete the device in Microsoft Entra.";

    /// <summary>
    /// ENTRA-DEVICE-DELETE-01: the live check before a device's record is deleted. Null when the people registered on
    /// it may be read next; otherwise the refusal. A device is deleted only after it has been switched off, never
    /// while a management service holds it, and never one that takes its state from an on-premises domain.
    /// </summary>
    public static string? CheckDeviceDelete(EntraDirectoryWriter.DeviceFacts? live, DateTimeOffset now)
    {
        if (live is null) return "ApplyEntraWrite: refused: the device was not found in Entra.";
        if (live.SyncedFromOnPremises || string.Equals(live.TrustType?.Trim(), "ServerAd", StringComparison.OrdinalIgnoreCase))
            return "ApplyEntraWrite: refused: this device is joined to an on-premises domain. Delete its computer account in Active Directory.";
        if (!string.IsNullOrWhiteSpace(live.ProfileType) && !string.Equals(live.ProfileType.Trim(), "RegisteredDevice", StringComparison.OrdinalIgnoreCase))
            return "ApplyEntraWrite: refused: this is not a person's registered device (it is a printer, a shared device or another kind). Delete it in Microsoft Entra.";
        if (live.IsManaged == true)
            return "ApplyEntraWrite: refused: a device management service still manages this device. Retire or delete it there first.";
        if (live.EnrolledForSetup)
            return "ApplyEntraWrite: refused: this device is registered for Windows Autopilot. Remove that registration first, then delete it in Microsoft Entra.";
        if (live.LastSignIn is not { } lastSignIn || lastSignIn > now.AddDays(-DeviceStaleDays))
            return $"ApplyEntraWrite: refused: only a device nobody has signed in on for {DeviceStaleDays} days is deleted from here, and Microsoft Entra does not say that of this one. Delete it in Microsoft Entra.";
        if (live.Enabled != false)
            return "ApplyEntraWrite: refused: a device that is still switched on is not deleted. Disable the device first, then delete it.";
        if (live.PeopleUnread || live.PeopleIds.Count > MaxDevicePeople)
            return "ApplyEntraWrite: refused: the people registered on this device could not all be read. Delete it in Microsoft Entra.";
        return null;
    }

    public const string GroupRemovalSwitchedOff =
        "ApplyEntraWrite: this job server does not delete groups yet. An administrator switches that on in Conduit, under Configuration, General.";
    public const string GroupDeleteCeilingReached =
        "ApplyEntraWrite: refused: this job server has deleted as many groups as it deletes in one hour. Try again later, or delete the group in Microsoft Entra.";

    /// <summary>
    /// The live check before a group is deleted. Null when it may be. A group with nothing in it gives nobody
    /// anything today: that is the rule, and a group with members is refused until they are removed. A group with a
    /// mail address carries a mailbox, and often a site or a team. NOT read: people who may switch membership on for
    /// themselves (eligible, not members), and what still points at the group (an access policy, an app or Azure role).
    /// </summary>
    public static string? CheckGroupDelete(EntraDirectoryWriter.GroupFacts? live, EntraDirectoryWriter.GroupRemovalFacts? removal)
    {
        if (live is null) return "ApplyEntraWrite: refused: the group was not found in Entra.";
        if (live.IsAssignableToRole == true)
            return "ApplyEntraWrite: refused: this group can be given admin roles. It is deleted in Microsoft Entra.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this group is synced from on-premises Active Directory; delete it there.";
        // Security review 2026-12-24: a group Entra fills by rule reads empty while the rule is still being worked
        // out, or matches nobody today; deleting it takes away what Entra was about to give.
        if (live.IsDynamic)
            return "ApplyEntraWrite: refused: Entra fills this group by its own rule. Delete it in Microsoft Entra.";
        if (removal is null) return "ApplyEntraWrite: refused: the group's members could not be read.";
        if (removal.HasLicences)
            return "ApplyEntraWrite: refused: this group assigns licences. Remove them from it first, then delete it.";
        if (removal.MailEnabled)
            return "ApplyEntraWrite: refused: this group has a mail address, so a mailbox, a site or a team may belong to it. Delete it in Microsoft 365.";
        if (removal.HasMembers)
            return "ApplyEntraWrite: refused: this group still has members. Remove them first, then delete it.";
        return null;
    }

    public const int MaxPasswordResetsPerHour = 20;
    public const int MaxCreatesPerHour = 10;

    public const string PasswordsSwitchedOff =
        "ApplyEntraWrite: this job server does not reset passwords yet. An administrator switches that on in Conduit, under Configuration, General.";
    public const string CreateSwitchedOff =
        "ApplyEntraWrite: this job server does not create accounts yet. An administrator switches that on in Conduit, under Configuration, General.";
    public const string ResetCeilingReached =
        "ApplyEntraWrite: refused: this job server has reset as many passwords as it resets in an hour. Try again later, or reset it in Microsoft Entra.";
    public const string CreateCeilingReached =
        "ApplyEntraWrite: refused: this job server has created as many accounts as it creates in an hour. Try again later, or create it in Microsoft Entra.";
    public const string SignInNameTaken =
        "ApplyEntraWrite: refused: an account already signs in under that name.";

    /// <summary>
    /// The live account check before its password is reset. An administrator's password is a way into the tenant,
    /// and a synced account's password is kept by its directory. Null when the reset may proceed.
    /// </summary>
    public static string? CheckPasswordReset(EntraDirectoryWriter.AccountFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account was not found in Entra.";
        if (live.HoldsAdminRole)
            return "ApplyEntraWrite: refused: this account holds an admin role. Reset an administrator's password in Microsoft Entra.";
        if (live.InAdminRoleGroup)
            return "ApplyEntraWrite: refused: this account is in a group that can be given admin roles. Reset its password in Microsoft Entra.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this account is synced from on-premises Active Directory; reset its password there.";
        return null;
    }

    /// <summary>
    /// Security review 2026-12-24: the second live check before a password is reset. An account that can switch an
    /// admin role on for itself, or owns an app or a group, is a way to that power for whoever holds its password.
    /// </summary>
    public static string? CheckPasswordResetReach(EntraDirectoryWriter.RemovalFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the account's roles and what it owns could not be read.";
        if (live.EligibleForRole)
            return "ApplyEntraWrite: refused: this account can switch an admin role on for itself. Reset its password in Microsoft Entra.";
        if (live.OwnsSomething)
            return "ApplyEntraWrite: refused: this account owns an app or a group. Reset its password in Microsoft Entra.";
        return null;
    }

    /// <summary>What a new account may be given, by the directory names a write carries. Nothing else is accepted.</summary>
    public static readonly IReadOnlySet<string> NewAccountAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "displayName", "userPrincipalName", "mailNickname", "givenName", "sn", "department", "title", "usageLocation" };

    private static readonly System.Text.RegularExpressions.Regex SignInNamePattern =
        new(@"^[A-Za-z0-9](?:[A-Za-z0-9._'-]{0,62}[A-Za-z0-9])?@[A-Za-z0-9](?:[A-Za-z0-9.-]{1,188}[A-Za-z0-9])$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex AliasPattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads a new account from the payload's attributes, or says why it cannot be made: an attribute outside the
    /// list, a missing or malformed name, a value too long or holding a control character. The alias defaults to the
    /// sign-in name's own first part.
    /// </summary>
    public static (EntraDirectoryWriter.NewAccount? Account, string? Refusal) NewAccountFrom(Dictionary<string, string?>? attributes)
    {
        if (attributes is null || attributes.Count == 0) return (null, "ApplyEntraWrite: CreateUser names no attribute.");
        var given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in attributes)
        {
            if (!NewAccountAttributes.Contains(name))
                return (null, $"ApplyEntraWrite: '{name}' is not set on a new account from here.");
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            if (text.Length > 256 || text.Any(char.IsControl))
                return (null, $"ApplyEntraWrite: the value of '{name}' is too long or holds a character that cannot be stored.");
            if (!given.TryAdd(name, text))
                return (null, $"ApplyEntraWrite: '{name}' is named twice.");
        }
        if (!given.TryGetValue("displayName", out var displayName))
            return (null, "ApplyEntraWrite: a new account needs a display name.");
        if (!given.TryGetValue("userPrincipalName", out var upn) || upn.Length > 113 || upn.Contains("..", StringComparison.Ordinal) || !SignInNamePattern.IsMatch(upn))
            return (null, "ApplyEntraWrite: a new account needs a sign-in name shaped like name@domain.");
        var alias = given.TryGetValue("mailNickname", out var typedAlias) ? typedAlias
            : new string(upn[..upn.IndexOf('@')].Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
        if (!AliasPattern.IsMatch(alias))
            return (null, "ApplyEntraWrite: the mail alias may hold letters, digits, dots, hyphens and underscores only.");
        given.TryGetValue("usageLocation", out var usage);
        if (usage is not null && !IsUsageLocation(usage))
            return (null, UsageLocationMalformed);
        given.TryGetValue("givenName", out var first);
        given.TryGetValue("sn", out var last);
        given.TryGetValue("department", out var department);
        given.TryGetValue("title", out var title);
        if ((first?.Length ?? 0) > 64 || (last?.Length ?? 0) > 64 || (department?.Length ?? 0) > 64 || (title?.Length ?? 0) > 128)
            return (null, "ApplyEntraWrite: a name, department or job title is longer than Microsoft Entra stores.");
        return (new EntraDirectoryWriter.NewAccount(displayName, upn.ToLowerInvariant(), alias, first, last, department, title, usage?.ToUpperInvariant()), null);
    }

    /// <summary>A new account signs in under a domain the organisation has verified. Null when it does.</summary>
    public static string? CheckNewAccountDomain(string userPrincipalName, IReadOnlySet<string>? verifiedDomains)
    {
        if (verifiedDomains is null || verifiedDomains.Count == 0)
            return "ApplyEntraWrite: refused: the organisation's verified domains could not be read.";
        var domain = userPrincipalName[(userPrincipalName.LastIndexOf('@') + 1)..];
        return verifiedDomains.Contains(domain) ? null
            : $"ApplyEntraWrite: refused: '{domain}' is not a domain this organisation has verified.";
    }

    /// <summary>The result a new account returns: the sealed password as the reset returns it, with what was made beside it.</summary>
    public static string CreatedResult(string sealedJson, string newId, EntraDirectoryWriter.NewAccount account)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(sealedJson)!.AsObject();
        node["objectGuid"] = newId;
        node["userPrincipalName"] = account.UserPrincipalName;
        node["displayName"] = account.DisplayName;
        return node.ToJsonString();
    }

    /// <summary>
    /// True when the payload carries a public key that is a point on P-256. Asked before anything is changed: a key
    /// that only has the right length would let the password be set and then fail to seal, leaving a password nobody holds.
    /// </summary>
    public static bool HasRecipientKey(ApplyEntraWritePayload p)
    {
        if (p.RecipientPublicKeyJwk is not { } key || !AdAgentWriteExecutor.RecipientJwk.TryDecode(key, out var x, out var y)) return false;
        try
        {
            using var ec = System.Security.Cryptography.ECDiffieHellman.Create();
            ec.ImportParameters(new System.Security.Cryptography.ECParameters
            {
                Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint { X = x, Y = y }
            });
            return true;
        }
        catch (Exception) { return false; }   // whatever the platform throws for a point off the curve
    }

    public const string RecipientKeyMissing =
        "ApplyEntraWrite: a valid P-256 recipientPublicKeyJwk (x,y) is required, so the new password can be sealed to whoever asked.";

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

    public static bool IsGroupClass(string? objectClass) => string.Equals(objectClass?.Trim(), "group", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ENTRA-GROUP-OWNERS-01: the live group check before an owner is added or removed. An owner can change who is in
    /// the group, so the rule is the membership rule's, without its refusal of a group Entra fills by rule (such a
    /// group still has owners). Null when the change may proceed.
    /// </summary>
    public static string? CheckGroupOwnerChange(EntraDirectoryWriter.GroupFacts? live)
    {
        if (live is null) return "ApplyEntraWrite: refused: the group was not found in Entra.";
        if (live.IsAssignableToRole == true)
            return "ApplyEntraWrite: refused: this group can be given admin roles, so its owners are not changed from here.";
        if (live.SyncedFromOnPremises)
            return "ApplyEntraWrite: refused: this group is synced from on-premises Active Directory; it is owned there.";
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

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { OpEnable, OpDisable, OpAddMember, OpRemoveMember, OpSetAttributes, OpAddOwner, OpRemoveOwner, OpRemoveCredential, OpRevokeGrant, OpGrantScopes, OpSetManager, OpDeleteUser, OpResetPassword, OpCreateUser, OpDeleteGroup, OpDeleteDevice, OpAssignLicence, OpFirstPassword, OpRevokeSessions, OpRemoveLicences };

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
        if (op == OpCreateUser)
        {
            // A new account has no id yet: one in the payload is a mistake, never a hint.
            if (!string.Equals(cls, "user", StringComparison.OrdinalIgnoreCase))
                return (null, $"ApplyEntraWrite: {op} makes a user account, not '{p.ObjectClass}'.");
            if (!string.IsNullOrWhiteSpace(p.ObjectGuid))
                return (null, "ApplyEntraWrite: CreateUser names no existing object.");
            if (NewAccountFrom(p.Attributes).Refusal is { } newAccountRefusal) return (null, newAccountRefusal);
            if (!HasRecipientKey(p)) return (null, RecipientKeyMissing);
            p.ObjectGuid = string.Empty;
            return (p, null);
        }
        if (!EntraDirectoryWriter.IsValidId(p.ObjectGuid))
            return (null, "ApplyEntraWrite: objectGuid is not a valid id.");
        if (op == OpDeleteGroup)
            return IsGroupClass(cls) ? (p, null) : (null, $"ApplyEntraWrite: {op} applies to a group, not to '{p.ObjectClass}'.");
        if (op == OpDeleteDevice)
            return IsDeviceClass(cls) ? (p, null) : (null, $"ApplyEntraWrite: {op} applies to a device, not to '{p.ObjectClass}'.");
        if (op is OpAddOwner or OpRemoveOwner or OpRemoveCredential)
        {
            // ENTRA-GROUP-OWNERS-01: a group has owners too; it has no client secret.
            var ownedGroup = op != OpRemoveCredential && IsGroupClass(cls);
            if (!ownedGroup && !string.Equals(cls, "application", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cls, "serviceprincipal", StringComparison.OrdinalIgnoreCase))
                return (null, op == OpRemoveCredential
                    ? $"ApplyEntraWrite: {op} applies to an application or a service principal, not to '{p.ObjectClass}'."
                    : $"ApplyEntraWrite: {op} applies to an application, a service principal or a group, not to '{p.ObjectClass}'.");
            if (ownedGroup && string.Equals(p.OwnerObjectGuid, p.ObjectGuid, StringComparison.OrdinalIgnoreCase))
                return (null, "ApplyEntraWrite: a group cannot own itself.");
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
        else if (op is OpEnable or OpDisable && IsDeviceClass(cls))
        {
            // ENTRA-DEVICE-SWITCH-01: a device is switched on or off too; nothing else is done to one.
        }
        else if (!string.Equals(cls, "user", StringComparison.OrdinalIgnoreCase))
        {
            return (null, op is OpEnable or OpDisable
                ? $"ApplyEntraWrite: {op} applies to a user account or a device, not to '{p.ObjectClass}'."
                : $"ApplyEntraWrite: {op} applies to a user account, not to '{p.ObjectClass}'.");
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
        if (op is OpResetPassword or OpFirstPassword && !HasRecipientKey(p)) return (null, RecipientKeyMissing);
        if (op == OpRemoveLicences)
        {
            // ENTRA-POLICY-LICENCES-01: absent, empty and blank are one thing (every licence of its own); anything else is one product's id.
            var one = p.SkuId?.Trim();
            if (string.IsNullOrEmpty(one)) p.SkuId = null;
            else if (!EntraDirectoryWriter.IsValidId(one) || Guid.Parse(one) == Guid.Empty) return (null, "ApplyEntraWrite: skuId is not a valid id.");
            else p.SkuId = one.ToLowerInvariant();
        }
        if (op == OpAssignLicence)
        {
            // M365-LICENCE-IN-RUN-01: one product by its id, and at most a usage location. Nothing else is read.
            var sku = p.SkuId?.Trim();
            if (string.IsNullOrEmpty(sku)) return (null, "ApplyEntraWrite: AssignLicense names no product (skuId is missing).");
            if (!EntraDirectoryWriter.IsValidId(sku) || Guid.Parse(sku) == Guid.Empty)
                return (null, "ApplyEntraWrite: skuId is not a valid id.");
            p.SkuId = sku.ToLowerInvariant();
            var usage = p.UsageLocation?.Trim();
            if (string.IsNullOrEmpty(usage)) p.UsageLocation = null;   // absent, empty and blank are one thing: none given
            else if (!IsUsageLocation(usage)) return (null, UsageLocationMalformed);
            else p.UsageLocation = usage.ToUpperInvariant();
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
    /// <summary>ResetPassword, CreateUser: the public key of whoever asked; the new password is sealed to it and to nothing else.</summary>
    [JsonPropertyName("recipientPublicKeyJwk")] public AdAgentWriteExecutor.RecipientJwk? RecipientPublicKeyJwk { get; set; }
    [JsonPropertyName("recipientKeyFp")] public string? RecipientKeyFp { get; set; }
    /// <summary>AssignLicense: the product's id, as Microsoft Graph gives it for the organisation's products.</summary>
    [JsonPropertyName("skuId")] public string? SkuId { get; set; }
    /// <summary>AssignLicense: a two-letter country, set on the account only when it has no usage location.</summary>
    [JsonPropertyName("usageLocation")] public string? UsageLocation { get; set; }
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
