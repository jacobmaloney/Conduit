using Conduit.Readers.ActiveDirectory;
using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.ActiveDirectory;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Connectors;

namespace Conduit.Web.Services;

/// <summary>
/// Executes an IdentityCenter "ApplyObjectWrite" agent command: a single,
/// GUID-addressed Active Directory write routed through this Conduit job server
/// (which holds DC line-of-sight + bind creds). IC enqueues the command over its
/// agent-command HTTP API; the poller hands the raw PayloadJson here.
///
/// This class owns ALL trust-boundary enforcement. IC is a SEPARATE trust domain:
/// nothing in the payload is taken on faith — not the operation, not the attribute
/// names, not the object class, and above all NOT the dnHint. The write target is
/// always RE-RESOLVED by objectGUID on the live connection before any modify, and
/// the object's real AD class + identity are validated against that read.
///
/// Security constraints enforced here (numbers map to the task spec):
///   1  Strict typed parse; >64 KB or >reasonable element count → hard failure.
///   2  operation allow-list (closed set); anything else → fail, no LDAP call.
///   3  attribute-NAME allow-list (fixed AD writable set); reject outside it.
///   4  re-resolve target by objectGuid; never write to dnHint; no object → fail.
///   5  confirm re-resolved class matches the operation (AD-read class, not payload).
///   6  membership is DELTA add/remove (sink uses Add/Delete on 'member').
///   7  privileged-group guard (well-known names + RID suffixes 512/519/518/544/548).
///   8  filters/DNs built from objectGuid only, via the sink's Escape helpers.
///   9  Enable/Disable → SetUacFlag; SetManager/SetAttributes → Replace (null = clear).
///  10  clear, non-sensitive success/failure message returned to the caller.
/// </summary>
public sealed class AdAgentWriteExecutor
{
    /// <summary>Hard cap on the PayloadJson size we will even attempt to parse.</summary>
    private const int MaxPayloadBytes = 64 * 1024;

    /// <summary>Hard cap on the number of attribute entries in a SetAttributes payload.</summary>
    private const int MaxAttributeCount = 64;

    private const string OpSetAttributes = "SetAttributes";
    private const string OpEnable = "Enable";
    private const string OpDisable = "Disable";
    private const string OpSetManager = "SetManager";
    /// <summary>GROUP-OWNER-01: set or clear the owner (managedBy) of an existing group. Its own operation, like SetManager for a user.</summary>
    private const string OpSetGroupOwner = "SetGroupOwner";
    /// <summary>MANAGED-BY-01: set or clear who a group, an organizational unit or a computer is managed by (managedBy). SetGroupOwner under the same rules, for the three classes the directory's "Managed By" page serves.</summary>
    private const string OpSetManagedBy = "SetManagedBy";
    /// <summary>SPN-WRITE-01: add one service principal name to an account. Its own operation: the attribute is multi-valued, so it is never on the SetAttributes list (a replace would drop the other names).</summary>
    private const string OpAddServicePrincipalName = "AddServicePrincipalName";
    /// <summary>SPN-WRITE-01: remove one service principal name from an account.</summary>
    private const string OpRemoveServicePrincipalName = "RemoveServicePrincipalName";
    /// <summary>The longest service principal name taken.</summary>
    public const int MaxServicePrincipalNameLength = 256;
    private const string OpAddGroupMember = "AddGroupMember";
    private const string OpRemoveGroupMember = "RemoveGroupMember";
    private const string OpMoveObject = "MoveObject";
    private const string OpResetPasswordScramble = "ResetPasswordScramble";
    private const string OpResetPasswordSealed = "ResetPasswordSealed";
    private const string OpDeleteObject = "DeleteObject";
    /// <summary>PASSWORD-FLAG-01: clear DONT_EXPIRE_PASSWD on a user; a flag flip like Enable/Disable, never a raw userAccountControl write.</summary>
    private const string OpClearPasswordNeverExpires = "ClearPasswordNeverExpires";
    /// <summary>UNLOCK-01: clear a user account's lockout (lockoutTime = 0); the only value this operation writes.</summary>
    private const string OpUnlockAccount = "UnlockAccount";
    /// <summary>RENAME-01: a new name for a user, group or contact in the container it is already in.</summary>
    private const string OpRenameObject = "RenameObject";
    /// <summary>The directory's limit on a common name.</summary>
    public const int MaxObjectNameLength = 64;

    private static readonly HashSet<string> AllowedOperations = new(StringComparer.Ordinal)
    {
        OpSetAttributes, OpEnable, OpDisable, OpSetManager, OpSetGroupOwner, OpSetManagedBy, OpAddServicePrincipalName, OpRemoveServicePrincipalName,
        // ADDRESS-LIST-WRITE-01: one e-mail address of the address list; never on the SetAttributes list (a replace from a stale copy would drop addresses).
        AddressListChange.OpAdd, AddressListChange.OpRemove, AddressListChange.OpMakePrimary, OpAddGroupMember,
        // ATTRIBUTE-WRITE-ANY-01: one typed value of an attribute that is not on the blocked list, for an administrator.
        DirectoryAttributeWriteRule.Operation, DirectoryAttributeWriteRule.OperationAddValue, DirectoryAttributeWriteRule.OperationRemoveValue, OpRemoveGroupMember, OpMoveObject,
        OpResetPasswordScramble, OpResetPasswordSealed, OpDeleteObject, OpClearPasswordNeverExpires, OpUnlockAccount, OpRenameObject,
        // EXCHANGE-RECIPIENTS-01: Microsoft's recipient cmdlets, never hand-set msExch* values.
        ExchangeRecipientOperations.EnableRemoteMailbox, ExchangeRecipientOperations.ConvertRemoteMailboxToShared,
        ExchangeRecipientOperations.MailEnableGroup
    };

    /// <summary>
    /// Structured result of the LAST executed command in this (per-command-scope) executor
    /// instance: the sealed password reset (the ciphertext envelope), MoveObject (the new DN)
    /// and SetAttributes (the prior values). Read by the poller immediately after ExecuteAsync; never logged.
    /// </summary>
    public string? LastResultJson { get; private set; }

    /// <summary>
    /// The AD attribute allow-list of a console attribute write: the user attributes the connector writes
    /// (<see cref="AdUserAttributes.Writable"/>, CREATE-ATTRS-01: one list for the create, the update and this write),
    /// plus 'manager' (SetManager writes it as a DN) and 'userPrincipalName' (its own controlled field on a create, a
    /// plain attribute here). Case-insensitive match; the canonical-cased name from the list is what we send to AD.
    /// userAccountControl stays OUT: enable/disable are their own operations.
    /// </summary>
    private static readonly Dictionary<string, string> AllowedAttributes = BuildAllowedAttributes();

    private static Dictionary<string, string> BuildAllowedAttributes()
    {
        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in AdUserAttributes.Writable) allowed[name] = name;
        allowed["manager"] = "manager";
        allowed["userPrincipalName"] = "userPrincipalName";
        return allowed;
    }

    /// <summary>
    /// CLASS-ATTRIBUTE-WRITES-01 (UC040-F53): the plain-text attributes SetAttributes may write on an object that is
    /// not a user, per class. Deliberately short: what the directory's own dialog edits as text on that class and
    /// nothing that names, enables, delegates or routes (no sAMAccountName, no servicePrincipalName, no
    /// userAccountControl, no managedBy: those are their own operations or none; a group's mail belongs to the
    /// mail-enable operation and its privileged guard). A class not listed here is refused.
    /// ADDRESS-LIST-CLASSES-01 (found by reading, 2027-01-02): a group and a contact are mail recipients and the console
    /// offers "hide from address lists" for them as it does for a user, but their lists left the attribute out, so the
    /// command was refused for the two classes it was offered on. It is the same one Exchange attribute the user list has.
    /// </summary>
    private static readonly (string Class, string[] Attributes)[] ClassAttributes =
    {
        ("group", new[] { "description", "displayName", "info", "msExchHideFromAddressLists" }),
        ("contact", new[] { "description", "displayName", "givenName", "sn", "initials", "mail", "telephoneNumber", "mobile", "homePhone", "facsimileTelephoneNumber", "pager", "ipPhone",
                            "title", "department", "company", "physicalDeliveryOfficeName", "streetAddress", "postOfficeBox", "l", "st", "postalCode", "co", "wWWHomePage", "info", "msExchHideFromAddressLists" }),
        ("organizationalUnit", new[] { "description", "street", "l", "st", "postalCode", "co" }),
        ("container", new[] { "description" }),
    };
    private static readonly string[] ComputerAttributes = { "description", "displayName", "location" };

    /// <summary>
    /// The allow-list SetAttributes applies to a target, by the class the directory reports, or null with the refusal.
    /// A computer is a user by inheritance, so it is tested FIRST and gets its own short list, never the user's.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? WritableAttributesFor(Func<string, bool> isClass, out string refusal)
    {
        refusal = string.Empty;
        if (isClass("computer")) return ByName(ComputerAttributes);
        if (isClass("user")) return AllowedAttributes;
        foreach (var (name, attributes) in ClassAttributes)
            if (isClass(name)) return ByName(attributes);
        refusal = "ApplyObjectWrite: SetAttributes target is not a class whose attributes can be written (user, group, contact, computer, organizational unit, container).";
        return null;

        static Dictionary<string, string> ByName(string[] names) => names.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Well-known privileged-group RIDs (objectSid suffix).</summary>
    private static readonly HashSet<uint> PrivilegedRids = new() { 512, 519, 518, 544, 548 };

    /// <summary>Well-known privileged-group names (defense in depth alongside RIDs).</summary>
    private static readonly HashSet<string> PrivilegedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Domain Admins", "Enterprise Admins", "Schema Admins", "Administrators", "Account Operators"
    };

    private readonly IEnumerable<IConnectorAdapter> _adapters;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    // MoveObject destinations are contained by the SAME customer-owned base-DN allow-list creates use:
    // a move may only land INSIDE a permitted base DN (deny-all when the list is empty).
    private readonly ICreationBaseDnPolicy _baseDnPolicy;
    private readonly ILogger<AdAgentWriteExecutor> _logger;
    private readonly IExchangeRecipientRunner? _exchange;
    private readonly DirectoryExtensionAttributes? _extensionAttributes;

    public AdAgentWriteExecutor(
        IEnumerable<IConnectorAdapter> adapters,
        SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants,
        ICreationBaseDnPolicy baseDnPolicy,
        ILogger<AdAgentWriteExecutor> logger,
        IExchangeRecipientRunner? exchange = null,
        DirectoryExtensionAttributes? extensionAttributes = null)
    {
        _extensionAttributes = extensionAttributes;
        _exchange = exchange;
        _adapters = adapters;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _baseDnPolicy = baseDnPolicy;
        _logger = logger;
    }

    /// <summary>
    /// Validate + execute an ApplyObjectWrite payload. Returns (success, message)
    /// for the poller's complete callback. NEVER throws to the caller and NEVER
    /// logs the raw payload body — only command-shaped facts (operation + result).
    /// </summary>
    public async Task<(bool Success, string Message)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        // ── (1) Strict, size-bounded parse ───────────────────────────────────
        if (string.IsNullOrWhiteSpace(payloadJson))
            return (false, "ApplyObjectWrite: empty payload.");
        if (System.Text.Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
            return (false, $"ApplyObjectWrite: payload exceeds {MaxPayloadBytes / 1024} KB cap.");

        ApplyObjectWritePayload? p;
        try
        {
            p = JsonSerializer.Deserialize<ApplyObjectWritePayload>(payloadJson, StrictJson);
        }
        catch (JsonException)
        {
            // Do not echo the body — malformed JSON is a HARD failure, not a fall-through.
            return (false, "ApplyObjectWrite: malformed payload JSON.");
        }
        if (p is null)
            return (false, "ApplyObjectWrite: payload deserialized to null.");

        // DELETE-WHILE-OFF-01: a delete that must find the account disabled is version 2, so a job server that does not
        // know the condition refuses the command instead of deleting without looking. Version 2 is that and nothing else.
        // FIRST-SIGN-IN-01: version 3 is the same for a password that may only be set on an account nobody has used yet.
        if (p.SchemaVersion != 1
            && !(p.SchemaVersion == 2 && p.RequireDisabled == true && string.Equals(p.Operation?.Trim(), OpDeleteObject, StringComparison.Ordinal))
            && !(p.SchemaVersion == 3 && p.FirstUseOnly == true && string.Equals(p.Operation?.Trim(), OpResetPasswordSealed, StringComparison.Ordinal)))
            return (false, $"ApplyObjectWrite: unsupported schemaVersion {p.SchemaVersion}.");
        if (p.SchemaVersion == 1 && p.RequireDisabled == true)
            return (false, "ApplyObjectWrite: requireDisabled is only taken in a delete of schemaVersion 2.");
        if (p.SchemaVersion != 3 && p.FirstUseOnly is not null)
            return (false, "ApplyObjectWrite: firstUseOnly is only taken in a sealed password reset of schemaVersion 3.");

        // ── (2) operation allow-list (closed set) — before any LDAP call ─────
        var operation = p.Operation?.Trim();
        if (string.IsNullOrEmpty(operation) || !AllowedOperations.Contains(operation))
            return (false, $"ApplyObjectWrite: operation '{p.Operation}' is not allowed.");

        if (!Guid.TryParse(p.ObjectGuid, out var objGuid) || objGuid == Guid.Empty)
            return (false, "ApplyObjectWrite: objectGuid is missing or not a GUID.");

        // ── Credential resolution (Conduit owns it) ─────────────────────────────
        // The caller-supplied connectionId is IGNORED for credential selection.
        // We resolve the Conduit tenant whose 'ldap' credential backs this write
        // from the server-trusted sourceConnectionName via the orchestrator-owned
        // mapping. No mapping / disabled tenant / missing credential → fail closed;
        // never fall back to connectionId or a default tenant.
        var sourceConnectionName = p.SourceConnectionName?.Trim();
        if (string.IsNullOrEmpty(sourceConnectionName))
            return (false, "ApplyObjectWrite: sourceConnectionName is missing.");

        var resolvedTenantId = await _credentialMap.GetTenantIdByNameAsync(sourceConnectionName);
        if (resolvedTenantId is null || resolvedTenantId.Value == Guid.Empty)
            return (false, $"ApplyObjectWrite: No Conduit credential mapping for source connection '{sourceConnectionName}'. Run a sync from this connection to register it.");

        var tenant = await _tenants.GetByIdAsync(resolvedTenantId.Value);
        if (tenant is null || !tenant.IsActive)
            return (false, $"ApplyObjectWrite: No Conduit credential mapping for source connection '{sourceConnectionName}'. Run a sync from this connection to register it.");

        // Bounded element count for SetAttributes — refuse pathological payloads.
        if (string.Equals(operation, OpSetAttributes, StringComparison.Ordinal)
            && p.Attributes is { Count: > MaxAttributeCount })
            return (false, $"ApplyObjectWrite: too many attributes (>{MaxAttributeCount}).");

        // ── Resolve the AD connector + a sink bound to the resolved tenant ──────
        var adapter = _adapters.FirstOrDefault(a =>
            string.Equals(a.SystemType, "ActiveDirectory", StringComparison.OrdinalIgnoreCase));
        if (adapter is null)
            return (false, "ApplyObjectWrite: Active Directory connector is not available on this agent.");
        if (adapter.CreateSink(resolvedTenantId.Value) is not ActiveDirectorySink sink)
            return (false, "ApplyObjectWrite: could not create an AD sink for the requested connection.");

        try
        {
            // ── (4) Re-resolve the write target by objectGuid. The dnHint is
            //        advisory ONLY and is never used as a write target. ────────
            var target = await sink.ResolveByGuidAsync(p.ObjectGuid!, ct);
            if (target is null)
                return (false, AdObjectDeletion.NotFound("ApplyObjectWrite", p.ObjectGuid,
                    operation == OpDeleteObject && await IsListedAsDeletedAsync(sink, objGuid, ct)));

            return operation switch
            {
                OpSetAttributes => await DoSetAttributesAsync(sink, target, p, sourceConnectionName, ct),
                OpSetManager => await DoSetManagerAsync(sink, target, p, sourceConnectionName, ct),
                OpSetGroupOwner => await DoSetGroupOwnerAsync(sink, target, p, OpSetGroupOwner, sourceConnectionName, ct),
                OpSetManagedBy => await DoSetGroupOwnerAsync(sink, target, p, OpSetManagedBy, sourceConnectionName, ct),
                OpEnable => await DoEnableAsync(sink, target, p.ObjectGuid!, enabled: true, sourceConnectionName, ct),
                OpDisable => await DoEnableAsync(sink, target, p.ObjectGuid!, enabled: false, sourceConnectionName, ct),
                OpAddGroupMember => await DoMembershipAsync(sink, target, p, add: true, ct),
                OpRemoveGroupMember => await DoMembershipAsync(sink, target, p, add: false, ct),
                OpMoveObject => await DoMoveObjectAsync(sink, target, p, sourceConnectionName, ct),
                OpResetPasswordScramble => await DoResetPasswordAsync(sink, target, p, sourceConnectionName, sealedMode: false, ct),
                OpResetPasswordSealed => await DoResetPasswordAsync(sink, target, p, sourceConnectionName, sealedMode: true, ct),
                OpDeleteObject => await DoDeleteObjectAsync(sink, target, p, sourceConnectionName, ct),
                OpClearPasswordNeverExpires => await DoClearPasswordNeverExpiresAsync(sink, target, p.ObjectGuid!, ct),
                OpUnlockAccount => await DoUnlockAccountAsync(sink, target, p.ObjectGuid!, sourceConnectionName, ct),
                OpRenameObject => await DoRenameObjectAsync(sink, target, p, sourceConnectionName, ct),
                OpAddServicePrincipalName => await DoServicePrincipalNameAsync(sink, target, p, add: true, sourceConnectionName, ct),
                OpRemoveServicePrincipalName => await DoServicePrincipalNameAsync(sink, target, p, add: false, sourceConnectionName, ct),
                DirectoryAttributeWriteRule.Operation => await DoSetDirectoryAttributeAsync(sink, target, p, resolvedTenantId.Value, sourceConnectionName, ct),
                DirectoryAttributeWriteRule.OperationAddValue => await DoDirectoryAttributeValueAsync(sink, target, p, add: true, resolvedTenantId.Value, sourceConnectionName, ct),
                DirectoryAttributeWriteRule.OperationRemoveValue => await DoDirectoryAttributeValueAsync(sink, target, p, add: false, resolvedTenantId.Value, sourceConnectionName, ct),
                _ when AddressListChange.TryReadKind(operation, out var addressChange) => await DoAddressListAsync(sink, target, p, operation, addressChange, sourceConnectionName, ct),
                _ when ExchangeRecipientOperations.All.Contains(operation) => await DoExchangeRecipientAsync(operation, target, p, ct),
                _ => (false, $"ApplyObjectWrite: operation '{operation}' is not allowed.")
            };
        }
        catch (Exception ex)
        {
            // Never leak payload content; log command-shaped facts only.
            _logger.LogError(ex, "ApplyObjectWrite {CommandId} ({Operation}) threw.", commandId, operation);
            return (false, $"ApplyObjectWrite: {operation} failed: {ex.Message}");
        }
    }

    private static async Task<bool> IsListedAsDeletedAsync(ActiveDirectorySink sink, Guid objectGuid, CancellationToken ct)
    {
        using var conn = await sink.OpenConnectionAsync();
        return await Task.Run(() => AdObjectDeletion.IsListedAsDeleted(conn.SendRequest, objectGuid), ct);
    }

    // ── DeleteObject ─────────────────────────────────────────────────────────
    /// <summary>
    /// Permanently delete a directory object. Every delete: the target's CURRENT DN strictly BELOW a permitted base DN
    /// (a permitted base itself is never deleted; deny-all containment), and the well-known built-in principals refused.
    /// A system delete (a workflow step, the deferred account deletion) keeps its original rule: user, group, computer
    /// or contact only, one object, never a subtree. OBJECT-DELETE-01 (Jacob 2026-11-15, "Yes, any object"): a delete
    /// a person confirmed (<c>interactive</c>, set only by IdentityCenter's DeleteObjectViaAgentAsync) takes any class,
    /// and with <c>includeSubtree</c> everything under it, through <see cref="AdObjectDeletePlan.Decide"/> (naming
    /// contexts, partitions, critical system objects, AdminSDHolder, domain controllers; the whole subtree listed once
    /// and judged, no larger than the count the person confirmed) and <see cref="AdObjectDeletePlan.Run"/> (deepest
    /// first, one object per DeleteRequest by GUID, each re-read and re-judged first; never the Tree Delete control).
    /// </summary>
    private async Task<(bool, string)> DoDeleteObjectAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p,
        string sourceConnectionName, CancellationToken ct)
    {
        var interactive = p.Interactive == true;
        var includeSubtree = p.IncludeSubtree == true;
        if (includeSubtree && !interactive)
            return (false, "DeleteObject refused: deleting an object with everything under it is only taken from a person's confirm.");
        if (!interactive && !(target.IsClass("user") || target.IsClass("group") ||
              target.IsClass("computer") || target.IsClass("contact")))
            return (false, "DeleteObject: only user, group, computer, or contact objects may be deleted through this channel.");

        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        bool IsPermitted(string dn) => BaseDnContainment.IsStrictlyBelow(dn, permitted);
        if (!IsPermitted(target.DistinguishedName))
            return (false,
                $"DeleteObject: the target is not below any permitted base DN for connection '{sourceConnectionName}' — refusing (deny-all containment; a permitted base itself is never deleted).");

        var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return (false, $"DeleteObject refused: {reason}");

        var mustBeDisabled = p.RequireDisabled == true;
        if (mustBeDisabled && includeSubtree)
            return (false, "DeleteObject refused: only a delete of one account can require it to be disabled.");

        if (DeletesWithoutReadingAgain(interactive, mustBeDisabled))
        {
            // The original system delete, unchanged; the result names the object so IdentityCenter settles its row.
            var r = await sink.DeleteAsync(target.DistinguishedName, ct);
            if (r.Outcome == SinkWriteOutcome.Failed)
                return (false, $"DeleteObject failed: {r.ErrorMessage}");
            var node = new AdDeleteNode(Guid.Parse(p.ObjectGuid!), target.DistinguishedName, target.ObjectClasses, false, false, 0);
            LastResultJson = AdObjectDeletePlan.ResultJson(node, new AdDeleteRun(new[] { node }, null));
            return (true, $"Deleted {target.DistinguishedName}.");
        }

        using var conn = await sink.OpenConnectionAsync();
        var facts = await Task.Run(() => AdObjectDeletion.ReadFacts(conn, Guid.Parse(p.ObjectGuid!), includeSubtree, ct), ct);
        if (facts is null)
            return (false, AdObjectDeletion.NotFound("DeleteObject", p.ObjectGuid, await IsListedAsDeletedAsync(sink, Guid.Parse(p.ObjectGuid!), ct)));

        var (plan, refusal) = AdObjectDeletePlan.Decide(facts, includeSubtree, p.ConfirmedCount, IsPermitted);
        if (plan is null)
            return (false, $"DeleteObject refused: {facts.Target.DistinguishedName} was not deleted because {refusal}");

        var run = await Task.Run(() => AdObjectDeletePlan.Run(new LdapDeleteDirectory(conn), plan, facts.NamingContexts, IsPermitted, ct, mustBeDisabled), ct);
        LastResultJson = AdObjectDeletePlan.ResultJson(plan.Target, run);
        if (!run.Complete)
            return (false, $"DeleteObject stopped after deleting {run.Deleted.Count} of {plan.Order.Count} object(s): {run.StoppedReason}");
        return (true, plan.Subtree
            ? $"Deleted {plan.Target.DistinguishedName} ({plan.Target.PrimaryClass}) and the {plan.DescendantCount} object(s) under it."
            : $"Deleted {plan.Target.DistinguishedName} ({plan.Target.PrimaryClass}).");
    }

    /// <summary>
    /// The original system delete goes by the DN that was just resolved. One that must find the account disabled (a planned
    /// deletion of an account its plan had disabled) takes the way of a person's delete, which reads the object again right
    /// before it is deleted and judges it by the same protections.
    /// </summary>
    public static bool DeletesWithoutReadingAgain(bool interactive, bool mustBeDisabled) => !interactive && !mustBeDisabled;

    /// <summary>OBJECT-DELETE-01: the delete inputs read from an IdentityCenter payload by the same strict parse the executor uses; null when it is not a well-formed DeleteObject.</summary>
    public static (Guid ObjectGuid, bool IncludeSubtree, bool Interactive, int? ConfirmedCount)? ReadDeleteRequest(string payloadJson)
    {
        try
        {
            var p = JsonSerializer.Deserialize<ApplyObjectWritePayload>(payloadJson, StrictJson);
            if (p is null || p.SchemaVersion is not (1 or 2) || !string.Equals(p.Operation?.Trim(), OpDeleteObject, StringComparison.Ordinal)
                || !Guid.TryParse(p.ObjectGuid, out var guid) || guid == Guid.Empty)
                return null;
            return (guid, p.IncludeSubtree == true, p.Interactive == true, p.ConfirmedCount);
        }
        catch (JsonException) { return null; }
    }

    // ── SetAttributes ────────────────────────────────────────────────────────
    /// <summary>
    /// Password reset (design: docs/architecture/password-reset-via-conduit-agent.md).
    /// The AGENT generates the password — intent travels, material never does. Guards, in
    /// order and all before any write: user-class only; target CURRENT DN inside a
    /// permitted base DN (deny-all containment); AdminSDHolder/built-in principals refused
    /// outright. Scramble discards the generated value; Sealed encrypts it to the
    /// requester ephemeral P-256 public key (ECDH-ES + HKDF-SHA256 + AES-256-GCM) and
    /// returns only ciphertext. The plaintext is cleared and never logged either way.
    /// </summary>
    private async Task<(bool, string)> DoResetPasswordAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p,
        string sourceConnectionName, bool sealedMode, CancellationToken ct)
    {
        // A computer is a user in the directory's class chain (security review 2026-12-09): a machine account's
        // password is not reset here, as it is not unlocked here.
        if (!target.IsClass("user") || target.IsClass("computer"))
            return (false, "ResetPassword: only user objects are resettable through this channel.");

        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false,
                string.Concat("ResetPassword refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));

        var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return (false, $"ResetPassword REFUSED: {reason}");

        // FIRST-SIGN-IN-01: read from the directory just before the write; the catalog's copy can be hours old.
        if (p.FirstUseOnly == true && await sink.WhyNotFirstUseAsync(p.ObjectGuid!, ct) is { } used)
            return (false, string.Concat("ResetPassword REFUSED: ", used, " Nothing was changed."));

        RecipientJwk? jwk = null;
        if (sealedMode)
        {
            jwk = p.RecipientPublicKeyJwk;
            if (jwk is null || !RecipientJwk.TryDecode(jwk, out _, out _))
                return (false, "ResetPasswordSealed: a valid P-256 recipientPublicKeyJwk (x,y) is required.");
        }

        var requireChange = p.FirstUseOnly == true || (p.RequireChangeAtLogon ?? sealedMode); // sealed (a human receives it) defaults true
        var password = AgentPasswordGenerator.Generate(AgentPasswordGenerator.DefaultLength);
        try
        {
            var applied = await sink.ResetPasswordAsync(p.ObjectGuid!, password, requireChange, ct);
            if (applied.Outcome != ProvisionOutcome.Success)
            {
                // One retry at 32 chars for fine-grained policies demanding more.
                password = AgentPasswordGenerator.Generate(AgentPasswordGenerator.RetryLength);
                applied = await sink.ResetPasswordAsync(p.ObjectGuid!, password, requireChange, ct);
                if (applied.Outcome != ProvisionOutcome.Success)
                    return (false, $"ResetPassword failed: {applied.ErrorMessage}");
            }

            if (!sealedMode)
                return (true, $"Password scrambled for {target.DistinguishedName} (requireChangeAtLogon={requireChange}{(applied.Warning is null ? "" : "; " + applied.Warning)}).");

            LastResultJson = WithMustChange(SealToRecipient(password, jwk!, p.RecipientKeyFp), failed: applied.Warning is not null);
            return (true, $"Password reset for {target.DistinguishedName}; sealed to recipient key {p.RecipientKeyFp}{(applied.Warning is null ? "" : "; " + applied.Warning)}.");
        }
        finally
        {
            password = null!; // drop the only reference; never logged, never in messages
        }
    }

    /// <summary>
    /// The sealed result, saying so when the directory did not take "must change the password at the next sign-in", so the
    /// person who opens it is told. Nothing is added when it did.
    /// </summary>
    public static string WithMustChange(string sealedJson, bool failed)
    {
        if (!failed) return sealedJson;
        var box = System.Text.Json.Nodes.JsonNode.Parse(sealedJson)!.AsObject();
        box["mustChangeFailed"] = true;
        return box.ToJsonString();
    }

    /// <summary>The HKDF info string of the sealed password reset; a value sealed for it opens as nothing else.</summary>
    private const string SealedPasswordInfo = "IC-sealed-password-v1";

    /// <summary>
    /// ECDH-ES(P-256) → HKDF-SHA256(info="IC-sealed-password-v1", empty salt) → AES-256-GCM, through the one shared
    /// sealing (<see cref="EcdhSealing"/>). Interops with WebCrypto on the IdentityCenter side (deriveBits + HKDF +
    /// AES-GCM, tag appended to ciphertext). Output carries the agent EPHEMERAL public key only.
    /// </summary>
    public static string SealToRecipient(string password, RecipientJwk jwk, string? recipientKeyFp)
    {
        RecipientJwk.TryDecode(jwk, out var xBytes, out var yBytes);
        using var recipient = System.Security.Cryptography.ECDiffieHellman.Create();
        recipient.ImportParameters(new System.Security.Cryptography.ECParameters
        {
            Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
            Q = new System.Security.Cryptography.ECPoint { X = xBytes, Y = yBytes }
        });

        var plaintext = System.Text.Encoding.UTF8.GetBytes(password);
        EcdhSealing.SealedValue box;
        try
        {
            box = EcdhSealing.Seal(recipient.PublicKey, plaintext, System.Text.Encoding.UTF8.GetBytes(SealedPasswordInfo));
        }
        finally
        {
            Array.Clear(plaintext);
        }

        var ctAndTag = new byte[box.Ciphertext.Length + box.Tag.Length];
        box.Ciphertext.CopyTo(ctAndTag, 0);
        box.Tag.CopyTo(ctAndTag, box.Ciphertext.Length);

        static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return JsonSerializer.Serialize(new
        {
            alg = "ECDH-ES+HKDF-SHA256+A256GCM",
            epk = new { x = B64Url(box.EphemeralPublicKey.Q.X!), y = B64Url(box.EphemeralPublicKey.Q.Y!) },
            iv = B64Url(box.Nonce),
            sealedPassword = B64Url(ctAndTag),
            recipientKeyFp
        });
    }

    /// <summary>Recipient public key as a minimal P-256 JWK (x,y base64url, 32 bytes each).</summary>
    public sealed class RecipientJwk
    {
        [JsonPropertyName("x")] public string? X { get; set; }
        [JsonPropertyName("y")] public string? Y { get; set; }

        public static bool TryDecode(RecipientJwk jwk, out byte[] x, out byte[] y)
        {
            x = Array.Empty<byte>(); y = Array.Empty<byte>();
            try
            {
                static byte[] FromB64Url(string s)
                {
                    var t = s.Replace('-', '+').Replace('_', '/');
                    return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
                }
                if (string.IsNullOrWhiteSpace(jwk.X) || string.IsNullOrWhiteSpace(jwk.Y)) return false;
                x = FromB64Url(jwk.X);
                y = FromB64Url(jwk.Y);
                return x.Length == 32 && y.Length == 32;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// MoveObject: relocate the object to a new parent container. The DESTINATION must be inside a
    /// permitted creation base DN (the same deny-all allow-list that contains creates) — an agent
    /// must never be steerable to arbitrary parts of the directory. The RDN is preserved by the sink.
    /// </summary>
    private async Task<(bool, string)> DoMoveObjectAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, string sourceConnectionName, CancellationToken ct)
    {
        var targetOu = p.TargetOu?.Trim();
        if (string.IsNullOrEmpty(targetOu))
            return (false, "MoveObject: targetOu is required.");
        if (!BaseDnContainment.IsWellFormedDn(targetOu))
            return (false, $"MoveObject: targetOu '{targetOu}' is not a well-formed DN.");

        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(targetOu, permitted))
            return (false,
                $"MoveObject: targetOu is not within any permitted creation base DN for connection '{sourceConnectionName}' — refusing the move (deny-all containment).");

        // MOVE-SOURCE-BOUNDS-01 (security review 2026-12-10): only the destination was checked, so an object could be
        // taken from anywhere the bind account reaches (a domain controller out of its container, a protected
        // account, a tree from a blocked container) into a permitted one, changing which policies and delegations
        // apply to it. The object moved now keeps the refusals a rename keeps: it lies strictly below a permitted
        // base and outside every blocked container, it is not a privileged group, a protected or built-in account
        // or a domain controller, and it does not hold a blocked container.
        if (!BaseDnContainment.IsStrictlyBelow(target.DistinguishedName, permitted))
            return (false, BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName) is string whySource
                ? string.Concat("MoveObject refused: ", whySource)
                : "MoveObject refused: a permitted container itself is not moved.");
        if (HoldsBlockedContainer(target.DistinguishedName, permitted))
            return (false, "MoveObject refused: the object holds a container where changes are blocked.");
        if (target.IsClass("group") && IsPrivilegedGroup(target, out var whyGroup))
            return (false, $"MoveObject refused: privileged group ({whyGroup}).");
        // Second review 2026-12-10: the protection check is for every class (a group nested in a privileged one
        // carries adminCount too), a built-in account is known by its RID as well as its name (a renamed Guest),
        // and a container is looked through, because one move carries everything under it.
        if (target.Rid is 500 or 501 or 502)
            return (false, "MoveObject refused: the account is one of the directory's built-in accounts (Administrator, Guest, krbtgt).");
        var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return (false, $"MoveObject refused: {reason}");
        var (holdsProtected, whyHeld) = await sink.SubtreeHoldsProtectedObjectAsync(p.ObjectGuid!, ct);
        if (holdsProtected)
            return (false, $"MoveObject refused: {whyHeld}");
        if (target.IsClass("computer"))
        {
            var flags = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, new[] { "userAccountControl", "primaryGroupID" }, ct);
            if (flags is null || !flags.TryGetValue("userAccountControl", out var uac) || !flags.TryGetValue("primaryGroupID", out var primaryGroup)
                || !IsMemberComputerAccount(uac, primaryGroup))
                return (false, "MoveObject refused: the computer is a domain controller, or its account flags could not be read.");
        }

        var result = await sink.MoveAsync(p.ObjectGuid!, targetOu, ct);
        if (result.Outcome != ProvisionOutcome.Success)
            return (false, $"MoveObject failed: {result.ErrorMessage}");

        // The DN AD now holds rides back as structured data, so IdentityCenter can settle the
        // catalog row's DN on confirmation instead of waiting for the next sync (MOVE-SETTLE-01).
        LastResultJson = JsonSerializer.Serialize(new { distinguishedName = result.ExternalId });
        return (true, $"Moved object to {result.ExternalId}.");
    }

    private async Task<(bool, string)> DoSetAttributesAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, string sourceConnectionName, CancellationToken ct)
    {
        // (5) class check against the AD-read class: each class has its own allow-list (CLASS-ATTRIBUTE-WRITES-01).
        var allowedForClass = WritableAttributesFor(target.IsClass, out var classRefusal);
        if (allowedForClass is null)
            return (false, classRefusal);
        // (7) a privileged group's attributes are not edited from a console, as its members are not.
        if (target.IsClass("group") && IsPrivilegedGroup(target, out var whyGroup))
            return (false, $"ApplyObjectWrite: SetAttributes refused: {SafeDn(target)} is a privileged group ({whyGroup}).");
        // Security review 2026-12-08: the user-only check used to keep this operation away from every other object in
        // the directory. An object that is not a plain user is written only inside the permitted base DNs (the
        // domain controllers' container, the system containers and group policy objects lie outside them) and never
        // when the directory protects it (adminCount=1), the rule rename already keeps.
        var plainUser = target.IsClass("user") && !target.IsClass("computer");
        if (!plainUser)
        {
            var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
            if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
                return (false,
                    string.Concat("ApplyObjectWrite: SetAttributes refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
            var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
            if (guarded)
                return (false, $"ApplyObjectWrite: SetAttributes refused: {reason}");
        }

        if (p.Attributes is null || p.Attributes.Count == 0)
            return (false, "ApplyObjectWrite: SetAttributes has no attributes.");

        // (3) attribute-NAME allow-list — validate the WHOLE set first; reject the
        // entire command if any name is outside the list (no partial application).
        var resolved = new List<(string Name, string? Value)>(p.Attributes.Count);
        foreach (var kvp in p.Attributes)
        {
            if (!allowedForClass.TryGetValue(kvp.Key, out var canonical))
                return (false, $"ApplyObjectWrite: attribute '{kvp.Key}' is not in the writable allow-list.");
            // ALLOW-LIST-02: the value takes the shape AD stores (accountExpires -> FILETIME); a value that
            // cannot be shaped refuses the WHOLE command before any write, like an unlisted name.
            if (!AdAttributeValueShaper.TryShape(canonical, JsonValueToString(kvp.Value), out var shaped, out var shapeError))
                return (false, $"ApplyObjectWrite: attribute '{canonical}': {shapeError}");
            // A display name that reads as another one deceives like a rename does: the same character rule.
            if (!plainUser && canonical == "displayName" && !string.IsNullOrEmpty(shaped) && DisplayNameRefusal(shaped) is string nameRefusal)
                return (false, $"ApplyObjectWrite: attribute 'displayName': {nameRefusal}");
            // MANAGER-RESOLVED-01: a manager sent among the attributes is held to the rule SetManager keeps.
            if (canonical == "manager" && !string.IsNullOrEmpty(shaped))
            {
                var (managerDn, managerRefusal) = await ResolveManagerAsync(sink, shaped, ct);
                if (managerRefusal is not null)
                    return (false, $"ApplyObjectWrite: attribute 'manager': {managerRefusal}");
                shaped = managerDn;
            }
            resolved.Add((canonical, shaped));
        }

        // UC014-D08: what each attribute held before this write, so IdentityCenter can record it and Undo can
        // put it back (a deprovisioning that clears a phone number must know the number). Null when the read
        // failed: the write still happens, the prior values are just not reported.
        var prior = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, resolved.Select(r => r.Name).ToList(), ct);

        int applied = 0;
        foreach (var (name, value) in resolved)
        {
            // (9) Replace; null/empty value = clear. (8) target is the GUID-resolved
            // DN inside the sink; we never pass dnHint.
            var r = await sink.SetAttributeByGuidAsync(p.ObjectGuid!, name, value, ct);
            if (r.Outcome == SinkWriteOutcome.Failed)
                return (false, $"ApplyObjectWrite: SetAttributes('{name}') failed: {r.ErrorMessage}");
            applied++;
        }
        if (prior is not null) LastResultJson = JsonSerializer.Serialize(new { priorValues = prior });
        return (true, $"SetAttributes applied {applied} attribute(s) to {SafeDn(target)}.");
    }

    // ── Exchange recipients (EXCHANGE-RECIPIENTS-01) ───────────────────────
    private async Task<(bool, string)> DoExchangeRecipientAsync(
        string operation, AdResolvedObject target, ApplyObjectWritePayload p, CancellationToken ct)
    {
        if (_exchange is null)
            return (false, $"ApplyObjectWrite: {operation}: the Exchange recipient tools are not available on this agent.");
        // A privileged group is never mail-enabled from a console (the same guard membership changes keep).
        if (operation == ExchangeRecipientOperations.MailEnableGroup
            && ((target.Rid is { } rid && PrivilegedRids.Contains(rid)) || (target.SamAccountName is { } sam && PrivilegedNames.Contains(sam))))
            return (false, $"ApplyObjectWrite: {operation} refused: {SafeDn(target)} is a privileged group.");

        var (request, refusal) = ExchangeRecipientPlan.Build(operation, target, p.ObjectGuid!, p.Alias, p.PrimarySmtpAddress, p.RemoteRoutingAddress);
        if (request is null)
            return (false, $"ApplyObjectWrite: {operation} refused: {refusal}");

        var result = await _exchange.RunAsync(request, ct);
        if (!result.Ok)
            return (false, $"ApplyObjectWrite: {operation} failed: {result.Error}");
        LastResultJson = JsonSerializer.Serialize(new { recipientTypeDetails = result.RecipientTypeDetails, primarySmtpAddress = result.PrimarySmtpAddress });
        return (true, $"{operation}: {SafeDn(target)} is now {result.RecipientTypeDetails}"
                      + (string.IsNullOrEmpty(result.PrimarySmtpAddress) ? "." : $" ({result.PrimarySmtpAddress})."));
    }

    // ── SetManager ─────────────────────────────────────────────────────────
    private async Task<(bool, string)> DoSetManagerAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, string sourceConnectionName, CancellationToken ct)
    {
        // (5) manager is an attribute of a user and of a contact; no other class takes it here.
        if (!CanHaveManager(target.IsClass))
            return (false, "ApplyObjectWrite: SetManager target is not a user or a contact.");
        // CONTACT-MANAGER-01 (UC040-F63): a contact, and a computer (security review 2026-12-09: it had no guard here
        // while its attributes did), is written under the rule every class but a plain user is written under
        // (CLASS-ATTRIBUTE-WRITES-01): inside the permitted base DNs and outside the blocked containers, and never
        // when the directory protects the object.
        var plainUser = target.IsClass("user") && !target.IsClass("computer");
        if (!plainUser)
        {
            var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
            if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
                return (false, string.Concat("ApplyObjectWrite: SetManager refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
            var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
            if (guarded)
                return (false, $"ApplyObjectWrite: SetManager refused: {reason}");
        }

        // The manager DN arrives under attributes["manager"]; null clears it.
        // Read by the same case-insensitive name the key check below accepts (security review 2026-12-09): a key
        // spelled "Manager" passed that check and was then not found here, which cleared the manager.
        string? managerDn = null;
        if (p.Attributes is not null)
            foreach (var entry in p.Attributes)
                if (string.Equals(entry.Key, "manager", StringComparison.OrdinalIgnoreCase))
                    managerDn = JsonValueToString(entry.Value);
        // Two keys that differ only in case (security review 2026-12-09) would let one name a manager and the other clear it.
        if (p.Attributes is not null && p.Attributes.Keys.Count(k => string.Equals(k, "manager", StringComparison.OrdinalIgnoreCase)) > 1)
            return (false, "ApplyObjectWrite: SetManager names the manager more than once.");

        // (3) only 'manager' is permitted for this operation.
        if (p.Attributes is not null)
            foreach (var k in p.Attributes.Keys)
                if (!string.Equals(k, "manager", StringComparison.OrdinalIgnoreCase))
                    return (false, $"ApplyObjectWrite: SetManager only writes 'manager', not '{k}'.");

        // MANAGER-RESOLVED-01 (UC040-F76): the manager named is looked up in the directory before it is written, the
        // way a group's owner is. The value was written as it arrived: a name that no longer exists failed with the
        // directory's own error, and a group or a computer could be named. What is written is the distinguished name
        // the directory returned for it. Null or empty clears.
        if (string.IsNullOrEmpty(managerDn))
        {
            managerDn = null;
        }
        else
        {
            var (resolvedDn, managerRefusal) = await ResolveManagerAsync(sink, managerDn, ct);
            if (managerRefusal is not null)
                return (false, $"ApplyObjectWrite: SetManager refused: {managerRefusal}");
            managerDn = resolvedDn;
        }

        var r = await sink.SetAttributeByGuidAsync(p.ObjectGuid!, "manager", managerDn, ct);
        if (r.Outcome == SinkWriteOutcome.Failed)
            return (false, $"ApplyObjectWrite: SetManager failed: {r.ErrorMessage}");
        return (true, managerDn is null
            ? $"SetManager cleared manager on {SafeDn(target)}."
            : $"SetManager updated manager on {SafeDn(target)}.");
    }

    /// <summary>Who may own a group: a user account. Not a group, and not a computer (whose class chain also carries "user").</summary>
    public static bool CanOwnGroup(Func<string, bool> isClass) => isClass("user") && !isClass("computer");

    /// <summary>
    /// CREATE-OWNER-CHECK-01: the directory's own distinguished name for the owner a group create names, or why it is
    /// refused. The same class rule as SetGroupOwner; a value the directory cannot find, or a read that fails, refuses.
    /// </summary>
    internal static async Task<(string? Dn, string? Refusal)> ResolveOwnerByNameAsync(ActiveDirectorySink sink, string ownerDn, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ownerDn))
            return (null, "the owner named is blank.");
        var ownerGuid = await sink.ReadObjectGuidByDnAsync(ownerDn, ct);
        var owner = ownerGuid is { } g ? await sink.ResolveByGuidAsync(g.ToString(), ct) : null;
        if (owner is null)
            return (null, "the owner named was not found in the directory, or could not be read.");
        if (!CanOwnGroup(owner.IsClass))
            return (null, "the owner named is not a user account.");
        if (string.IsNullOrWhiteSpace(owner.DistinguishedName))
            return (null, "the owner named has no distinguished name.");
        return (owner.DistinguishedName, null);
    }

    /// <summary>The classes whose manager this channel sets: a user (a computer is one in the directory's class chain) and a contact.</summary>
    public static bool CanHaveManager(Func<string, bool> isClass) => isClass("user") || isClass("contact");

    /// <summary>
    /// MANAGER-RESOLVED-01: the directory's own distinguished name for the manager a caller named, or why it is refused.
    /// One rule for every door a manager value can arrive through (SetManager, "manager" among SetAttributes, and the
    /// manager named on a create).
    /// A value the directory cannot find, or a read that fails, refuses: nothing is written unchecked.
    /// </summary>
    internal static async Task<(string? Dn, string? Refusal)> ResolveManagerAsync(ActiveDirectorySink sink, string managerDn, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(managerDn))
            return (null, "the manager named is blank.");
        var managerGuid = await sink.ReadObjectGuidByDnAsync(managerDn, ct);
        var manager = managerGuid is { } g ? await sink.ResolveByGuidAsync(g.ToString(), ct) : null;
        if (manager is null)
            return (null, "the manager named was not found in the directory, or could not be read.");
        if (!CanBeManager(manager.IsClass))
            return (null, "the manager named is not a user account or a contact.");
        if (string.IsNullOrWhiteSpace(manager.DistinguishedName))
            return (null, "the manager named has no distinguished name.");
        return (manager.DistinguishedName, null);
    }

    /// <summary>Who can be named as a manager: a person's account or a contact. Not a computer (whose class chain also carries "user"), not a group.</summary>
    public static bool CanBeManager(Func<string, bool> isClass) => (isClass("user") && !isClass("computer")) || isClass("contact");

    /// <summary>MANAGED-BY-01: the classes whose "managed by" this agent writes: a group, an organizational unit, a computer.</summary>
    public static bool CanBeManagedBy(Func<string, bool> isClass) => isClass("group") || isClass("organizationalUnit") || isClass("computer");

    /// <summary>
    /// True when a computer's account, as read, is that of a member computer: its userAccountControl parses and
    /// carries neither SERVER_TRUST_ACCOUNT (a domain controller) nor PARTIAL_SECRETS_ACCOUNT (a read-only one), and
    /// its primary group parses and is neither Domain Controllers (516) nor Read-only Domain Controllers (521). A
    /// value that does not parse is not one.
    /// </summary>
    public static bool IsMemberComputerAccount(string? userAccountControl, string? primaryGroupId) =>
        int.TryParse(userAccountControl, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var flags)
        && (flags & (0x2000 | 0x04000000)) == 0
        && int.TryParse(primaryGroupId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var primaryGroup)
        && primaryGroup is not (516 or 521);

    // ── SetGroupOwner (GROUP-OWNER-01) ───────────────────────────────────────
    // The owner of an EXISTING group: the directory's managedBy, which a create could already set and
    // nothing could change afterwards. Shaped like SetManager, with three differences that matter:
    //   - the owner arrives as an objectGuid and is resolved HERE, against the directory, the way a
    //     group member is. A distinguished name sent by the caller could be stale or could name anything;
    //   - a privileged group is refused, by the same rule membership changes use. Who owns Domain Admins
    //     is not a console edit;
    //   - clearing is explicit (clearOwner: true). A payload that simply omits the owner is refused, so a
    //     caller's bug cannot blank an owner.
    //
    // MANAGED-BY-01 (2026-12-09): SetManagedBy is this operation for the three classes the directory's
    // "Managed By" page serves (group, organizational unit, computer). Both names keep every rule below;
    // SetGroupOwner still takes a group only.
    private async Task<(bool, string)> DoSetGroupOwnerAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, string op, string sourceConnectionName, CancellationToken ct)
    {
        // (5) the GUID-resolved target MUST be of a class this operation serves.
        if (op == OpSetGroupOwner && !target.IsClass("group"))
            return (false, "ApplyObjectWrite: SetGroupOwner target is not a group object.");
        if (!CanBeManagedBy(target.IsClass))
            return (false, $"ApplyObjectWrite: {op} target is not a group, an organizational unit or a computer.");

        // (7) privileged-group guard, the membership rule.
        if (target.IsClass("group") && IsPrivilegedGroup(target, out var why))
            return (false, $"ApplyObjectWrite: refusing to change the owner of a privileged group ({why}).");

        // The rule every class but a plain user is written under (CLASS-ATTRIBUTE-WRITES-01): inside the permitted
        // base DNs and never when the directory protects the object.
        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false, string.Concat($"ApplyObjectWrite: {op} refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        var (guarded, guardReason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return (false, $"ApplyObjectWrite: {op} refused: {guardReason}");

        // Who manages a domain controller's computer account is not a console edit: on a read-only domain controller
        // the directory makes that account a local administrator of the server. Unreadable flags refuse.
        if (target.IsClass("computer"))
        {
            var flags = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, new[] { "userAccountControl", "primaryGroupID" }, ct);
            if (flags is null || !flags.TryGetValue("userAccountControl", out var uac) || !flags.TryGetValue("primaryGroupID", out var primaryGroup)
                || !IsMemberComputerAccount(uac, primaryGroup))
                return (false, $"ApplyObjectWrite: {op} refused: the computer is a domain controller, or its account flags could not be read.");
        }

        // (3) this operation writes managedBy and nothing else; it takes no attribute bag.
        if (p.Attributes is { Count: > 0 })
            return (false, $"ApplyObjectWrite: {op} takes the owner as ownerObjectGuid and writes no other attribute.");

        var clear = p.ClearOwner == true;
        var hasOwner = !string.IsNullOrWhiteSpace(p.OwnerObjectGuid);
        if (clear == hasOwner)
            return (false, clear
                ? $"ApplyObjectWrite: {op} names an owner and asks to clear it; send one or the other."
                : $"ApplyObjectWrite: {op} names no owner. Send ownerObjectGuid, or clearOwner to remove the owner.");

        string? ownerDn = null;
        if (hasOwner)
        {
            if (!Guid.TryParse(p.OwnerObjectGuid, out var ownerGuid) || ownerGuid == Guid.Empty)
                return (false, "ApplyObjectWrite: ownerObjectGuid is not a GUID.");

            // Re-resolved by GUID like the target. The owner must be a user account: not a group, and
            // not a computer (whose class chain also carries "user").
            var owner = await sink.ResolveByGuidAsync(p.OwnerObjectGuid!, ct);
            if (owner is null)
                return (false, $"ApplyObjectWrite: ownerObjectGuid {p.OwnerObjectGuid} resolved to no AD object.");
            if (!CanOwnGroup(owner.IsClass))
                return (false, $"ApplyObjectWrite: {op} refused: the owner is not a user account.");
            if (string.IsNullOrWhiteSpace(owner.DistinguishedName))
                return (false, $"ApplyObjectWrite: {op} refused: the owner has no distinguished name.");
            ownerDn = owner.DistinguishedName;
        }

        // What the group's owner was before this write, so the caller can record it and put it back.
        // Null when the read failed: the write still happens, the prior value is just not reported.
        var prior = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, new[] { "managedBy" }, ct);

        // (9) Replace on the GUID-resolved group; a null value clears. Never the dnHint.
        var r = await sink.SetAttributeByGuidAsync(p.ObjectGuid!, "managedBy", ownerDn, ct);
        if (r.Outcome == SinkWriteOutcome.Failed)
            return (false, $"ApplyObjectWrite: {op} failed: {r.ErrorMessage}");

        LastResultJson = JsonSerializer.Serialize(new { priorValues = prior, ownerDn });
        return (true, ownerDn is null
            ? $"{op} cleared the owner of {SafeDn(target)}."
            : $"{op} set the owner of {SafeDn(target)}.");
    }

    // ── Enable / Disable ─────────────────────────────────────────────────────
    /// <summary>
    /// ACCOUNT-STATE-BOUNDS-01: why an account is not enabled or disabled from a console, or null when it may be.
    /// The account's facts are read fresh from the directory; facts that could not be read refuse (fail closed).
    /// A built-in account (Administrator, Guest, krbtgt: by RID or by name) is refused both ways. A protected
    /// account (adminCount is 1) is refused for Enable only. A computer must be a member computer, both ways.
    /// </summary>
    public static string? AccountStateRefusal(bool enabling, bool isComputer, IReadOnlyDictionary<string, string?>? facts, uint? rid, string? samAccountName)
    {
        if (facts is null) return "the account could not be read, so nothing was changed.";
        if (rid is 500 or 501 or 502
            || string.Equals(samAccountName, "Administrator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(samAccountName, "Guest", StringComparison.OrdinalIgnoreCase)
            || string.Equals(samAccountName, "krbtgt", StringComparison.OrdinalIgnoreCase))
            return "the account is one of the directory's built-in accounts (Administrator, Guest, krbtgt).";
        // Every account carries userAccountControl. Its absence means the read returned nothing useful (the bind
        // account may not read this object), and then a missing adminCount proves nothing.
        if (!facts.TryGetValue("userAccountControl", out var uac) || !int.TryParse(uac, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            return "the account's flags could not be read, so nothing was changed.";
        if (isComputer)
        {
            if (!facts.TryGetValue("primaryGroupID", out var primaryGroup) || !IsMemberComputerAccount(uac, primaryGroup))
                return "the computer is a domain controller, or its account flags could not be read.";
        }
        facts.TryGetValue("adminCount", out var adminCount);
        if (enabling && string.Equals(adminCount?.Trim(), "1", StringComparison.Ordinal))
            return "the account is protected by the directory (adminCount is 1). A protected account is not enabled from here; it can be disabled.";
        return null;
    }

    /// <summary>
    /// MOVE-SOURCE-BOUNDS-01: true when a blocked container lies at or below the object, so moving the object would
    /// carry the blocked container with it. A block that cannot be read counts as held (fail closed).
    /// </summary>
    public static bool HoldsBlockedContainer(string? sourceDn, CreationScope scope)
    {
        if (scope.Blocked is null) return false;
        foreach (var blocked in scope.Blocked)
        {
            if (!BaseDnContainment.IsWellFormedDn(blocked)) return true;
            if (BaseDnContainment.IsContained(blocked, new[] { sourceDn ?? string.Empty })) return true;
        }
        return false;
    }

    private async Task<(bool, string)> DoEnableAsync(
        ActiveDirectorySink sink, AdResolvedObject target, string objectGuid, bool enabled, string sourceConnectionName, CancellationToken ct)
    {
        var op = enabled ? "Enable" : "Disable";
        // (5) Enable/Disable only apply to a user account, never a group.
        if (!target.IsClass("user"))
            return (false, $"ApplyObjectWrite: {op} target is not a user object.");

        // ACCOUNT-STATE-BOUNDS-01 (security review 2026-12-10; Jacob's two decisions the same day). Until now this
        // operation reached every account the bind account can write: one in a blocked container, a protected
        // administrator, krbtgt, a domain controller. It now keeps the refusals a password reset and an unlock keep,
        // with one difference he chose: a protected account may be DISABLED (an administrator who leaves is cut
        // off), never enabled; the three built-in accounts are refused both ways.
        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false, string.Concat($"ApplyObjectWrite: {op} refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        var facts = await sink.ReadAttributesByGuidAsync(objectGuid, new[] { "adminCount", "userAccountControl", "primaryGroupID" }, ct);
        if (AccountStateRefusal(enabled, target.IsClass("computer"), facts, target.Rid, target.SamAccountName) is string refusal)
            return (false, $"ApplyObjectWrite: {op} refused: {refusal}");

        // (9) the sink re-resolves the GUID again and flips ACCOUNTDISABLE.
        var r = await sink.SetEnabledByGuidAsync(objectGuid, enabled, ct);
        return ResultToTuple(r, enabled ? $"Enabled {SafeDn(target)}." : $"Disabled {SafeDn(target)}.");
    }

    // ── Clear "password never expires" ───────────────────────────────────────
    private async Task<(bool, string)> DoClearPasswordNeverExpiresAsync(
        ActiveDirectorySink sink, AdResolvedObject target, string objectGuid, CancellationToken ct)
    {
        // (5) a user account's flag: never a group, and not a computer (whose class chain also carries "user").
        if (!target.IsClass("user") || target.IsClass("computer"))
            return (false, "ApplyObjectWrite: ClearPasswordNeverExpires target is not a user account.");

        var r = await sink.SetPasswordNeverExpiresByGuidAsync(objectGuid, neverExpires: false, ct);
        return ResultToTuple(r, $"Cleared password-never-expires on {SafeDn(target)}.");
    }

    /// <summary>
    /// UNLOCK-01: the directory unlocks an account when lockoutTime is set to zero. The caller supplies no value and no
    /// attribute name: a user account (never a group, never a computer) and that one write.
    /// </summary>
    private async Task<(bool, string)> DoUnlockAccountAsync(
        ActiveDirectorySink sink, AdResolvedObject target, string objectGuid, string sourceConnectionName, CancellationToken ct)
    {
        if (!target.IsClass("user") || target.IsClass("computer"))
            return (false, "ApplyObjectWrite: UnlockAccount target is not a user account.");

        // The same two refusals a password reset has (security review 2026-12-07): outside the permitted base DNs, or
        // an AdminSDHolder-protected or built-in account. Without them an unlock reached accounts a reset refuses,
        // and repeated unlocks take away lockout as the brake on guessing such an account's password.
        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false,
                string.Concat("UnlockAccount refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(objectGuid, ct);
        if (guarded)
            return (false, $"UnlockAccount REFUSED: {reason}");

        var r = await sink.SetAttributeByGuidAsync(objectGuid, "lockoutTime", "0", ct);
        return ResultToTuple(r, $"Unlocked {SafeDn(target)}.");
    }

    /// <summary>
    /// SPN-WRITE-01 (IdentityCenter UC040-F87; Jacob 2026-12-10: "write through job server"): one service principal
    /// name added to or removed from an account. A name on an account decides who a service ticket is issued for and
    /// makes the account's password a target for offline guessing, so every class is held to the rule the classes
    /// other than a plain user are written under: inside the permitted base DNs, never a protected or built-in
    /// account, never a domain controller. The name's shape is checked here; that no other object holds it, by the sink.
    /// </summary>
    private async Task<(bool, string)> DoServicePrincipalNameAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, bool add, string sourceConnectionName, CancellationToken ct)
    {
        var op = add ? OpAddServicePrincipalName : OpRemoveServicePrincipalName;
        // (5) an account: a user, a computer or a managed service account (all carry the user class). Not a group, a contact or a container.
        if (!target.IsClass("user"))
            return (false, $"ApplyObjectWrite: {op} target is not an account.");

        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false, string.Concat($"ApplyObjectWrite: {op} refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        var (guarded, guardReason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return (false, $"ApplyObjectWrite: {op} refused: {guardReason}");
        if (target.IsClass("computer"))
        {
            var flags = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, new[] { "userAccountControl", "primaryGroupID" }, ct);
            if (flags is null || !flags.TryGetValue("userAccountControl", out var uac) || !flags.TryGetValue("primaryGroupID", out var primaryGroup)
                || !IsMemberComputerAccount(uac, primaryGroup))
                return (false, $"ApplyObjectWrite: {op} refused: the computer is a domain controller, or its account flags could not be read.");
        }

        // (3) the name and nothing else.
        if (p.Attributes is { Count: > 0 })
            return (false, $"ApplyObjectWrite: {op} takes the name as servicePrincipalName and writes no other attribute.");
        var name = p.ServicePrincipalName?.Trim();
        if (!IsValidServicePrincipalName(name))
            return (false, $"ApplyObjectWrite: {op} refused: the name is not a service principal name (service/host, service/host:port or service/host/name, up to {MaxServicePrincipalNameLength} characters; letters, digits and - . _ : $ only).");
        // Security review 2026-12-10: the directory's own service classes are not given to an account from a console
        // (HOST only to a computer). A removal of one is allowed: taking a wrong name off is the repair.
        if (add && ReservedServiceClass(name!) is { } reserved && !(reserved.Equals("HOST", StringComparison.OrdinalIgnoreCase) && target.IsClass("computer")))
            return (false, $"ApplyObjectWrite: {op} refused: the service class '{reserved}' is the directory's own and is not given to an account from a console.");
        // Delegation, trust and managed service accounts, and any account in a privileged group by its own token
        // groups (adminCount lags a new membership by up to an hour).
        var (spnGuarded, spnGuardReason) = await sink.IsServicePrincipalNameGuardedAsync(p.ObjectGuid!, ServicePrincipalNamePrivilegedRids, ct);
        if (spnGuarded)
            return (false, $"ApplyObjectWrite: {op} refused: {spnGuardReason}");

        var r = await sink.ModifyServicePrincipalNameByGuidAsync(p.ObjectGuid!, name!, add, ct);
        if (r.Outcome == SinkWriteOutcome.Failed)
            return (false, $"ApplyObjectWrite: {op} failed: {r.ErrorMessage}");
        var already = r.Outcome == SinkWriteOutcome.Skipped;
        return (true, add
            ? (already ? $"{SafeDn(target)} already holds the service principal name." : $"Added the service principal name to {SafeDn(target)}.")
            : (already ? $"{SafeDn(target)} did not hold the service principal name." : $"Removed the service principal name from {SafeDn(target)}."));
    }

    /// <summary>
    /// ATTRIBUTE-WRITE-ANY-01 (Jacob 2026-12-22: "any attribute except a blocked list"): ONE attribute of an object set
    /// to one typed value, or cleared. IdentityCenter sends this for an administrator only; the agent cannot know who
    /// asked, so every rule that does not depend on the person is applied here again:
    /// the name is not on the blocked list (<see cref="DirectoryAttributeWriteRule.WhyBlocked"/>); the object is
    /// inside the permitted base DNs, is not protected or built-in, is not a privileged group, is not a domain
    /// controller, and (an account) is not in a privileged group by its own token groups; the directory's schema
    /// allows the attribute on the object's class as one stored value of text, a whole number or yes/no; and the
    /// value has that shape. What the attribute held before is reported, so the change can be put back.
    /// </summary>
    /// <summary>
    /// The checks every change of one attribute by its name shares (one typed value, or one value of several): the
    /// one attribute and its name, the blocked list, the class, the object's own guards, and the schema of the
    /// object's class. Answers the name, the value as sent and the schema's definition of the attribute on the class
    /// (null when the class does not have it), or the refusal.
    /// </summary>
    private async Task<(string Name, JsonElement? RawValue, DirectorySchemaAttribute? Definition, (bool, string)? Refusal)> GuardDirectoryAttributeAsync(
        string op, ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, Guid tenantId, string sourceConnectionName, CancellationToken ct)
    {
        static (string, JsonElement?, DirectorySchemaAttribute?, (bool, string)?) Refuse(string message) => (string.Empty, null, null, (false, message));
        // (3) one attribute, by a name that is not blocked.
        if (p.Attributes is not { Count: 1 })
            return Refuse($"ApplyObjectWrite: {op} takes exactly one attribute.");
        var (name, rawValue) = (p.Attributes.Keys.First(), p.Attributes.Values.First());
        if (DirectoryAttributeWriteRule.WhyBlocked(name) is { } blocked)
            return Refuse($"ApplyObjectWrite: {op} refused: '{(DirectoryAttributeWriteRule.IsAttributeName(name) ? name : "the attribute")}' is not changed this way: {blocked}");

        // (5) Security review 2026-12-22: only the classes SetAttributes writes on at all. A domain, the schema, a
        // trust, a policy, a published service, a share and a printer are refused whatever the attribute: on those
        // an attribute is a setting of the directory. An attribute on the class's own SetAttributes list goes that
        // way, so its own rules for the value (a display name, an expiry, a manager) always apply.
        var listed = WritableAttributesFor(target.IsClass, out _);
        if (listed is null)
            return Refuse($"ApplyObjectWrite: {op} refused: an attribute is changed this way on an account, a group, a contact, a computer, an organizational unit or a container only.");
        if (listed.ContainsKey(name))
            return Refuse($"ApplyObjectWrite: {op} refused: '{name}' is changed as SetAttributes on this class.");

        // The object: the rule every class but a plain user is written under, kept here for a user as well.
        if (target.IsClass("group") && IsPrivilegedGroup(target, out var whyGroup))
            return Refuse($"ApplyObjectWrite: {op} refused: {SafeDn(target)} is a privileged group ({whyGroup}).");
        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return Refuse(string.Concat($"ApplyObjectWrite: {op} refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        var (guarded, guardReason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return Refuse($"ApplyObjectWrite: {op} refused: {guardReason}");
        if (target.IsClass("computer"))
        {
            var flags = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, new[] { "userAccountControl", "primaryGroupID" }, ct);
            if (flags is null || !flags.TryGetValue("userAccountControl", out var uac) || !flags.TryGetValue("primaryGroupID", out var primaryGroup)
                || !IsMemberComputerAccount(uac, primaryGroup))
                return Refuse($"ApplyObjectWrite: {op} refused: the computer is a domain controller, or its account flags could not be read.");
        }
        else if (target.IsClass("user"))
        {
            var (privileged, privilegedReason) = await sink.IsServicePrincipalNameGuardedAsync(p.ObjectGuid!, ServicePrincipalNamePrivilegedRids, ct);
            if (privileged)
                return Refuse($"ApplyObjectWrite: {op} refused: {privilegedReason}");
        }

        // The schema: the attribute must be one the directory allows on this object's own class. Unreadable refuses.
        var objectClass = target.ObjectClasses.LastOrDefault();
        var reader = _adapters.FirstOrDefault(a => string.Equals(a.SystemType, "ActiveDirectory", StringComparison.OrdinalIgnoreCase))?.CreateSchemaReader(tenantId);
        if (reader is null || string.IsNullOrWhiteSpace(objectClass))
            return Refuse($"ApplyObjectWrite: {op} refused: the directory's schema could not be read, so the attribute was not checked against it.");
        IReadOnlyList<DirectorySchemaClass>? schema;
        try { schema = await reader.ReadAsync(new[] { objectClass }, ct); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Operation}: the schema of class {ObjectClass} could not be read; the write is refused.", op, objectClass);
            return Refuse($"ApplyObjectWrite: {op} refused: the directory's schema could not be read, so the attribute was not checked against it.");
        }
        var ofClass = schema?.FirstOrDefault();
        if (ofClass is null || ofClass.Attributes.Count == 0)
            return Refuse($"ApplyObjectWrite: {op} refused: the directory's schema could not be read, so the attribute was not checked against it.");
        var definition = ofClass.Attributes.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        // EXTENSION-NAMED-01: an attribute the directory did not ship with is changed only when it is named
        // on this job server. With no list (none stored, or it could not be read) none is.
        if (definition is not null)
        {
            var named = _extensionAttributes is null ? Array.Empty<string>() : await _extensionAttributes.ReadNamedAsync();
            if (DirectoryAttributeWriteRule.WhyExtensionRefused(definition.Name, definition.Shipped, named) is { } notNamed)
                return Refuse($"ApplyObjectWrite: {op} refused: '{definition.Name}' is not changed this way: {notNamed}");
        }
        return (name, rawValue, definition, null);
    }

    private async Task<(bool, string)> DoSetDirectoryAttributeAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, Guid tenantId, string sourceConnectionName, CancellationToken ct)
    {
        const string op = DirectoryAttributeWriteRule.Operation;
        var (name, rawValue, definition, refusal) = await GuardDirectoryAttributeAsync(op, sink, target, p, tenantId, sourceConnectionName, ct);
        if (refusal is { } refused) return refused;
        if (DirectoryAttributeWriteRule.WhyNotTyped(definition is not null, definition?.Syntax, definition?.SingleValued ?? false, definition?.Constructed ?? false) is { } notTyped)
            return (false, $"ApplyObjectWrite: {op} refused: '{name}' is not changed this way: {notTyped}");

        if (!DirectoryAttributeWriteRule.TryShape(definition!.Syntax, JsonValueToString(rawValue), out var value, out var shapeRefusal))
            return (false, $"ApplyObjectWrite: {op} refused: {shapeRefusal}");

        // The name as the schema writes it, never as it was sent.
        var canonical = definition.Name;
        var prior = await sink.ReadAttributesByGuidAsync(p.ObjectGuid!, new[] { canonical }, ct);
        var r = await sink.SetAttributeByGuidAsync(p.ObjectGuid!, canonical, value, ct);
        if (r.Outcome == SinkWriteOutcome.Failed)
            return (false, $"ApplyObjectWrite: {op}('{canonical}') failed: {r.ErrorMessage}");
        if (prior is not null) LastResultJson = JsonSerializer.Serialize(new { priorValues = prior });
        return (true, value is null ? $"Cleared {canonical} on {SafeDn(target)}." : $"Set {canonical} on {SafeDn(target)}.");
    }

    /// <summary>
    /// ATTRIBUTE-VALUES-01: ONE value added to or removed from an attribute that holds several, under every rule
    /// <see cref="DoSetDirectoryAttributeAsync"/> keeps (the same checks, by the same method), with the schema asked
    /// for an attribute of several text values instead of one. A delta, never a replace.
    /// </summary>
    private async Task<(bool, string)> DoDirectoryAttributeValueAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, bool add, Guid tenantId, string sourceConnectionName, CancellationToken ct)
    {
        var op = add ? DirectoryAttributeWriteRule.OperationAddValue : DirectoryAttributeWriteRule.OperationRemoveValue;
        var (name, rawValue, definition, refusal) = await GuardDirectoryAttributeAsync(op, sink, target, p, tenantId, sourceConnectionName, ct);
        if (refusal is { } refused) return refused;
        if (DirectoryAttributeWriteRule.WhyNotListed(definition is not null, definition?.Syntax, definition?.SingleValued ?? true, definition?.Constructed ?? false) is { } notListed)
            return (false, $"ApplyObjectWrite: {op} refused: '{name}' is not changed this way: {notListed}");
        if (!DirectoryAttributeWriteRule.TryShape(definition!.Syntax, JsonValueToString(rawValue), out var value, out var shapeRefusal))
            return (false, $"ApplyObjectWrite: {op} refused: {shapeRefusal}");
        if (value is null)
            return (false, $"ApplyObjectWrite: {op} refused: there is no value.");

        var canonical = definition.Name;
        var r = await sink.ModifyAttributeValueByGuidAsync(p.ObjectGuid!, canonical, value, add, DirectoryAttributeWriteRule.MaxValues, ct);
        if (r.Outcome == SinkWriteOutcome.Failed)
            return (false, $"ApplyObjectWrite: {op}('{canonical}') failed: {r.ErrorMessage}");
        var already = r.Outcome == SinkWriteOutcome.Skipped;
        return (true, add
            ? (already ? $"{SafeDn(target)} already holds the value in {canonical}." : $"Added a value to {canonical} on {SafeDn(target)}.")
            : (already ? $"{SafeDn(target)} did not hold the value in {canonical}." : $"Removed a value from {canonical} on {SafeDn(target)}."));
    }

    /// <summary>
    /// ADDRESS-LIST-WRITE-01 (Jacob 2026-12-21: the address list is a list "I can add and remove from ... even make one
    /// primary"): one e-mail address added to, removed from or made the primary of a user's, a group's or a contact's
    /// address list. An address decides whose mail an object receives and, once the cloud directory reads it, who can
    /// be signed in or written to under it, so the object is held to the rule every class but a plain user is written
    /// under: inside the permitted base DNs, never a protected or built-in object, never a privileged group, never a
    /// computer. The address's shape is checked here; that no other object holds it, by the sink.
    /// </summary>
    private async Task<(bool, string)> DoAddressListAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, string op, AddressListChangeKind kind, string sourceConnectionName, CancellationToken ct)
    {
        var account = target.IsClass("user") && !target.IsClass("computer");
        if (!account && !target.IsClass("group") && !target.IsClass("contact"))
            return (false, $"ApplyObjectWrite: {op} target is not a user, a group or a contact.");
        if (target.IsClass("group") && IsPrivilegedGroup(target, out var why))
            return (false, $"ApplyObjectWrite: {op} refused: the addresses of a privileged group ({why}) are not changed from a console.");

        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false, string.Concat($"ApplyObjectWrite: {op} refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        var (guarded, guardReason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
        if (guarded)
            return (false, $"ApplyObjectWrite: {op} refused: {guardReason}");

        // Security review 2026-12-21: an account in a privileged group by its own token groups (the directory stamps a
        // new member as protected only within the hour), trusted for delegation, or a trust account. The rule a
        // service principal name is written under, not a copy of it.
        if (account)
        {
            var (privileged, privilegedReason) = await sink.IsServicePrincipalNameGuardedAsync(p.ObjectGuid!, ServicePrincipalNamePrivilegedRids, ct);
            if (privileged)
                return (false, $"ApplyObjectWrite: {op} refused: {privilegedReason}");
        }

        // The address and nothing else.
        if (p.Attributes is { Count: > 0 })
            return (false, $"ApplyObjectWrite: {op} takes the address as proxyAddress and writes no other attribute.");
        var address = p.ProxyAddress?.Trim();
        if (!AddressListChange.IsAddress(address))
            return (false, $"ApplyObjectWrite: {op} refused: that is not an e-mail address (name@domain, up to {AddressListChange.MaxAddressLength} characters, no type such as smtp:).");

        var (r, newList) = await sink.ModifyAddressListByGuidAsync(p.ObjectGuid!, address!, kind, ct);
        if (r.Outcome == SinkWriteOutcome.Failed)
            return (false, $"ApplyObjectWrite: {op} failed: {r.ErrorMessage}");
        // The list as the directory now holds it, so the caller records what was written and not what it expected.
        if (newList is not null) LastResultJson = JsonSerializer.Serialize(new { proxyAddresses = newList });
        if (r.Outcome == SinkWriteOutcome.Skipped)
            return (true, $"The address list of {SafeDn(target)} already was as asked.");
        return (true, kind switch
        {
            AddressListChangeKind.Add => $"Added the address to {SafeDn(target)}.",
            AddressListChangeKind.Remove => $"Removed the address from {SafeDn(target)}.",
            _ => $"Made the address the primary address of {SafeDn(target)}."
        });
    }

    /// <summary>
    /// A service principal name as the directory writes them: a service class, a host, and optionally a port or a
    /// service name (class/host, class/host:port, class/host/name). No whitespace or control characters, no empty
    /// part, at most two slashes, within the length taken.
    /// </summary>
    public static bool IsValidServicePrincipalName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxServicePrincipalNameLength) return false;
        foreach (var c in name)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) return false;
        var parts = name.Split('/');
        if (parts.Length is < 2 or > 3) return false;
        foreach (var part in parts)
            if (part.Length == 0) return false;
        foreach (var c in parts[0])
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        // The host and the service name: ASCII letters and digits and - . _ : $ only. No look-alike letters, and no
        // semicolon (the catalog joins an account's names with one).
        for (var i = 1; i < parts.Length; i++)
            foreach (var c in parts[i])
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '$')) return false;
        return true;
    }

    /// <summary>
    /// The service classes the directory registers for itself: the ticket-granting and password-change services, a
    /// domain controller's directory, catalog, name and replication services, and HOST (which stands for every
    /// built-in service on a computer).
    /// </summary>
    private static readonly HashSet<string> ReservedServiceClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "krbtgt", "kadmin", "ldap", "GC", "DNS", "RestrictedKrbHost", "HOST", "E3514235-4B06-11D1-AB04-00C04FC2DCD2"
    };

    /// <summary>The name's service class when it is one the directory registers for itself; null otherwise.</summary>
    public static string? ReservedServiceClass(string name)
    {
        var cls = name.Split('/')[0];
        return ReservedServiceClasses.Contains(cls) ? cls : null;
    }

    /// <summary>
    /// Well-known RIDs whose members are not given a service principal name from a console: Domain, Schema and
    /// Enterprise Admins, Group Policy Creator Owners, the domain controller groups, and the built-in Administrators,
    /// Account, Server, Print and Backup Operators.
    /// </summary>
    public static readonly IReadOnlyCollection<uint> ServicePrincipalNamePrivilegedRids = new HashSet<uint> { 512, 516, 518, 519, 520, 521, 544, 548, 549, 550, 551 };

    /// <summary>
    /// RENAME-01: a user, group or contact gets a new name where it is. Not a computer, and not an organizational unit
    /// or a container: a container's name is part of every path under it, and a rename of one is a move of its subtree.
    /// The name is refused when it is empty, longer than the directory allows, or holds a control character; the sink
    /// escapes it. The DN the directory then holds rides back so the catalog follows on confirmation.
    /// </summary>
    private async Task<(bool, string)> DoRenameObjectAsync(
        ActiveDirectorySink sink, AdResolvedObject target, ApplyObjectWritePayload p, string sourceConnectionName, CancellationToken ct)
    {
        if (target.IsClass("computer") || !(target.IsClass("user") || target.IsClass("group") || target.IsClass("contact")))
            return (false, "ApplyObjectWrite: RenameObject target is not a user, a group or a contact.");

        // Security review 2026-12-07: a rename stays inside the permitted base DNs and never touches a privileged
        // group or an AdminSDHolder-protected or built-in account. A rename grants nothing, but a renamed admin
        // account or admin group deceives the people who read the directory and breaks references by name.
        var permitted = await _baseDnPolicy.GetScopeAsync(sourceConnectionName);
        if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))
            return (false,
                string.Concat("RenameObject refused: ", BaseDnContainment.WhyNotContained(target.DistinguishedName, permitted, sourceConnectionName)));
        if (target.IsClass("group") && IsPrivilegedGroup(target, out var whyGroup))
            return (false, $"RenameObject REFUSED: privileged group ({whyGroup}).");
        if (target.IsClass("user"))
        {
            var (guarded, reason) = await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);
            if (guarded)
                return (false, $"RenameObject REFUSED: {reason}");
        }

        if (ObjectNameRefusal(p.NewName) is string refusal)
            return (false, $"ApplyObjectWrite: RenameObject: {refusal}");

        var result = await sink.RenameAsync(p.ObjectGuid!, p.NewName!.Trim(), ct);
        if (result.Outcome != ProvisionOutcome.Success)
            return (false, $"RenameObject failed: {result.ErrorMessage}");

        LastResultJson = JsonSerializer.Serialize(new { distinguishedName = result.ExternalId });
        return (true, $"Renamed object; it is now {result.ExternalId}.");
    }

    /// <summary>Why a name cannot be given to an object, or null when it can. Pure, so the rule is unit-tested.</summary>
    public static string? ObjectNameRefusal(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return "a new name is required.";
        if (trimmed.Length > MaxObjectNameLength) return $"the name is longer than {MaxObjectNameLength} characters.";
        if (trimmed.Any(char.IsControl)) return "the name holds a control character.";
        // Invisible and direction-changing characters (zero-width joiners, right-to-left override) make a name that
        // reads as another one.
        if (trimmed.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return "the name holds an invisible formatting character.";
        return null;
    }

    /// <summary>Why a display name cannot be written, or null when it can: the characters a new object name refuses.</summary>
    public static string? DisplayNameRefusal(string value)
    {
        if (value.Any(char.IsControl)) return "the value holds a control character.";
        if (value.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return "the value holds an invisible formatting character.";
        return null;
    }

    // ── Add / Remove group member (DELTA) ────────────────────────────────────
    private async Task<(bool, string)> DoMembershipAsync(
        ActiveDirectorySink sink, AdResolvedObject groupTarget, ApplyObjectWritePayload p, bool add, CancellationToken ct)
    {
        // (5) the GUID-resolved target MUST actually be a group.
        if (!groupTarget.IsClass("group"))
            return (false, $"ApplyObjectWrite: {(add ? "AddGroupMember" : "RemoveGroupMember")} target is not a group object.");

        // (7) privileged-group guard — refuse membership writes to admin groups.
        if (IsPrivilegedGroup(groupTarget, out var why))
            return (false, $"ApplyObjectWrite: refusing membership write to privileged group ({why}).");

        if (!Guid.TryParse(p.MemberObjectGuid, out var memberGuid) || memberGuid == Guid.Empty)
            return (false, "ApplyObjectWrite: memberObjectGuid is missing or not a GUID.");

        // (6) DELTA add/remove — sink uses Add/Delete on 'member', re-resolving
        // BOTH the group (payload objectGuid) and the member by GUID. Never the
        // full-replace path.
        var r = add
            ? await sink.AddGroupMemberAsync(p.ObjectGuid!, p.MemberObjectGuid!, ct)
            : await sink.RemoveGroupMemberAsync(p.ObjectGuid!, p.MemberObjectGuid!, ct);

        var verb = add ? "Added member to" : "Removed member from";
        return ResultToTuple(r, $"{verb} {SafeDn(groupTarget)}.");
    }

    // ── (7) privileged-group identity check, against the AD-read object. Internal: the dynamic-group rebuild
    //        (AdAgentDynamicGroupExecutor) refuses the same groups by the same rule, not by a copy of it. ──
    internal static bool IsPrivilegedGroup(AdResolvedObject group, out string reason)
    {
        var rid = group.Rid;
        if (rid is not null && PrivilegedRids.Contains(rid.Value))
        {
            reason = $"well-known RID {rid.Value}";
            return true;
        }
        if (!string.IsNullOrEmpty(group.SamAccountName) && PrivilegedNames.Contains(group.SamAccountName!))
        {
            reason = $"name '{group.SamAccountName}'";
            return true;
        }
        if (!string.IsNullOrEmpty(group.Name) && PrivilegedNames.Contains(group.Name!))
        {
            reason = $"name '{group.Name}'";
            return true;
        }
        reason = string.Empty;
        return false;
    }

    private static (bool, string) ResultToTuple(SinkWriteResult r, string okMessage) =>
        r.Outcome == SinkWriteOutcome.Failed
            ? (false, $"ApplyObjectWrite failed: {r.ErrorMessage}")
            : (true, okMessage);

    private static string SafeDn(AdResolvedObject o) => o.DistinguishedName ?? "<resolved object>";

    private static string? JsonValueToString(JsonElement? el)
    {
        if (el is null) return null;
        var v = el.Value;
        return v.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            JsonValueKind.True => "TRUE",
            JsonValueKind.False => "FALSE",
            _ => v.ToString()
        };
    }

    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        // Reject trailing commas / comments — keep the parse strict.
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    /// <summary>
    /// Strict typed model for the IC ApplyObjectWrite payload (schemaVersion 1).
    /// Extra/unknown JSON properties are ignored by default; the fields we trust
    /// are exactly these. NO password / secret / token / filter / searchbase field
    /// exists here by design — password operations are deferred.
    /// </summary>
    private sealed class ApplyObjectWritePayload
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("objectGuid")] public string? ObjectGuid { get; set; }
        [JsonPropertyName("dnHint")] public string? DnHint { get; set; }            // advisory only — never a write target
        [JsonPropertyName("connectionId")] public string? ConnectionId { get; set; }  // transition only — IGNORED for credential selection
        [JsonPropertyName("sourceConnectionName")] public string? SourceConnectionName { get; set; }  // server-resolved IC DirectoryConnections.Name; the credential selector
        [JsonPropertyName("objectClass")] public string? ObjectClass { get; set; }   // advisory — AD-read class wins
        [JsonPropertyName("operation")] public string? Operation { get; set; }
        [JsonPropertyName("targetOu")] public string? TargetOu { get; set; }
        [JsonPropertyName("newName")] public string? NewName { get; set; }            // RenameObject only
        [JsonPropertyName("requireChangeAtLogon")] public bool? RequireChangeAtLogon { get; set; }
        [JsonPropertyName("recipientPublicKeyJwk")] public RecipientJwk? RecipientPublicKeyJwk { get; set; }
        [JsonPropertyName("recipientKeyFp")] public string? RecipientKeyFp { get; set; }
        [JsonPropertyName("attributes")] public Dictionary<string, JsonElement?>? Attributes { get; set; }
        [JsonPropertyName("memberObjectGuid")] public string? MemberObjectGuid { get; set; }
        // GROUP-OWNER-01: the user who becomes the group's owner, by objectGuid; resolved against the directory, never a DN.
        [JsonPropertyName("ownerObjectGuid")] public string? OwnerObjectGuid { get; set; }
        // GROUP-OWNER-01: remove the owner. Explicit, so an omitted owner is a refusal and not a clear.
        [JsonPropertyName("clearOwner")] public bool? ClearOwner { get; set; }
        // SPN-WRITE-01: the one service principal name to add or remove.
        [JsonPropertyName("servicePrincipalName")] public string? ServicePrincipalName { get; set; }
        // ADDRESS-LIST-WRITE-01: the one e-mail address to add, remove or make primary.
        [JsonPropertyName("proxyAddress")] public string? ProxyAddress { get; set; }
        // EXCHANGE-RECIPIENTS-01: the recipient inputs, validated by ExchangeRecipientPlan before any cmdlet runs.
        [JsonPropertyName("alias")] public string? Alias { get; set; }
        [JsonPropertyName("primarySmtpAddress")] public string? PrimarySmtpAddress { get; set; }
        [JsonPropertyName("remoteRoutingAddress")] public string? RemoteRoutingAddress { get; set; }
        // OBJECT-DELETE-01: delete the object with everything under it (the Tree Delete control); absent or false = a leaf only.
        [JsonPropertyName("includeSubtree")] public bool? IncludeSubtree { get; set; }
        // OBJECT-DELETE-01: a person confirmed this delete (any class; a subtree allowed); absent = a system delete under the original rule.
        [JsonPropertyName("interactive")] public bool? Interactive { get; set; }
        // OBJECT-DELETE-01: how many objects under the target the person saw; a larger listed subtree is refused.
        [JsonPropertyName("confirmedCount")] public int? ConfirmedCount { get; set; }
        // DELETE-WHILE-OFF-01: delete only while the directory says the account is disabled, read just before the delete (schemaVersion 2).
        [JsonPropertyName("requireDisabled")] public bool? RequireDisabled { get; set; }
        // FIRST-SIGN-IN-01: set the password only while the directory says nobody has used the account yet (schemaVersion 3).
        [JsonPropertyName("firstUseOnly")] public bool? FirstUseOnly { get; set; }
    }
}
