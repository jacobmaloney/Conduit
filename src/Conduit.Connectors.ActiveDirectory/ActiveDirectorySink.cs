using System;
using System.Collections.Generic;
using System.DirectoryServices.Protocols;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory;
using Conduit.Sync.Connectors;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.ActiveDirectory;

/// <summary>
/// A live AD object re-resolved by objectGUID. The agent-write executor uses
/// the AD-read class set + identity here to validate operations — never the
/// client-supplied payload class or dnHint.
/// </summary>
public sealed record AdResolvedObject(
    string DistinguishedName,
    IReadOnlyList<string> ObjectClasses,
    string? SamAccountName,
    string? Name,
    byte[]? ObjectSid)
{
    private static readonly string[] PrincipalClasses = { "user", "group", "computer", "inetOrgPerson" };

    /// <summary>True if the object's class set contains the (case-insensitive) class.</summary>
    public bool IsClass(string cls) =>
        ObjectClasses.Any(c => string.Equals(c, cls, StringComparison.OrdinalIgnoreCase));

    /// <summary>The RID (last sub-authority) of objectSid, or null if unparseable.</summary>
    public uint? Rid
    {
        get
        {
            var sid = ObjectSid;
            if (sid is null || sid.Length < 8) return null;
            int subAuthCount = sid[1];
            if (subAuthCount == 0) return null;
            int offset = 8 + (subAuthCount - 1) * 4;
            if (offset + 4 > sid.Length) return null;
            return BitConverter.ToUInt32(sid, offset); // little-endian on disk
        }
    }
}

/// <summary>
/// A connection's stored directory sign-in, handed to a Windows sign-in outside LDAP (UC041). It prints as its
/// account name only: the password never reaches a log line or an interpolated string.
/// </summary>
public sealed class AdLogonCredential
{
    public AdLogonCredential(string username, string password)
    {
        Username = username;
        Password = password;
    }

    public string Username { get; }
    public string Password { get; }

    public override string ToString() => Username;
}

/// <summary>
/// AD sink via System.DirectoryServices.Protocols. Pumps ConnectorObjects into
/// AD as create-or-update. Idempotent: looks up by sAMAccountName / userPrincipalName
/// / distinguishedName / objectGUID and either ADDs or MODIFYs.
///
/// Clean-room rewrite of IC's 1500-line DirectoryWriteService — IC uses ADSI
/// (DirectoryEntry); Conduit uses S.DS.P to match the Phase 1A source side and
/// to stay portable (no System.DirectoryServices p/invoke wedge on Linux).
///
/// === Phase 1C parity decisions (2026-05-23) ===
///   Default target OU:
///       When the project scope's BaseDN is blank, query RootDSE for
///       defaultNamingContext (with rootDomainNamingContext fallback). This
///       matches IC's DirectoryQueryService.GetDefaultNamingContextAnonymous +
///       DirectorySchemaService discovery pattern. NO silent "CN=Users,..." —
///       if RootDSE can't be reached, the write fails loud.
///
///   Password writes (unicodePwd):
///       HARD requirement: the connection must be on LDAPS (port 636) or have
///       successfully negotiated StartTLS. Soft-warn-and-continue is gone. A
///       password attribute on a non-secure connection throws — operators get
///       a clear error rather than a half-provisioned (disabled) account.
///
///   Group memberships:
///       Full-replace (not delta). The orchestrator delivers the complete
///       member list per group; we Replace the 'member' attribute wholesale.
///       Matches the Emulator sink and IC's current behavior post-V115.
/// </summary>
/// <summary>
/// An existing user found by the create pre-search (UC008-D04(a)): the account a caller must LINK to,
/// never duplicate. <see cref="Enabled"/> is null when userAccountControl could not be read.
/// </summary>
public sealed record AdExistingAccount(string DistinguishedName, Guid? ObjectGuid, bool? Enabled, string MatchedBy);

/// <summary>
/// What <see cref="ActiveDirectorySink.PrecheckCreateAsync"/> learned from ONE bind: whether this
/// connection can carry a unicodePwd write (LDAPS on :636 or a negotiated StartTLS upgrade) and whether
/// a user with the requested sAMAccountName / UPN already exists.
/// </summary>
public sealed record AdCreatePrecheck(bool SecurePasswordChannel, AdExistingAccount? Existing);

public sealed class ActiveDirectorySink : IConnectorSink
{
    private readonly Guid _tenantId;
    private readonly TenantRepository _tenantRepo;
    private readonly CredentialProtector _protector;
    private readonly ILogger<ActiveDirectorySink> _logger;
    private readonly string? _defaultBaseDn;

    private const int ADS_UF_ACCOUNTDISABLE = 0x0002;
    private const int ADS_UF_NORMAL_ACCOUNT = 0x0200;
    private const int ADS_UF_PASSWD_NOTREQD = 0x0020;
    private const int ADS_UF_WORKSTATION_TRUST_ACCOUNT = 0x1000;
    private const int ADS_UF_DONT_EXPIRE_PASSWD = 0x10000;

    public ActiveDirectorySink(
        Guid tenantId,
        TenantRepository tenantRepo,
        CredentialProtector protector,
        ILogger<ActiveDirectorySink> logger,
        string? defaultBaseDn = null)
    {
        _tenantId = tenantId;
        _tenantRepo = tenantRepo;
        _protector = protector;
        _logger = logger;
        _defaultBaseDn = defaultBaseDn;
    }

    public async Task<SinkWriteResult> UpsertAsync(ConnectorObject obj, CancellationToken cancellationToken)
    {
        try
        {
            // Phase 3 tombstone marker: source emitted a delete signal. We do NOT
            // actually delete in AD from the sink (irreversible + dangerous). The
            // honest behavior is "skip + log" — operators run delete intent through
            // the lifecycle/governance product, not the sync engine.
            if (obj.Attributes.TryGetValue("_deleted", out var dv) && dv is bool db && db)
            {
                _logger.LogInformation("AD sink saw _deleted marker for {SourceId} ({DN}) — not deleting (governance-side decision).",
                    obj.SourceId,
                    obj.Attributes.TryGetValue("distinguishedName", out var ddn) ? ddn : "<no DN>");
                return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
            }

            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException($"Tenant {_tenantId} not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException(
                    $"No 'ldap' credential stored for tenant {_tenantId}. Save credentials before running.");

            using var connection = Bind(tenant.Domain, creds, out var isSecure);

            return string.Equals(obj.ObjectClass, "Group", StringComparison.OrdinalIgnoreCase)
                ? UpsertGroup(connection, obj)
                : UpsertUser(connection, obj, isSecure);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD sink upsert failed for SourceId={SourceId}", obj.SourceId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    public async Task<SinkWriteResult> DeleteAsync(string sourceId, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException($"Tenant {_tenantId} not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential stored.");

            using var connection = Bind(tenant.Domain, creds, out _);

            // sourceId may be a DN or an objectGUID — try both.
            var dn = LooksLikeDn(sourceId)
                ? sourceId
                : FindDnByGuid(connection, sourceId);

            if (string.IsNullOrEmpty(dn))
                return SinkWriteResult.Ok(SinkWriteOutcome.Skipped); // idempotent: nothing to delete.

            connection.SendRequest(new DeleteRequest(dn));
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        catch (DirectoryOperationException ex) when (ex.Response is { ResultCode: ResultCode.NoSuchObject })
        {
            return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD sink delete failed for SourceId={SourceId}", sourceId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    public async Task<ConnectorTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId);
            if (tenant is null) return new ConnectorTestResult { IsSuccessful = false, Message = "Tenant not found." };
            var creds = await ReadCredsAsync();
            if (creds is null) return new ConnectorTestResult { IsSuccessful = false, Message = "No 'ldap' credential stored." };
            using var conn = Bind(tenant.Domain, creds, out var isSecure);
            var transport = isSecure ? "LDAPS" : "LDAP";
            return new ConnectorTestResult { IsSuccessful = true, Message = $"Bound for write over {transport}." };
        }
        catch (Exception ex)
        {
            return new ConnectorTestResult { IsSuccessful = false, Message = ex.Message };
        }
    }

    // ─── User upsert ───────────────────────────────────────────────────────

    // CREATE-ATTRS-01: the one list of user attributes a create or update writes (AdUserAttributes), the same names the
    // agent's attribute write allows; each family is the canonical name then the sync's historic aliases.
    private static readonly string[][] UserWriteFields = AdUserAttributes.WriteFamilies.ToArray();

    public static Conduit.SourceBrowsing.SourceMappingSchema? MappingSchema(string objectClass)
    {
        string[] names;
        if (objectClass.Equals("User", StringComparison.OrdinalIgnoreCase))
            names = UserWriteFields.SelectMany(f => f).Concat(["sAMAccountName", "userName", "userPrincipalName", "cn", "active"]).ToArray();
        else if (objectClass.Equals("Group", StringComparison.OrdinalIgnoreCase))
            names = ["sAMAccountName", "displayName", "cn", "description", "member", "members"];
        else return null;
        return new("Active Directory " + objectClass, names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n)
            .Select(n => new Conduit.SourceBrowsing.SourceMappingTarget(n, "", n == "active" ? "Boolean" : "String", AliasOf:
                n == "userName" ? "sAMAccountName" : n == "members" ? "member" : UserWriteFields.FirstOrDefault(f => f.Contains(n))?.First())).ToArray(),
            "Fields consumed by the AD connector's user/group upsert. Directory schema extensions, permissions, creation requirements and full membership changes are checked at execution. Secret mappings require the project editor.");
    }

    private SinkWriteResult UpsertUser(LdapConnection conn, ConnectorObject obj, bool isSecure)
    {
        string? sam = GetStr(obj, "sAMAccountName") ?? GetStr(obj, "userName") ?? GetStr(obj, "UserName");
        string? upn = GetStr(obj, "userPrincipalName") ?? GetStr(obj, "UserPrincipalName");
        string? dnFromSource = LooksLikeDn(obj.SourceId) ? obj.SourceId : null;
        string? guid = !LooksLikeDn(obj.SourceId) ? obj.SourceId : null;

        string? existingDn = null;
        if (!string.IsNullOrEmpty(dnFromSource)) existingDn = DnExists(conn, dnFromSource) ? dnFromSource : null;
        if (existingDn is null && !string.IsNullOrEmpty(guid)) existingDn = FindDnByGuid(conn, guid!);
        if (existingDn is null && !string.IsNullOrEmpty(sam)) existingDn = FindDnByFilter(conn, $"(sAMAccountName={EscapeFilter(sam!)})");
        if (existingDn is null && !string.IsNullOrEmpty(upn)) existingDn = FindDnByFilter(conn, $"(userPrincipalName={EscapeFilter(upn!)})");

        if (existingDn is not null)
        {
            ModifyUser(conn, existingDn, obj, isSecure);
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }

        if (string.IsNullOrWhiteSpace(sam))
            return SinkWriteResult.Fail("Cannot create AD user without a sAMAccountName / userName mapping.");

        var baseDn = ResolveBaseDn(conn, obj);
        if (string.IsNullOrWhiteSpace(baseDn))
            return SinkWriteResult.Fail(
                "Cannot create AD user: no target Base DN. Set scope.BaseDN on the sync project, or " +
                "ensure RootDSE.defaultNamingContext is reachable on this connection.");

        var cn = GetStr(obj, "cn") ?? GetStr(obj, "displayName") ?? sam!;
        var newDn = $"CN={EscapeDnComponent(cn)},{baseDn}";

        var addRequest = BuildUserAddRequest(newDn, obj, sam!, upn);

        // New accounts are created disabled by default until a password lands;
        // we'll flip the enable bit after the password write below.
        var requestedEnabled = !TryGetBool(obj, "active", out var a) || a;

        // NAME-COLLISION-01: as CreateAsync - a same-named different account gets "Name (sam)"; nothing is ever linked here
        // (the sAMAccountName and UPN look-ups above found no account for this user).
        var added = TryAddUser(conn, addRequest, sam!);
        if (added == AddOutcome.OtherAccountExists)
        {
            var takenDn = newDn;
            newDn = $"CN={EscapeDnComponent(CollisionCn(cn, sam!))},{baseDn}";
            addRequest.DistinguishedName = newDn;
            added = TryAddUser(conn, addRequest, sam!);
            if (added == AddOutcome.OtherAccountExists)
                return SinkWriteResult.Fail($"Cannot create {sam}: the names {takenDn} and {newDn} both belong to other accounts.");
        }
        if (added == AddOutcome.SameAccountExists)
            return SinkWriteResult.Fail($"Cannot create {sam}: an account with this sAMAccountName appeared at {newDn} during the create; the next run updates it.");

        // Password write — HARD-required LDAPS. If a password was supplied on a
        // plaintext-bound connection we throw rather than create a permanently
        // disabled, no-password account that's worse than not creating at all.
        var password = GetStr(obj, "password") ?? GetStr(obj, "userPassword");
        if (!string.IsNullOrEmpty(password))
        {
            RequireSecureForPasswordWrite(isSecure);
            SetPassword(conn, newDn, password!);
        }

        if (requestedEnabled && !string.IsNullOrEmpty(password))
        {
            SetUacFlag(conn, newDn, ADS_UF_ACCOUNTDISABLE, set: false);
        }

        return SinkWriteResult.Ok(SinkWriteOutcome.Created);
    }

    /// <summary>
    /// The LDAP add for a user: the objectClass chain, the identity (sAMAccountName, userPrincipalName), every writable
    /// user attribute the object carries (<see cref="AdUserAttributes"/>, CREATE-ATTRS-01) and the disabled initial
    /// userAccountControl (the enable bit flips after the password write). Pure (no connection), so it is pinned
    /// without a DC; one builder for the sync upsert's user create and the agent's console create.
    /// </summary>
    public static AddRequest BuildUserAddRequest(string dn, ConnectorObject obj, string sam, string? upn)
    {
        var addRequest = new AddRequest(dn,
            new DirectoryAttribute("objectClass", new[] { "top", "person", "organizationalPerson", "user" }));
        addRequest.Attributes.Add(new DirectoryAttribute("sAMAccountName", sam));
        if (!string.IsNullOrEmpty(upn)) addRequest.Attributes.Add(new DirectoryAttribute("userPrincipalName", upn));
        foreach (var field in UserWriteFields) AppendIfPresent(addRequest, obj, field);
        var initialUac = ADS_UF_NORMAL_ACCOUNT | ADS_UF_ACCOUNTDISABLE;
        addRequest.Attributes.Add(new DirectoryAttribute("userAccountControl", initialUac.ToString()));
        return addRequest;
    }

    private void ModifyUser(LdapConnection conn, string dn, ConnectorObject obj, bool isSecure)
    {
        var mods = new List<DirectoryAttributeModification>();
        foreach (var field in UserWriteFields) AddReplace(mods, obj, field);
        AddReplace(mods, obj, "userPrincipalName", "UserPrincipalName");

        if (mods.Count > 0)
        {
            var modify = new ModifyRequest(dn, mods.ToArray());
            conn.SendRequest(modify);
        }

        if (TryGetBool(obj, "active", out var active))
        {
            SetUacFlag(conn, dn, ADS_UF_ACCOUNTDISABLE, set: !active);
        }

        var password = GetStr(obj, "password") ?? GetStr(obj, "userPassword");
        if (!string.IsNullOrEmpty(password))
        {
            RequireSecureForPasswordWrite(isSecure);
            SetPassword(conn, dn, password!);
        }
    }

    // ─── Group upsert ──────────────────────────────────────────────────────

    private SinkWriteResult UpsertGroup(LdapConnection conn, ConnectorObject obj)
    {
        string? sam = GetStr(obj, "sAMAccountName") ?? GetStr(obj, "displayName") ?? GetStr(obj, "cn");
        string? dnFromSource = LooksLikeDn(obj.SourceId) ? obj.SourceId : null;
        string? guid = !LooksLikeDn(obj.SourceId) ? obj.SourceId : null;

        string? existingDn = null;
        if (!string.IsNullOrEmpty(dnFromSource)) existingDn = DnExists(conn, dnFromSource) ? dnFromSource : null;
        if (existingDn is null && !string.IsNullOrEmpty(guid)) existingDn = FindDnByGuid(conn, guid!);
        if (existingDn is null && !string.IsNullOrEmpty(sam)) existingDn = FindDnByFilter(conn, $"(&(objectCategory=group)(sAMAccountName={EscapeFilter(sam!)}))");

        if (existingDn is not null)
        {
            var mods = new List<DirectoryAttributeModification>();
            AddReplace(mods, obj, "description");
            AddReplace(mods, obj, "displayName");
            // Full-replace membership semantics — match Emulator + IC. The
            // orchestrator delivers the complete member DN list per group on
            // every run; we Replace 'member' wholesale (no diff/delta).
            ReplaceMembers(mods, obj);
            if (mods.Count > 0)
                conn.SendRequest(new ModifyRequest(existingDn, mods.ToArray()));
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }

        if (string.IsNullOrWhiteSpace(sam))
            return SinkWriteResult.Fail("Cannot create AD group without a sAMAccountName / cn mapping.");

        var baseDn = ResolveBaseDn(conn, obj);
        if (string.IsNullOrWhiteSpace(baseDn))
            return SinkWriteResult.Fail(
                "Cannot create AD group: no target Base DN. Set scope.BaseDN on the sync project, or " +
                "ensure RootDSE.defaultNamingContext is reachable on this connection.");

        var cn = GetStr(obj, "cn") ?? sam!;
        var newDn = $"CN={EscapeDnComponent(cn)},{baseDn}";
        conn.SendRequest(BuildAddRequest("group", newDn, obj, sam!));
        return SinkWriteResult.Ok(SinkWriteOutcome.Created);
    }

    // ─── Directory objects other than users (CREATE-CONSOLE-02) ────────────────

    /// <summary>
    /// Create a group, organizational unit, computer or contact (the object's ObjectClass says which) under
    /// <c>targetOU</c>, named by <c>cn</c>. Create-else-link: an entry already at that DN is reported as
    /// Linked with the existing DN and left untouched. No credential, no enable: a computer is pre-staged as
    /// ADUC does (workstation trust account, password not required). The agent executor has validated the
    /// OU against the allow-list before this is called.
    /// </summary>
    public async Task<ProvisionResult> CreateDirectoryObjectAsync(ConnectorObject newObject, CancellationToken cancellationToken)
    {
        try
        {
            var objectClass = (newObject.ObjectClass ?? "").Trim().ToLowerInvariant();
            if (objectClass is not ("group" or "organizationalunit" or "computer" or "contact"))
                return ProvisionResult.Failed($"Cannot create an AD '{newObject.ObjectClass}' here: group, organizationalUnit, computer and contact only.");

            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException($"Tenant {_tenantId} not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException(
                    $"No 'ldap' credential stored for tenant {_tenantId}. Save credentials before running.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var sam = GetStr(newObject, "sAMAccountName");
            var name = GetStr(newObject, "cn") ?? GetStr(newObject, "displayName") ?? sam?.TrimEnd('$');
            if (string.IsNullOrWhiteSpace(name))
                return ProvisionResult.Failed($"Cannot create an AD {objectClass} without a name (cn).");
            if ((objectClass is "group" or "computer") && string.IsNullOrWhiteSpace(sam))
                return ProvisionResult.Failed($"Cannot create an AD {objectClass} without a sAMAccountName.");

            var baseDn = ResolveBaseDn(conn, newObject);
            if (string.IsNullOrWhiteSpace(baseDn))
                return ProvisionResult.Failed($"Cannot create an AD {objectClass}: no target Base DN. Supply targetOU on the request.");

            var newDn = BuildRdn(objectClass, name!) + "," + baseDn;
            if (DnExists(conn, newDn))
            {
                _logger.LogInformation("AD {Class} already exists at {Dn} — linking (not creating).", objectClass, newDn);
                return ProvisionResult.LinkedExisting(newDn);
            }

            try
            {
                conn.SendRequest(BuildAddRequest(objectClass, newDn, newObject, sam));
            }
            catch (DirectoryOperationException dex) when (
                dex.Response?.ResultCode == ResultCode.EntryAlreadyExists ||
                (dex.Message?.IndexOf("ENTRY_EXISTS", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
            {
                _logger.LogInformation("AD {Class} create hit an existing entry at {Dn} — linking (not creating).", objectClass, newDn);
                return ProvisionResult.LinkedExisting(newDn);
            }
            return ProvisionResult.Success(newDn);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD create of a {Class} failed (tenant={TenantId})", newObject.ObjectClass, _tenantId);
            return ProvisionResult.Failed(ex.Message);
        }
    }

    /// <summary>The RDN for a class: <c>OU=</c> for an organizational unit, <c>CN=</c> for everything else.</summary>
    /// <summary>
    /// The leaf RDN and the parent of a DN, split at the first unescaped comma; a backslash escapes the character
    /// after it (RFC 4514), so a comma inside a name stays inside the RDN. Null when there is no "name=value" leaf
    /// or no parent.
    /// </summary>
    public static (string Rdn, string Parent)? SplitLeafRdn(string dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;
        for (var i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\') { i++; continue; }
            if (dn[i] != ',') continue;
            var rdn = dn[..i].Trim();
            var parent = dn[(i + 1)..].Trim();
            return rdn.IndexOf('=') > 0 && parent.Length > 0 ? (rdn, parent) : null;
        }
        return null;
    }

    public static string BuildRdn(string objectClass, string name) =>
        (string.Equals(objectClass, "organizationalunit", StringComparison.OrdinalIgnoreCase) ? "OU=" : "CN=") + EscapeDnComponent(name);

    /// <summary>
    /// The LDAP add for a non-user class: the objectClass chain and the attributes the directory accepts on
    /// an add, read from the ConnectorObject. One builder for the sync upsert's group create and the agent's
    /// console creates. Pure (no connection), so it is pinned without a DC.
    /// </summary>
    public static AddRequest BuildAddRequest(string objectClass, string dn, ConnectorObject obj, string? sam)
    {
        switch ((objectClass ?? "").Trim().ToLowerInvariant())
        {
            case "group":
            {
                var add = new AddRequest(dn, new DirectoryAttribute("objectClass", new[] { "top", "group" }));
                add.Attributes.Add(new DirectoryAttribute("sAMAccountName", sam ?? throw new ArgumentNullException(nameof(sam))));
                AppendIfPresent(add, obj, "description");
                AppendIfPresent(add, obj, "displayName");
                AppendIfPresent(add, obj, "groupType");
                AppendIfPresent(add, obj, "mail");
                // OWNER-PICKER-01: the owner a create names travels as managedBy (the owner's distinguished name), the
                // same attribute AssignOwnerAsync writes on an existing group.
                AppendIfPresent(add, obj, "managedBy");
                // Members on create — same full-set semantics, expressed as an initial
                // multi-valued add of the 'member' attribute.
                AppendMembersOnCreate(add, obj);
                return add;
            }
            case "organizationalunit":
            {
                var add = new AddRequest(dn, new DirectoryAttribute("objectClass", new[] { "top", "organizationalUnit" }));
                AppendIfPresent(add, obj, "description");
                return add;
            }
            case "computer":
            {
                var add = new AddRequest(dn, new DirectoryAttribute("objectClass", new[] { "top", "person", "organizationalPerson", "user", "computer" }));
                add.Attributes.Add(new DirectoryAttribute("sAMAccountName", sam ?? throw new ArgumentNullException(nameof(sam))));
                add.Attributes.Add(new DirectoryAttribute("userAccountControl", (ADS_UF_WORKSTATION_TRUST_ACCOUNT | ADS_UF_PASSWD_NOTREQD).ToString()));
                AppendIfPresent(add, obj, "description");
                AppendIfPresent(add, obj, "displayName");
                return add;
            }
            case "contact":
            {
                var add = new AddRequest(dn, new DirectoryAttribute("objectClass", new[] { "top", "person", "organizationalPerson", "contact" }));
                AppendIfPresent(add, obj, "displayName");
                AppendIfPresent(add, obj, "givenName");
                AppendIfPresent(add, obj, "sn", "familyName");
                AppendIfPresent(add, obj, "mail", "email");
                AppendIfPresent(add, obj, "description");
                AppendIfPresent(add, obj, "telephoneNumber", "phoneNumber");
                return add;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(objectClass), objectClass, "group, organizationalUnit, computer and contact only");
        }
    }

    // ─── Phase 7 person-aware step methods ──────────────────────────────────
    //
    // AD doesn't have an IC-shaped "Person" concept (User and Person are the
    // same thing here), so MatchPerson / CreatePerson stay as NotSupported —
    // the contract default already throws. We DO implement the two relational
    // ones because they're standard LDAP attribute writes:
    //   * `manager`   on a user, value = DN of the manager
    //   * `managedBy` on a group, value = DN of the owner

    public async Task<SinkWriteResult> AssignManagerAsync(string objectExternalId, string managerExternalId, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var targetDn = ResolveToDn(conn, objectExternalId);
            if (targetDn is null) return SinkWriteResult.Fail($"User '{objectExternalId}' not found in AD.");
            var managerDn = ResolveToDn(conn, managerExternalId);
            if (managerDn is null) return SinkWriteResult.Fail($"Manager '{managerExternalId}' not found in AD.");

            var mod = new DirectoryAttributeModification
            {
                Name = "manager",
                Operation = DirectoryAttributeOperation.Replace
            };
            mod.Add(managerDn);
            conn.SendRequest(new ModifyRequest(targetDn, mod));
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD AssignManager failed (tenant={TenantId}, target={Target})", _tenantId, objectExternalId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    public async Task<SinkWriteResult> AssignGroupOwnerAsync(string groupExternalId, string ownerExternalId, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var groupDn = ResolveToDn(conn, groupExternalId);
            if (groupDn is null) return SinkWriteResult.Fail($"Group '{groupExternalId}' not found in AD.");
            var ownerDn = ResolveToDn(conn, ownerExternalId);
            if (ownerDn is null) return SinkWriteResult.Fail($"Owner '{ownerExternalId}' not found in AD.");

            var mod = new DirectoryAttributeModification
            {
                Name = "managedBy",
                Operation = DirectoryAttributeOperation.Replace
            };
            mod.Add(ownerDn);
            conn.SendRequest(new ModifyRequest(groupDn, mod));
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD AssignGroupOwner failed (tenant={TenantId}, group={Group})", _tenantId, groupExternalId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    // ─── Agent-write step methods (IC "ApplyObjectWrite" routed through Conduit) ──
    //
    // IdentityCenter enqueues a single, GUID-addressed AD write; the poller hands
    // it to AdAgentWriteExecutor which does ALL allow-listing/validation, then
    // calls exactly one of these. The objectGuid is ALWAYS re-resolved here, on
    // THIS connection — the client-supplied dnHint is never trusted as a write
    // target. Each method binds, re-resolves, and operates; the connection lives
    // only for the duration of the call.

    /// <summary>
    /// Re-resolve a target by objectGUID on this connection and report its actual
    /// AD object class set, distinguishedName, sAMAccountName, name, and objectSid.
    /// The executor validates class + privileged-group identity against THIS read,
    /// never against the payload. Returns null if the GUID resolves to nothing. Throws when the directory
    /// cannot be read: that says nothing about the object.
    /// </summary>
    public async Task<AdResolvedObject?> ResolveByGuidAsync(string objectGuid, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(objectGuid, out _)) return null;
        var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
            ?? throw new InvalidOperationException("Tenant not found.");
        var creds = await ReadCredsAsync()
            ?? throw new InvalidOperationException("No 'ldap' credential.");
        using var conn = Bind(tenant.Domain, creds, out _);
        return ResolveByGuid(conn, objectGuid);
    }

    /// <summary>
    /// DYNAMIC-GROUPS-01 (UC034): a bound connection for a read-only reader that lives beside the sink (the dynamic
    /// group evaluator), so that reader carries no fourth copy of the tenant, credential and bind path. The caller
    /// disposes it.
    /// </summary>
    public async Task<LdapConnection> OpenConnectionAsync()
    {
        var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
            ?? throw new InvalidOperationException("Tenant not found.");
        var creds = await ReadCredsAsync()
            ?? throw new InvalidOperationException("No 'ldap' credential.");
        return Bind(tenant.Domain, creds, out _);
    }

    /// <summary>
    /// UC041: the connection's stored directory sign-in, for the one caller that needs it outside LDAP: the Group
    /// Policy file read, which signs in to the domain's policies share as this account when the service's own
    /// identity is refused there. Null when the connection stores none. Never logged, never put in a result.
    /// </summary>
    public async Task<AdLogonCredential?> ReadLogonCredentialAsync()
    {
        var creds = await ReadCredsAsync();
        return creds is null ? null : new AdLogonCredential(creds.Username, creds.Password);
    }

    /// <summary>
    /// Post-create read-back: read the objectGUID of a freshly-created object by its DN. Returns null
    /// on any failure — a failed read-back must NOT fail the create (the account already exists; the
    /// caller reports a degraded result and IC reconciles on the next sync). Never throws.
    /// </summary>
    public async Task<Guid?> ReadObjectGuidByDnAsync(string distinguishedName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(distinguishedName)) return null;
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId);
            if (tenant is null) return null;
            var creds = await ReadCredsAsync();
            if (creds is null) return null;
            using var conn = Bind(tenant.Domain, creds, out _);

            var req = new SearchRequest(
                distinguishedName: distinguishedName,
                ldapFilter: "(objectClass=*)",
                searchScope: SearchScope.Base,
                attributeList: new[] { "objectGUID" });
            var resp = (SearchResponse)conn.SendRequest(req);
            if (resp.Entries.Count == 0) return null;
            var e = resp.Entries[0];
            if (!e.Attributes.Contains("objectGUID")) return null;
            var raw = e.Attributes["objectGUID"].GetValues(typeof(byte[]));
            if (raw.Length > 0 && raw[0] is byte[] b && b.Length == 16) return new Guid(b);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD objectGUID read-back failed for {Dn} (tenant={TenantId}) — degraded.", distinguishedName, _tenantId);
            return null;
        }
    }

    /// <summary>
    /// UC014-D08: the current values of caller-validated attributes on the GUID-resolved object, read just
    /// before a write so the write can report what it replaced (Undo puts it back). First value as text; an
    /// absent attribute is null. Returns null when the read itself fails: the caller still writes, and the
    /// prior values are simply not reported. Never throws.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string?>?> ReadAttributesByGuidAsync(
        string objectGuid, IReadOnlyCollection<string> attributeNames, CancellationToken cancellationToken)
    {
        if (attributeNames.Count == 0) return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId);
            if (tenant is null) return null;
            var creds = await ReadCredsAsync();
            if (creds is null) return null;
            using var conn = Bind(tenant.Domain, creds, out _);
            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return null;

            var req = new SearchRequest(target.DistinguishedName, "(objectClass=*)", SearchScope.Base, attributeNames.ToArray());
            var resp = (SearchResponse)conn.SendRequest(req);
            if (resp.Entries.Count == 0) return null;
            var entry = resp.Entries[0];
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in attributeNames)
            {
                var key = entry.Attributes.AttributeNames.Cast<string>()
                    .FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
                var raw = key is null ? Array.Empty<object>() : entry.Attributes[key].GetValues(typeof(string));
                values[name] = raw.Length > 0 ? raw[0] as string : null;
            }
            return values;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD prior-value read failed (tenant={TenantId}) — the write proceeds without them.", _tenantId);
            return null;
        }
    }

    /// <summary>
    /// Replace a single, caller-validated attribute on the GUID-resolved object.
    /// A null/empty value clears the attribute (Replace with no values = remove).
    /// The attribute name MUST already be allow-listed by the executor — this
    /// method does NOT re-check the name (it has no policy context), it only
    /// re-resolves the write target by GUID.
    /// </summary>
    public async Task<SinkWriteResult> SetAttributeByGuidAsync(string objectGuid, string attributeName, string? value, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(attributeName))
                return SinkWriteResult.Fail("Attribute name is required.");
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return SinkWriteResult.Fail($"objectGUID '{objectGuid}' resolved to no AD object.");

            var mod = new DirectoryAttributeModification
            {
                Name = attributeName,
                Operation = DirectoryAttributeOperation.Replace
            };
            // Replace with no values = clear/remove the attribute.
            if (!string.IsNullOrEmpty(value)) mod.Add(value);
            conn.SendRequest(new ModifyRequest(target.DistinguishedName, mod));
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD SetAttributeByGuid failed (tenant={TenantId}, attr={Attr})", _tenantId, attributeName);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    /// <summary>Enable or disable the GUID-resolved account (userAccountControl bit).</summary>
    public async Task<SinkWriteResult> SetEnabledByGuidAsync(string objectGuid, bool enabled, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return SinkWriteResult.Fail($"objectGUID '{objectGuid}' resolved to no AD object.");

            // set:true => raise the ACCOUNTDISABLE bit (disable). enabled => clear it.
            SetUacFlag(conn, target.DistinguishedName, ADS_UF_ACCOUNTDISABLE, set: !enabled);
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD SetEnabledByGuid failed (tenant={TenantId})", _tenantId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// PASSWORD-FLAG-01 (IdentityCenter UC017-S16): set or clear DONT_EXPIRE_PASSWD on the account the GUID
    /// resolves to, the same bit flip <see cref="SetEnabledByGuidAsync"/> does for ACCOUNTDISABLE. The caller
    /// (the agent-write executor) has already checked the class; this re-resolves the GUID and writes nothing else.
    /// </summary>
    public async Task<SinkWriteResult> SetPasswordNeverExpiresByGuidAsync(string objectGuid, bool neverExpires, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return SinkWriteResult.Fail($"objectGUID '{objectGuid}' resolved to no AD object.");

            SetUacFlag(conn, target.DistinguishedName, ADS_UF_DONT_EXPIRE_PASSWD, set: neverExpires);
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD SetPasswordNeverExpiresByGuid failed (tenant={TenantId})", _tenantId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// DELTA add of one member to one group, both re-resolved by GUID on this
    /// connection. Uses ModifyRequest with DirectoryAttributeOperation.Add on
    /// 'member' — never the full-replace ReplaceMembers path (which would wipe
    /// the group). Idempotent: an already-present member returns Skipped.
    /// </summary>
    public async Task<SinkWriteResult> AddGroupMemberAsync(string groupObjectGuid, string memberObjectGuid, CancellationToken cancellationToken)
        => await ModifyMembershipByGuidAsync(groupObjectGuid, memberObjectGuid, DirectoryAttributeOperation.Add, cancellationToken);

    /// <summary>
    /// DELTA remove of one member from one group, both re-resolved by GUID on this
    /// connection. Uses ModifyRequest with DirectoryAttributeOperation.Delete on
    /// 'member'. Idempotent: a member that is not present returns Skipped.
    /// </summary>
    public async Task<SinkWriteResult> RemoveGroupMemberAsync(string groupObjectGuid, string memberObjectGuid, CancellationToken cancellationToken)
        => await ModifyMembershipByGuidAsync(groupObjectGuid, memberObjectGuid, DirectoryAttributeOperation.Delete, cancellationToken);

    /// <summary>
    /// ATTRIBUTE-VALUES-01: add or remove ONE value of a multi-valued attribute on the GUID-resolved object, as a
    /// delta (never a replace, which would drop the values the caller did not list). An add of a value the object
    /// holds and a removal of one it does not are Skipped. An add is refused once the attribute holds
    /// <paramref name="maxValues"/> values. The caller has checked the attribute and its right to write it.
    /// </summary>
    public async Task<SinkWriteResult> ModifyAttributeValueByGuidAsync(string objectGuid, string attribute, string value, bool add, int maxValues, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return SinkWriteResult.Fail($"objectGUID '{objectGuid}' resolved to no AD object.");

            if (add)
            {
                var read = (SearchResponse)conn.SendRequest(new SearchRequest(target.DistinguishedName, "(objectClass=*)", SearchScope.Base, attribute));
                if (read.Entries.Count == 0) return SinkWriteResult.Fail("the attribute could not be read, so nothing was added.");
                var key = read.Entries[0].Attributes.AttributeNames.Cast<string>().FirstOrDefault(k => k.StartsWith(attribute, StringComparison.OrdinalIgnoreCase));
                if (key is not null && read.Entries[0].Attributes[key].Count >= maxValues)
                    return SinkWriteResult.Fail($"the attribute already holds {maxValues} values.");
            }

            var mod = new DirectoryAttributeModification { Name = attribute, Operation = add ? DirectoryAttributeOperation.Add : DirectoryAttributeOperation.Delete };
            mod.Add(value);
            try
            {
                conn.SendRequest(new ModifyRequest(target.DistinguishedName, mod));
                return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
            }
            catch (DirectoryOperationException dex) when (add && dex.Response is { ResultCode: ResultCode.AttributeOrValueExists })
            {
                return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
            }
            catch (DirectoryOperationException dex) when (!add && dex.Response is { ResultCode: ResultCode.NoSuchAttribute })
            {
                return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD attribute value {Op} failed (tenant={TenantId})", add ? "add" : "remove", _tenantId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    /// <summary>The forest's global catalog listens beside the directory: 3269 over TLS, 3268 otherwise.</summary>
    public static int GlobalCatalogPort(int directoryPort) => directoryPort == 636 ? 3269 : 3268;

    /// <summary>
    /// ADDRESS-LIST-WRITE-01: why an address is not free in the rest of the forest, or null when it is. One domain in
    /// the forest: nothing more to ask. More: the global catalog on the connection's own server is searched from the
    /// forest's root for the address on any other object (address list, mail, sign-in name). Unreadable refuses.
    /// </summary>
    private string? AddressHeldElsewhereInTheForest(LdapConnection conn, string? domain, AdCredentials creds, string escapedAddress, string targetDn)
    {
        const string unreadable = "the forest could not be searched for the address, so it was not added.";
        int domains;
        try
        {
            var root = (SearchResponse)conn.SendRequest(new SearchRequest(null, "(objectClass=*)", SearchScope.Base, "configurationNamingContext"));
            var configuration = root.Entries.Count > 0 && root.Entries[0].Attributes.Contains("configurationNamingContext")
                ? root.Entries[0].Attributes["configurationNamingContext"][0]?.ToString() : null;
            if (string.IsNullOrWhiteSpace(configuration)) return unreadable;
            // A crossRef with the domain flag (2) is one domain of the forest.
            var partitions = (SearchResponse)conn.SendRequest(new SearchRequest(string.Concat("CN=Partitions,", configuration),
                "(&(objectClass=crossRef)(systemFlags:1.2.840.113556.1.4.803:=2))", SearchScope.OneLevel, new[] { "nCName" }));
            domains = partitions.Entries.Count;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD forest domain count failed (tenant={TenantId}); the add is refused.", _tenantId);
            return unreadable;
        }
        if (domains == 1) return null;
        if (domains < 1) return unreadable;

        try
        {
            var (host, port) = ParseHostPort(domain);
            using var catalog = AdLdapBinder.Bind(
                new AdBindOptions(host, GlobalCatalogPort(port), creds.Username, creds.Password, creds.AllowUntrustedCertificate, creds.ExpectedServerCertificateThumbprint),
                _logger, _tenantId.ToString(), out _);
            var held = (SearchResponse)catalog.SendRequest(new SearchRequest(string.Empty,
                $"(|(proxyAddresses=smtp:{escapedAddress})(mail={escapedAddress})(userPrincipalName={escapedAddress}))", SearchScope.Subtree, new[] { "distinguishedName" }));
            foreach (SearchResultEntry other in held.Entries)
                if (!string.Equals(other.DistinguishedName, targetDn, StringComparison.OrdinalIgnoreCase))
                    return "the address already belongs to an object in another domain of this forest.";
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD global catalog search failed (tenant={TenantId}); the add is refused.", _tenantId);
            return unreadable;
        }
    }

    /// <summary>
    /// ATTRIBUTE-EDITOR-01: every attribute the GUID-resolved object carries, read at this moment ("*": what is set
    /// and not worked out by the directory). Text as text, bytes as bytes (<see cref="AdAttributeValues"/>); a ranged
    /// answer (a group's first 1,500 members) is filed under the attribute's own name. Null when the object or the
    /// read fails. Read only. Never throws.
    /// </summary>
    public async Task<(string DistinguishedName, IReadOnlyDictionary<string, object?> Attributes)?> ReadAllAttributesByGuidAsync(string objectGuid, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId);
            if (tenant is null) return null;
            var creds = await ReadCredsAsync();
            if (creds is null) return null;
            using var conn = Bind(tenant.Domain, creds, out _);
            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return null;

            var resp = (SearchResponse)conn.SendRequest(new SearchRequest(target.DistinguishedName, "(objectClass=*)", SearchScope.Base, "*"));
            if (resp.Entries.Count == 0) return null;
            var entry = resp.Entries[0];
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in entry.Attributes.AttributeNames)
            {
                var semicolon = key.IndexOf(';');
                var name = semicolon > 0 ? key[..semicolon] : key;
                if (values.ContainsKey(name)) continue;
                try { values[name] = AdAttributeValues.FromDirectoryAttribute(entry.Attributes[key]); }
                catch (Exception) { values[name] = entry.Attributes[key].GetValues(typeof(byte[])).Cast<object?>().ToArray(); }   // not text after all
            }
            return (target.DistinguishedName, values);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD read of an object's attributes failed (tenant={TenantId}).", _tenantId);
            return null;
        }
    }

    /// <summary>
    /// ADDRESS-LIST-WRITE-01: add, remove or make primary ONE e-mail address on the GUID-resolved object's address
    /// list (proxyAddresses). The list is read from the directory here and the change worked out from it
    /// (<see cref="AddressListChange.Apply"/>), so an address added in another tool a moment ago is kept. A change the
    /// list already shows is Skipped. What is sent is the difference, never the whole list: the values that go are
    /// deleted and the values that come are added in one request, so the directory refuses the change when the list
    /// moved after it was read, and an address another tool adds in that moment is not dropped. An add first searches the domain for the address on another object (its address
    /// list, its mail or its sign-in name) and refuses when one holds it, or when that search cannot be made: two
    /// objects with one address misroute mail and stop the cloud directory from taking either. The search is the
    /// domain this connection binds to, not the forest. Returns the list as the directory now holds it. The caller
    /// has checked the address's shape and its right to write it.
    /// </summary>
    public async Task<(SinkWriteResult Result, IReadOnlyList<string>? NewList)> ModifyAddressListByGuidAsync(
        string objectGuid, string address, AddressListChangeKind kind, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return (SinkWriteResult.Fail($"objectGUID '{objectGuid}' resolved to no AD object."), null);

            var read = (SearchResponse)conn.SendRequest(new SearchRequest(target.DistinguishedName, "(objectClass=*)", SearchScope.Base, AddressListChange.Attribute));
            if (read.Entries.Count == 0) return (SinkWriteResult.Fail("the object's address list could not be read, so it was not changed."), null);
            var entry = read.Entries[0];
            var key = entry.Attributes.AttributeNames.Cast<string>()
                .FirstOrDefault(k => string.Equals(k, AddressListChange.Attribute, StringComparison.OrdinalIgnoreCase));
            var current = key is null
                ? Array.Empty<string>()
                : entry.Attributes[key].GetValues(typeof(string)).OfType<string>().ToArray();

            var outcome = AddressListChange.Apply(current, kind, address);
            if (outcome.Refusal is not null) return (SinkWriteResult.Fail(outcome.Refusal), null);
            if (!outcome.Changed) return (SinkWriteResult.Ok(SinkWriteOutcome.Skipped), current);

            if (kind == AddressListChangeKind.Add)
            {
                var searchBase = QueryRootDseDefaultNamingContext(conn);
                if (string.IsNullOrWhiteSpace(searchBase))
                    return (SinkWriteResult.Fail("the directory could not be searched for the address, so it was not added."), null);
                SearchResponse held;
                try
                {
                    var a = EscapeFilter(address);
                    held = (SearchResponse)conn.SendRequest(new SearchRequest(searchBase,
                        $"(|(proxyAddresses=smtp:{a})(mail={a})(userPrincipalName={a})(targetAddress=smtp:{a}))", SearchScope.Subtree, new[] { "distinguishedName" }));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "AD address search failed (tenant={TenantId}); the add is refused.", _tenantId);
                    return (SinkWriteResult.Fail("the directory could not be searched for the address, so it was not added."), null);
                }
                foreach (SearchResultEntry other in held.Entries)
                    if (!string.Equals(other.DistinguishedName, target.DistinguishedName, StringComparison.OrdinalIgnoreCase))
                        return (SinkWriteResult.Fail("the address already belongs to another object in this domain."), null);

                // The rest of the forest (Jacob 2026-12-22: "do a duplicate check, for sure"). A forest of one
                // domain was searched whole above. With more domains the forest's global catalog is asked; when
                // the number of domains or the catalog cannot be read the add is refused, never assumed free.
                var forest = AddressHeldElsewhereInTheForest(conn, tenant.Domain, creds, EscapeFilter(address), target.DistinguishedName);
                if (forest is not null) return (SinkWriteResult.Fail(forest), null);
            }

            // The difference, compared exactly: "SMTP:a" becoming "smtp:a" is one value deleted and one added.
            var goes = current.Where(v => !outcome.NewList!.Contains(v.Trim(), StringComparer.Ordinal)).ToArray();
            var comes = outcome.NewList!.Where(v => !current.Any(c => string.Equals(c.Trim(), v, StringComparison.Ordinal))).ToArray();
            var mods = new List<DirectoryAttributeModification>();
            if (goes.Length > 0)
            {
                var delete = new DirectoryAttributeModification { Name = AddressListChange.Attribute, Operation = DirectoryAttributeOperation.Delete };
                foreach (var value in goes) delete.Add(value);
                mods.Add(delete);
            }
            if (comes.Length > 0)
            {
                var add = new DirectoryAttributeModification { Name = AddressListChange.Attribute, Operation = DirectoryAttributeOperation.Add };
                foreach (var value in comes) add.Add(value);
                mods.Add(add);
            }
            try
            {
                conn.SendRequest(new ModifyRequest(target.DistinguishedName, mods.ToArray()));
            }
            catch (DirectoryOperationException dex) when (dex.Response is { ResultCode: ResultCode.AttributeOrValueExists or ResultCode.NoSuchAttribute })
            {
                return (SinkWriteResult.Fail("the address list changed in the directory while this change was being made. Try again."), null);
            }
            return (SinkWriteResult.Ok(SinkWriteOutcome.Updated), outcome.NewList);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD address list {Kind} failed (tenant={TenantId})", kind, _tenantId);
            return (SinkWriteResult.Fail(ex.Message), null);
        }
    }

    /// <summary>
    /// SPN-WRITE-01: add or remove ONE service principal name on the GUID-resolved object, as a delta on the
    /// multi-valued attribute (never a replace, which would drop the names the caller did not list). Idempotent: an
    /// add of a name the object already holds and a removal of one it does not are Skipped.
    /// An add first searches the domain for the name on another object and refuses when one holds it, or when that
    /// search cannot be made: two accounts with one name break Kerberos for the service, and the directory does not
    /// refuse the duplicate for an administrator. The search is the domain this connection binds to, not the forest.
    /// The caller has validated the name's shape and its right to write it.
    /// </summary>
    public async Task<SinkWriteResult> ModifyServicePrincipalNameByGuidAsync(string objectGuid, string servicePrincipalName, bool add, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return SinkWriteResult.Fail($"objectGUID '{objectGuid}' resolved to no AD object.");

            if (add)
            {
                // The whole domain or nothing (security review 2026-12-10): a configured scope base would search
                // less than the domain and call the name free.
                var searchBase = QueryRootDseDefaultNamingContext(conn);
                if (string.IsNullOrWhiteSpace(searchBase))
                    return SinkWriteResult.Fail("the directory could not be searched for the name, so it was not added.");
                SearchResponse held;
                try
                {
                    // A name whose host is a domain controller is never given to another account: the controller
                    // answers for every service class on its host through the directory's own aliases, and a name
                    // on another account would take those tickets. Matched on the controller's DNS name and account
                    // name (SERVER_TRUST_ACCOUNT or PARTIAL_SECRETS_ACCOUNT).
                    var host = ServicePrincipalNameHost(servicePrincipalName);
                    var shortHost = host.Split('.')[0];
                    var controllers = (SearchResponse)conn.SendRequest(new SearchRequest(searchBase,
                        $"(&(objectCategory=computer)(|(dNSHostName={EscapeFilter(host)})(sAMAccountName={EscapeFilter(shortHost)}$))(|(userAccountControl:1.2.840.113556.1.4.803:=8192)(userAccountControl:1.2.840.113556.1.4.803:=67108864)))",
                        SearchScope.Subtree, new[] { "distinguishedName" }));
                    foreach (SearchResultEntry entry in controllers.Entries)
                        if (!string.Equals(entry.DistinguishedName, target.DistinguishedName, StringComparison.OrdinalIgnoreCase))
                            return SinkWriteResult.Fail("the host in the name is a domain controller.");

                    held = (SearchResponse)conn.SendRequest(new SearchRequest(searchBase,
                        $"(servicePrincipalName={EscapeFilter(servicePrincipalName)})", SearchScope.Subtree, new[] { "distinguishedName" }));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "AD service principal name search failed (tenant={TenantId}); the add is refused.", _tenantId);
                    return SinkWriteResult.Fail("the directory could not be searched for the name, so it was not added.");
                }
                foreach (SearchResultEntry entry in held.Entries)
                    if (!string.Equals(entry.DistinguishedName, target.DistinguishedName, StringComparison.OrdinalIgnoreCase))
                        return SinkWriteResult.Fail("the name is already registered on another object in this domain.");
            }

            var mod = new DirectoryAttributeModification
            {
                Name = "servicePrincipalName",
                Operation = add ? DirectoryAttributeOperation.Add : DirectoryAttributeOperation.Delete
            };
            mod.Add(servicePrincipalName);
            try
            {
                conn.SendRequest(new ModifyRequest(target.DistinguishedName, mod));
                return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
            }
            catch (DirectoryOperationException dex) when (add && dex.Response is { ResultCode: ResultCode.AttributeOrValueExists })
            {
                return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
            }
            catch (DirectoryOperationException dex) when (!add && dex.Response is { ResultCode: ResultCode.NoSuchAttribute })
            {
                return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD service principal name {Op} failed (tenant={TenantId})", add ? "add" : "remove", _tenantId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    /// <summary>The host of a service principal name: the part after the class, without a port. "MSSQLSvc/sql01.example.test:1433" gives "sql01.example.test".</summary>
    public static string ServicePrincipalNameHost(string servicePrincipalName)
    {
        var parts = (servicePrincipalName ?? string.Empty).Split('/');
        var host = parts.Length > 1 ? parts[1] : string.Empty;
        var colon = host.IndexOf(':');
        return colon >= 0 ? host[..colon] : host;
    }

    /// <summary>
    /// SPN-WRITE-01 (security review 2026-12-10): why an account must not be given or lose a service principal name
    /// from a console, beyond the protected-account guard; false with no reason when none applies. True, with the
    /// reason, for: an account trusted for delegation or with constrained delegation set (a new name changes what it
    /// can be delegated to); an inter-domain trust account; a managed service account (the directory writes its
    /// names); a member, directly or through nesting, of a privileged group, read from the account's own token groups
    /// so an account added to one within the hour (before the directory stamps adminCount) is caught. Unreadable
    /// refuses.
    /// </summary>
    public async Task<(bool Guarded, string Reason)> IsServicePrincipalNameGuardedAsync(string objectGuid, IReadOnlyCollection<uint> privilegedRids, CancellationToken cancellationToken)
    {
        try
        {
            if (!Guid.TryParse(objectGuid, out var g)) return (true, "objectGuid is not a GUID.");
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var resp = (SearchResponse)conn.SendRequest(new SearchRequest($"<GUID={g}>", "(objectClass=*)", SearchScope.Base,
                new[] { "userAccountControl", "msDS-AllowedToDelegateTo", "objectClass", "tokenGroups" }));
            if (resp.Entries.Count == 0) return (true, "target not found.");
            var e = resp.Entries[0];

            if (e.Attributes.Contains("objectClass"))
                foreach (var cls in e.Attributes["objectClass"].GetValues(typeof(string)))
                    if (cls is string c && (c.Equals("msDS-GroupManagedServiceAccount", StringComparison.OrdinalIgnoreCase) || c.Equals("msDS-ManagedServiceAccount", StringComparison.OrdinalIgnoreCase)))
                        return (true, "the account is a managed service account; the directory writes its names.");

            if (!e.Attributes.Contains("userAccountControl") || !int.TryParse(e.Attributes["userAccountControl"][0]?.ToString(), out var uac))
                return (true, "the account's flags could not be read.");
            const int TrustedForDelegation = 0x80000, TrustedToAuthForDelegation = 0x1000000, InterdomainTrust = 0x0800;
            if ((uac & (TrustedForDelegation | TrustedToAuthForDelegation)) != 0 || e.Attributes.Contains("msDS-AllowedToDelegateTo"))
                return (true, "the account is trusted for delegation.");
            if ((uac & InterdomainTrust) != 0)
                return (true, "the account is a trust account.");

            if (!e.Attributes.Contains("tokenGroups"))
                return (true, "the account's group membership could not be read.");
            foreach (var raw in e.Attributes["tokenGroups"].GetValues(typeof(byte[])))
            {
                if (raw is not byte[] sid || sid.Length < 12) continue;
                var rid = BitConverter.ToUInt32(sid, sid.Length - 4);
                if (privilegedRids.Contains(rid))
                    return (true, $"the account is a member of a privileged group (well-known RID {rid}).");
            }
            return (false, string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD service principal name guard read failed (tenant={TenantId}); the change is refused.", _tenantId);
            return (true, "the account could not be read, so the change is refused.");
        }
    }

    private async Task<SinkWriteResult> ModifyMembershipByGuidAsync(
        string groupObjectGuid, string memberObjectGuid, DirectoryAttributeOperation op, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var group = ResolveByGuid(conn, groupObjectGuid);
            if (group is null) return SinkWriteResult.Fail($"Group objectGUID '{groupObjectGuid}' resolved to no AD object.");
            var member = ResolveByGuid(conn, memberObjectGuid);
            if (member is null) return SinkWriteResult.Fail($"Member objectGUID '{memberObjectGuid}' resolved to no AD object.");

            return ModifyMember(conn, group.DistinguishedName, member.DistinguishedName, op);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD ModifyMembership ({Op}) failed (tenant={TenantId})", op, _tenantId);
            return SinkWriteResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// THE delta change of one member on one group, on an open connection (DYNAMIC-GROUPS-03): Add or Delete on
    /// 'member', never a replace. Idempotent: an Add of a present member and a Delete of an absent one are Skipped.
    /// The GUID verbs above resolve both objects and call this; the dynamic-group rebuild calls it per change on
    /// the connection it evaluated on, so the two never drift on the result codes that mean "already so".
    /// </summary>
    public static SinkWriteResult ModifyMember(LdapConnection conn, string groupDn, string memberDn, DirectoryAttributeOperation op)
    {
        var mod = new DirectoryAttributeModification { Name = "member", Operation = op };
        mod.Add(memberDn);
        try
        {
            conn.SendRequest(new ModifyRequest(groupDn, mod));
            return SinkWriteResult.Ok(SinkWriteOutcome.Updated);
        }
        // Idempotency: Add of an existing member / Delete of an absent member.
        catch (DirectoryOperationException dex) when (
            dex.Response is { ResultCode: ResultCode.EntryAlreadyExists or ResultCode.AttributeOrValueExists }
            && op == DirectoryAttributeOperation.Add)
        {
            return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
        }
        catch (DirectoryOperationException dex) when (
            dex.Response is { ResultCode: ResultCode.NoSuchAttribute }
            && op == DirectoryAttributeOperation.Delete)
        {
            return SinkWriteResult.Ok(SinkWriteOutcome.Skipped);
        }
        catch (DirectoryOperationException dex)
        {
            return SinkWriteResult.Fail(dex.Message);
        }
    }

    /// <summary>
    /// Single subtree search by objectGUID returning the attributes the executor
    /// needs to validate class + privileged-group identity. Filter is built from
    /// the GUID's binary form only — no client string is interpolated.
    /// </summary>
    private static AdResolvedObject? ResolveByGuid(LdapConnection conn, string objectGuid) => ResolveByGuid(conn.SendRequest, objectGuid);

    /// <summary>
    /// DELETE-PROOF-01: null means the directory answered that it has no such object, and nothing else. A timeout, a
    /// lost connection or a refused read throws: IdentityCenter reads "resolved to no AD object" as an object that is gone.
    /// </summary>
    public static AdResolvedObject? ResolveByGuid(Func<DirectoryRequest, DirectoryResponse> send, string objectGuid)
    {
        if (!Guid.TryParse(objectGuid, out var g)) return null;
        // Bind directly on AD's extended GUID DN with Base scope. An empty-base
        // Subtree search throws NO_OBJECT against AD (the RootDSE is not a search
        // root), so the GUID-DN form is both correct and a single round trip.
        // The DN is built from the parsed GUID only — no client string interpolated.
        var req = new SearchRequest(
            distinguishedName: $"<GUID={g}>",
            ldapFilter: "(objectClass=*)",
            searchScope: SearchScope.Base,
            attributeList: new[] { "distinguishedName", "objectClass", "sAMAccountName", "name", "objectSid" });
        SearchResponse resp;
        try { resp = (SearchResponse)send(req); }
        catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.NoSuchObject) { return null; }
        if (resp.Entries.Count == 0) return null;
        var e = resp.Entries[0];

        var classes = new List<string>();
        if (e.Attributes.Contains("objectClass"))
            foreach (var v in e.Attributes["objectClass"].GetValues(typeof(string)))
                if (v is string s) classes.Add(s);

        string? sam = e.Attributes.Contains("sAMAccountName") ? e.Attributes["sAMAccountName"][0]?.ToString() : null;
        string? name = e.Attributes.Contains("name") ? e.Attributes["name"][0]?.ToString() : null;

        byte[]? sid = null;
        if (e.Attributes.Contains("objectSid"))
        {
            var raw = e.Attributes["objectSid"].GetValues(typeof(byte[]));
            if (raw.Length > 0 && raw[0] is byte[] b) sid = b;
        }

        return new AdResolvedObject(e.DistinguishedName, classes, sam, name, sid);
    }

    // ─── Phase 5 provisioning step methods ──────────────────────────────────
    //
    // CreateAsync — explicit create path (vs. UpsertAsync's create-or-update).
    // MoveAsync   — ModifyDNRequest to relocate the object under a new parent.
    // ResetPasswordAsync — unicodePwd write; requires LDAPS.

    /// <summary>
    /// Create pre-flight (UC008-D04(a)/D07) in ONE bind: reports whether the channel can carry a
    /// password write, and searches the domain for an existing user by sAMAccountName or
    /// userPrincipalName (sAM match preferred). Throws on bind/search failure so the caller fails
    /// CLOSED — nothing is created when the directory cannot be asked. Reads only.
    /// </summary>
    public async Task<AdCreatePrecheck> PrecheckCreateAsync(string sam, string? upn, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sam))
            throw new ArgumentException("sAMAccountName is required.", nameof(sam));
        var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
            ?? throw new InvalidOperationException($"Tenant {_tenantId} not found.");
        var creds = await ReadCredsAsync()
            ?? throw new InvalidOperationException(
                $"No 'ldap' credential stored for tenant {_tenantId}. Save credentials before running.");

        using var conn = Bind(tenant.Domain, creds, out var isSecure);
        var existing = FindExistingUser(conn, sam.Trim(), string.IsNullOrWhiteSpace(upn) ? null : upn!.Trim());
        return new AdCreatePrecheck(isSecure, existing);
    }

    /// <summary>
    /// Domain-wide search for a user by sAMAccountName or UPN under RootDSE.defaultNamingContext
    /// (falling back to the configured scope base DN). The earlier (sAMAccountName=…) pre-check in
    /// CreateAsync searched with an EMPTY base DN, which AD rejects (the RootDSE is not a search root —
    /// see FindDnByGuid), so it never matched and only the ENTRY_EXISTS catch ever linked. Throws when
    /// no search base is available or the search fails.
    /// </summary>
    private AdExistingAccount? FindExistingUser(LdapConnection conn, string sam, string? upn)
    {
        var searchBase = QueryRootDseDefaultNamingContext(conn) ?? _defaultBaseDn;
        if (string.IsNullOrWhiteSpace(searchBase))
            throw new InvalidOperationException(
                "Cannot search for an existing account: RootDSE.defaultNamingContext is unreadable and no scope BaseDN is configured.");

        var byUpn = string.IsNullOrEmpty(upn) ? string.Empty : $"(userPrincipalName={EscapeFilter(upn!)})";
        var filter = $"(&(objectCategory=person)(objectClass=user)(|(sAMAccountName={EscapeFilter(sam)}){byUpn}))";
        var req = new SearchRequest(searchBase, filter, SearchScope.Subtree,
            new[] { "distinguishedName", "objectGUID", "userAccountControl", "sAMAccountName" });
        var resp = (SearchResponse)conn.SendRequest(req);
        if (resp.Entries.Count == 0) return null;

        SearchResultEntry? pick = null;
        var matchedBy = "userPrincipalName";
        foreach (SearchResultEntry e in resp.Entries)
        {
            var eSam = e.Attributes.Contains("sAMAccountName") ? e.Attributes["sAMAccountName"][0]?.ToString() : null;
            if (string.Equals(eSam, sam, StringComparison.OrdinalIgnoreCase))
            {
                pick = e;
                matchedBy = "sAMAccountName";
                break;
            }
        }
        pick ??= resp.Entries[0];

        Guid? guid = null;
        if (pick.Attributes.Contains("objectGUID"))
        {
            var raw = pick.Attributes["objectGUID"].GetValues(typeof(byte[]));
            if (raw.Length > 0 && raw[0] is byte[] b && b.Length == 16) guid = new Guid(b);
        }
        bool? enabled = null;
        if (pick.Attributes.Contains("userAccountControl")
            && int.TryParse(pick.Attributes["userAccountControl"][0]?.ToString(), out var uac))
            enabled = (uac & ADS_UF_ACCOUNTDISABLE) == 0;

        var dn = pick.Attributes.Contains("distinguishedName")
            ? pick.Attributes["distinguishedName"][0]?.ToString()
            : null;
        return new AdExistingAccount(string.IsNullOrWhiteSpace(dn) ? pick.DistinguishedName : dn!, guid, enabled, matchedBy);
    }

    public async Task<ProvisionResult> CreateAsync(ConnectorObject newObject, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException($"Tenant {_tenantId} not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException(
                    $"No 'ldap' credential stored for tenant {_tenantId}. Save credentials before running.");

            using var conn = Bind(tenant.Domain, creds, out var isSecure);

            string? sam = GetStr(newObject, "sAMAccountName") ?? GetStr(newObject, "userName") ?? GetStr(newObject, "UserName");
            if (string.IsNullOrWhiteSpace(sam))
                return ProvisionResult.Failed("Cannot create AD user without a sAMAccountName / userName mapping.");

            string? upn = GetStr(newObject, "userPrincipalName") ?? GetStr(newObject, "UserPrincipalName");

            // Create-else-LINK (correlate-first, "create if it doesn't exist, else link them"): when an
            // account with this sAMAccountName (or UPN) already exists, ATTACH the identity to it instead
            // of failing/duplicating. Return Success + Linked with the EXISTING DN so the caller records a
            // link, not a create. The account's own attributes are left as-is — this is a link, not an
            // overwrite. A failed pre-search does not block the add: AD enforces sAM uniqueness itself,
            // and the agent executor runs its own PrecheckCreateAsync first (the source of truth).
            AdExistingAccount? dupe = null;
            try
            {
                dupe = FindExistingUser(conn, sam!.Trim(), upn);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AD create pre-search failed for sAMAccountName='{Sam}' — proceeding to the add.", sam);
            }
            if (dupe is not null)
            {
                _logger.LogInformation("AD account sAMAccountName='{Sam}' already exists at {Dn} (matched by {MatchedBy}) — linking (not creating).",
                    sam, dupe.DistinguishedName, dupe.MatchedBy);
                return ProvisionResult.LinkedExisting(dupe.DistinguishedName);
            }

            var baseDn = ResolveBaseDn(conn, newObject);
            if (string.IsNullOrWhiteSpace(baseDn))
                return ProvisionResult.Failed(
                    "Cannot create AD user: no target Base DN. Supply targetOU on the request, set a scope BaseDN, " +
                    "or ensure RootDSE.defaultNamingContext is reachable on this connection.");

            var cn = GetStr(newObject, "cn") ?? GetStr(newObject, "displayName") ?? sam!;
            var newDn = $"CN={EscapeDnComponent(cn)},{baseDn}";

            // CREATE-ATTRS-01: the one user add builder (every writable attribute the request carries; disabled until a
            // password lands, the same policy as UpsertUser's create path). This path had its own nine-attribute copy,
            // so a console create carrying employeeType or an office wrote the account and dropped them.
            var add = BuildUserAddRequest(newDn, newObject, sam!, upn);

            // Optional initial password (UC008-D07). The secure-channel guard runs BEFORE the add: a
            // password request on a plaintext channel refuses the whole create rather than leave a
            // permanently disabled, password-less account behind (worse than no account).
            var password = GetStr(newObject, "password") ?? GetStr(newObject, "userPassword");
            if (!string.IsNullOrEmpty(password))
                RequireSecureForPasswordWrite(isSecure);

            // NAME-COLLISION-01. An entry already at the DN is this account only when it carries this sAMAccountName (the
            // pre-search missed it: replication lag) - then link. Otherwise it is another person with the same name (Granite
            // day 4: a second Maria Zamora was linked to the first one's account): never link it. Create under
            // "Name (sam)" instead, and fail if that name is taken by someone else too.
            var firstTry = TryAddUser(conn, add, sam!);
            if (firstTry == AddOutcome.SameAccountExists)
            {
                _logger.LogInformation("AD create hit this account at {Dn} (the pre-search missed it) — linking (not creating).", newDn);
                return ProvisionResult.LinkedExisting(newDn);
            }
            if (firstTry == AddOutcome.OtherAccountExists)
            {
                var takenDn = newDn;
                newDn = $"CN={EscapeDnComponent(CollisionCn(cn, sam!))},{baseDn}";
                add.DistinguishedName = newDn;
                _logger.LogInformation("AD name {Dn} belongs to another account — creating {Sam} as {NewDn}.", takenDn, sam, newDn);
                var secondTry = TryAddUser(conn, add, sam!);
                if (secondTry == AddOutcome.SameAccountExists)
                    return ProvisionResult.LinkedExisting(newDn);
                if (secondTry == AddOutcome.OtherAccountExists)
                    return ProvisionResult.Failed($"Cannot create {sam}: the names {takenDn} and {newDn} both belong to other accounts.");
            }

            // Password → must-change flag → enable, each reported truthfully. The account exists from
            // here on, so a refused password does not fail the create: the result says PasswordSet=false
            // and the caller may retry through ResetPasswordAsync. The value is never logged.
            var passwordSet = false;
            var accountEnabled = false;
            string? warning = null;
            if (!string.IsNullOrEmpty(password))
            {
                try
                {
                    SetPassword(conn, newDn, password!);
                    passwordSet = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "AD create succeeded but the initial password write was refused for {Dn}", newDn);
                    warning = "initial password refused: " + ex.Message;
                }

                if (passwordSet)
                {
                    if (TryGetBool(newObject, "mustChangePasswordAtLogon", out var mustChange) && mustChange)
                    {
                        // pwdLastSet=0 forces change at next logon — best-effort, as in ResetPasswordAsync.
                        var pls = new DirectoryAttributeModification { Name = "pwdLastSet", Operation = DirectoryAttributeOperation.Replace };
                        pls.Add("0");
                        try { conn.SendRequest(new ModifyRequest(newDn, pls)); }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "AD create set the password but pwdLastSet=0 write failed for {Dn}", newDn);
                            warning = "password set but must-change-at-logon could not be applied: " + ex.Message;
                        }
                    }

                    var requestedEnabled = !TryGetBool(newObject, "active", out var a) || a;
                    if (requestedEnabled)
                    {
                        try
                        {
                            accountEnabled = SetUacFlag(conn, newDn, ADS_UF_ACCOUNTDISABLE, set: false);
                            if (!accountEnabled)
                                warning = "password set but the new account could not be read back to enable it";
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "AD create set the password but the enable failed for {Dn}", newDn);
                            warning = "password set but enable failed: " + ex.Message;
                        }
                    }
                }
            }

            // Manager hint — provisioning callers often pass managerExternalId.
            var managerDn = GetStr(newObject, "manager") ?? GetStr(newObject, "managerExternalId");
            if (!string.IsNullOrEmpty(managerDn))
            {
                var resolved = ResolveToDn(conn, managerDn!);
                if (resolved is not null)
                {
                    var mod = new DirectoryAttributeModification { Name = "manager", Operation = DirectoryAttributeOperation.Replace };
                    mod.Add(resolved);
                    try { conn.SendRequest(new ModifyRequest(newDn, mod)); }
                    catch (Exception ex)
                    {
                        // Manager link is best-effort on create — log and continue. The
                        // account is created; a follow-up AssignManager call can retry.
                        _logger.LogWarning(ex, "AD create succeeded but manager link failed for {Dn}", newDn);
                        warning = JoinWarning(warning, "the manager could not be set on the new account");
                    }
                }
                else
                {
                    // Named and not found at the moment of the write: say so, a caller's note cannot.
                    warning = JoinWarning(warning, "the manager named was not found, so no manager was set");
                }
            }

            return new ProvisionResult
            {
                Outcome = ProvisionOutcome.Success,
                ExternalId = newDn,
                PasswordSet = passwordSet,
                AccountEnabled = accountEnabled,
                Warning = warning
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD CreateAsync failed for tenant {TenantId}", _tenantId);
            return ProvisionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// RENAME-01 (IdentityCenter UC040): give the object a new name in the container it is already in. The directory
    /// renames with the same operation that moves (ModifyDN), keeping the parent and changing the leading RDN; the RDN's
    /// attribute (CN, OU) is kept and the new value is escaped here, so the caller sends the plain name. Reports the DN
    /// the directory holds afterwards, read back by GUID.
    /// </summary>
    public async Task<ProvisionResult> RenameAsync(string externalId, string newName, CancellationToken cancellationToken)
    {
        try
        {
            var name = newName?.Trim();
            if (string.IsNullOrEmpty(name))
                return ProvisionResult.Failed("RenameAsync requires a non-empty new name.");

            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var sourceDn = ResolveToDn(conn, externalId);
            if (sourceDn is null) return ProvisionResult.Failed($"AD object '{externalId}' not found.");

            var leaf = SplitLeafRdn(sourceDn);
            if (leaf is null) return ProvisionResult.Failed($"Cannot parse RDN from '{sourceDn}'.");
            var (rdn, parent) = leaf.Value;
            var equals = rdn.IndexOf('=');
            if (equals <= 0) return ProvisionResult.Failed($"Cannot parse RDN from '{sourceDn}'.");
            var newRdn = string.Concat(rdn.AsSpan(0, equals + 1), EscapeDnComponent(name));

            // Idempotent: already carries the name -> success no-op, so a redelivered command never errors.
            if (string.Equals(rdn, newRdn, StringComparison.Ordinal))
                return ProvisionResult.Success(externalId: sourceDn);

            conn.SendRequest(new ModifyDNRequest(sourceDn, parent, newRdn) { DeleteOldRdn = true });

            var newDn = ResolveToDn(conn, externalId) ?? $"{newRdn},{parent}";
            return ProvisionResult.Success(externalId: newDn);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD RenameAsync failed (tenant={TenantId}, target={Target})", _tenantId, externalId);
            return ProvisionResult.Failed(ex.Message);
        }
    }

    public async Task<ProvisionResult> MoveAsync(string externalId, string newContainer, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(newContainer))
                return ProvisionResult.Failed("MoveAsync requires a non-empty newContainer (target parent DN).");

            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out _);

            var sourceDn = ResolveToDn(conn, externalId);
            if (sourceDn is null) return ProvisionResult.Failed($"AD object '{externalId}' not found.");

            // ModifyDNRequest: new RDN keeps the same CN; new parent is the supplied container.
            // The leading RDN ends at the first UNESCAPED comma: "CN=User3\,Employee,OU=..." keeps
            // "CN=User3\,Employee" whole (MOVE-RDN-01; a split at the first comma sent "CN=User3\"
            // and AD answered "The distinguished name contains invalid syntax", 2026-11-02).
            var leaf = SplitLeafRdn(sourceDn);
            if (leaf is null) return ProvisionResult.Failed($"Cannot parse RDN from '{sourceDn}'.");
            var (rdn, currentParent) = leaf.Value;

            // Idempotent: already under the requested container -> success no-op, so a re-run
            // (Mover retry, redelivered command) never errors on an already-completed move.
            if (string.Equals(currentParent, newContainer.Trim(), StringComparison.OrdinalIgnoreCase))
                return ProvisionResult.Success(externalId: sourceDn);

            var modDn = new ModifyDNRequest(sourceDn, newContainer, rdn) { DeleteOldRdn = true };
            conn.SendRequest(modDn);

            // Report the DN the directory now holds, read back by GUID on the same bind, so
            // IdentityCenter settles its catalog row from AD's answer (MOVE-SETTLE-01). The
            // composed DN is only the fallback when that read finds nothing.
            var newDn = ResolveToDn(conn, externalId) ?? $"{rdn},{newContainer}";
            return ProvisionResult.Success(externalId: newDn);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AD MoveAsync failed (tenant={TenantId}, target={Target}, newContainer={NewContainer})",
                _tenantId, externalId, newContainer);
            return ProvisionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// MOVE-SOURCE-BOUNDS-01: the objects a move must not carry: one the directory protects (adminCount is 1, which
    /// covers the privileged groups and their members) or a domain controller's account (by its account flags or its
    /// primary group).
    /// </summary>
    public const string ProtectedObjectFilter =
        "(|(adminCount=1)(userAccountControl:1.2.840.113556.1.4.803:=8192)(userAccountControl:1.2.840.113556.1.4.803:=67108864)(primaryGroupID=516)(primaryGroupID=521))";

    /// <summary>
    /// MOVE-SOURCE-BOUNDS-01: TRUE when the object, or anything under it, matches <see cref="ProtectedObjectFilter"/>.
    /// One subtree search, asked for a single entry. A search that fails or cannot be made answers TRUE (fail
    /// closed), so a tree that could not be looked through is never moved.
    /// </summary>
    public async Task<(bool Held, string Reason)> SubtreeHoldsProtectedObjectAsync(string objectGuid, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId);
            if (tenant is null) return (true, "the connection could not be read.");
            var creds = await ReadCredsAsync();
            if (creds is null) return (true, "the connection has no credential.");
            using var conn = Bind(tenant.Domain, creds, out _);
            var target = ResolveByGuid(conn, objectGuid);
            if (target is null) return (true, "the object was not found.");

            var req = new SearchRequest(target.DistinguishedName, ProtectedObjectFilter, SearchScope.Subtree, new[] { "distinguishedName" }) { SizeLimit = 1 };
            SearchResponse resp;
            try { resp = (SearchResponse)conn.SendRequest(req); }
            catch (DirectoryOperationException ex) when (ex.Response is SearchResponse { Entries.Count: > 0 }) { return (true, "it is, or holds, a protected object or a domain controller."); }
            return resp.Entries.Count > 0
                ? (true, "it is, or holds, a protected object or a domain controller.")
                : (false, "");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD subtree protection search failed (tenant={TenantId}); refusing", _tenantId);
            return (true, "what it holds could not be read, so nothing was moved.");
        }
    }

    /// <summary>
    /// Password-reset privileged guard: TRUE when the target is AdminSDHolder-protected
    /// (adminCount=1 — covers members of Domain/Enterprise/Schema Admins, Administrators,
    /// operators via SDProp) or a well-known built-in principal. Such accounts are NEVER
    /// resettable through the agent channel (no configuration override in v1).
    /// </summary>
    public async Task<(bool Guarded, string Reason)> IsPasswordResetGuardedAsync(string objectGuid, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(objectGuid, out var g)) return (true, "objectGuid is not a GUID.");
        var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
            ?? throw new InvalidOperationException("Tenant not found.");
        var creds = await ReadCredsAsync()
            ?? throw new InvalidOperationException("No 'ldap' credential.");
        using var conn = Bind(tenant.Domain, creds, out _);

        var req = new SearchRequest($"<GUID={g}>", "(objectClass=*)", SearchScope.Base,
            new[] { "adminCount", "sAMAccountName" });
        SearchResponse resp;
        try { resp = (SearchResponse)conn.SendRequest(req); }
        catch { return (true, "target could not be read — refusing the reset (fail closed)."); }
        if (resp.Entries.Count == 0) return (true, "target not found.");
        var e = resp.Entries[0];

        var adminCount = e.Attributes.Contains("adminCount") ? e.Attributes["adminCount"][0]?.ToString() : null;
        if (string.Equals(adminCount?.Trim(), "1", StringComparison.Ordinal))
            return (true, "the account is AdminSDHolder-protected (adminCount=1).");

        var sam = e.Attributes.Contains("sAMAccountName") ? e.Attributes["sAMAccountName"][0]?.ToString() : null;
        if (sam is not null &&
            (sam.Equals("Administrator", StringComparison.OrdinalIgnoreCase)
             || sam.Equals("krbtgt", StringComparison.OrdinalIgnoreCase)
             || sam.Equals("Guest", StringComparison.OrdinalIgnoreCase)))
            return (true, $"'{sam}' is a well-known built-in principal.");

        return (false, "");
    }

    /// <summary>
    /// FIRST-SIGN-IN-01: why the account is no longer waiting for its first use (<see cref="AccountFirstUse"/>), read from the
    /// directory now, or null when it still is. An account that cannot be read counts as used.
    /// </summary>
    public async Task<string?> WhyNotFirstUseAsync(string objectGuid, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(objectGuid, out var g)) return "objectGuid is not a GUID.";
        try
        {
            var tenant = await _tenantRepo.GetByIdAsync(_tenantId);
            var creds = await ReadCredsAsync();
            if (tenant is null || creds is null) return "the connection could not be read.";
            using var conn = Bind(tenant.Domain, creds, out _);
            var resp = (SearchResponse)conn.SendRequest(new SearchRequest($"<GUID={g}>", "(objectClass=*)", SearchScope.Base, AccountFirstUse.Attributes));
            if (resp.Entries.Count == 0) return "the account was not found.";
            var entry = resp.Entries[0];
            return AccountFirstUse.WhyUsed(name => entry.Attributes.Contains(name) ? entry.Attributes[name][0]?.ToString() : null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AD first-use read failed (tenant={TenantId}); refusing", _tenantId);
            return "whether the account was used could not be read.";
        }
    }

    /// <summary>The password landed and the directory did not take "must change it at the next sign-in".</summary>
    public const string MustChangeNotSet = "the directory did not accept that the password must be changed at the next sign-in";

    public async Task<ProvisionResult> ResetPasswordAsync(string externalId, string newPassword, bool requireChangeAtNextLogin, CancellationToken cancellationToken)
    {
        string? warning = null;
        try
        {
            if (string.IsNullOrEmpty(newPassword))
                return ProvisionResult.Failed("ResetPasswordAsync requires a non-empty newPassword.");

            var tenant = await _tenantRepo.GetByIdAsync(_tenantId)
                ?? throw new InvalidOperationException("Tenant not found.");
            var creds = await ReadCredsAsync()
                ?? throw new InvalidOperationException("No 'ldap' credential.");
            using var conn = Bind(tenant.Domain, creds, out var isSecure);

            RequireSecureForPasswordWrite(isSecure);

            var dn = ResolveToDn(conn, externalId);
            if (dn is null) return ProvisionResult.Failed($"AD user '{externalId}' not found.");

            SetPassword(conn, dn, newPassword);

            if (requireChangeAtNextLogin)
            {
                // pwdLastSet=0 forces change at next logon. (pwdLastSet=-1 means "now / don't force".)
                var mod = new DirectoryAttributeModification
                {
                    Name = "pwdLastSet",
                    Operation = DirectoryAttributeOperation.Replace
                };
                mod.Add("0");
                try { conn.SendRequest(new ModifyRequest(dn, mod)); }
                catch (Exception ex)
                {
                    // Password landed; the force-change flag did not. The caller is told: whoever receives the password
                    // would otherwise believe that it stops working at the first sign-in.
                    warning = MustChangeNotSet;
                    _logger.LogWarning(ex, "AD password reset succeeded but pwdLastSet=0 write failed for {Dn}", dn);
                }
            }

            return new ProvisionResult { Outcome = ProvisionOutcome.Success, ExternalId = dn, Warning = warning };
        }
        catch (Exception ex)
        {
            // Deliberately do NOT include newPassword in the log payload — same
            // discipline as CenturyCity's ConduitClient.
            _logger.LogError(ex, "AD ResetPasswordAsync failed (tenant={TenantId}, target={Target})",
                _tenantId, externalId);
            return ProvisionResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Resolve a free-form external id (DN, objectGUID, sAMAccountName, UPN)
    /// to an actual DN string. Mirrors the lookup chain in UpsertUser.
    /// </summary>
    private static string JoinWarning(string? existing, string added) =>
        string.IsNullOrWhiteSpace(existing) ? added : existing + "; " + added;

    private string? ResolveToDn(LdapConnection conn, string externalId)
    {
        if (string.IsNullOrWhiteSpace(externalId)) return null;
        if (LooksLikeDn(externalId)) return DnExists(conn, externalId) ? externalId : null;
        // Try GUID first (32 hex chars or {GUID} form), then sAMAccountName, then UPN.
        if (Guid.TryParse(externalId, out _))
        {
            var byGuid = FindDnByGuid(conn, externalId);
            if (byGuid is not null) return byGuid;
        }
        var bySam = FindDnByFilter(conn, $"(sAMAccountName={EscapeLdapFilter(externalId)})");
        if (bySam is not null) return bySam;
        var byUpn = FindDnByFilter(conn, $"(userPrincipalName={EscapeLdapFilter(externalId)})");
        if (byUpn is not null) return byUpn;
        var byMail = FindDnByFilter(conn, $"(mail={EscapeLdapFilter(externalId)})");
        return byMail;
    }

    internal static string EscapeLdapFilter(string s)
    {
        // RFC 4515 minimal — escape * ( ) \ NUL
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '*': sb.Append(@"\2a"); break;
                case '(': sb.Append(@"\28"); break;
                case ')': sb.Append(@"\29"); break;
                case '\\': sb.Append(@"\5c"); break;
                case '\0': sb.Append(@"\00"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    // ─── LDAP helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Binds an LDAP connection and reports whether the channel is secure
    /// (LDAPS on :636 or successfully negotiated StartTLS on :389). Callers
    /// use the secure flag to gate unicodePwd writes.
    /// </summary>
    private LdapConnection Bind(string? domain, AdCredentials creds, out bool isSecure)
    {
        // One bind for every AD path (AdLdapBinder, 2026-10-16): LDAPS on 636, StartTLS elsewhere,
        // Negotiate sign+seal when neither, the per-connection certificate policy throughout.
        var (host, port) = ParseHostPort(domain);
        return AdLdapBinder.Bind(
            new AdBindOptions(host, port, creds.Username, creds.Password,
                creds.AllowUntrustedCertificate, creds.ExpectedServerCertificateThumbprint),
            _logger, _tenantId.ToString(), out isSecure);
    }

    /// <summary>
    /// Splits a down-level logon name ("DOMAIN\user", "domain.local\user") into its parts for a
    /// SASL bind, which needs the domain as a separate credential field. Returns a null domain for
    /// anything that is not down-level — a bare username or a UPN ("user@domain.local") — because
    /// both of those already bind correctly as a single string and splitting them would break them.
    ///
    /// Public and static so the parsing is testable without a directory server: this is the piece
    /// that silently produced "The supplied credential is invalid" against a correct password.
    /// </summary>
    public static (string User, string? Domain) SplitDownLevelLogonName(string? username)
        => AdLdapBinder.SplitDownLevelLogonName(username);

    private static (string Host, int Port) ParseHostPort(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new InvalidOperationException("Tenant.Domain is required for AD connections (host or host:port).");
        var parts = domain.Split(':');
        if (parts.Length == 1) return (parts[0], 389);
        if (int.TryParse(parts[1], out var p)) return (parts[0], p);
        return (parts[0], 389);
    }

    /// <summary>
    /// Resolution order: operator-supplied targetOU / ou attribute on the
    /// inbound object wins. Then the project scope's BaseDN (passed in via
    /// constructor). Then a RootDSE lookup for defaultNamingContext (with
    /// rootDomainNamingContext fallback). Mirrors IC's behavior — never
    /// silently invents CN=Users,&lt;domain&gt;.
    /// </summary>
    private string? ResolveBaseDn(LdapConnection conn, ConnectorObject obj)
    {
        var explicitOu = GetStr(obj, "targetOU") ?? GetStr(obj, "ou");
        if (!string.IsNullOrWhiteSpace(explicitOu)) return explicitOu;
        if (!string.IsNullOrWhiteSpace(_defaultBaseDn)) return _defaultBaseDn;
        return QueryRootDseDefaultNamingContext(conn);
    }

    /// <summary>
    /// RFC 4511 RootDSE search — empty DN, Base scope, "(objectClass=*)". We
    /// already have an authenticated connection, so no second anonymous bind
    /// needed (IC's helper had to do that because its discovery path runs
    /// before authentication). Returns the DN string or null on any failure.
    /// </summary>
    private string? QueryRootDseDefaultNamingContext(LdapConnection conn)
    {
        try
        {
            var (dn, attribute) = ReadNamingContext(conn);
            if (dn is not null)
                _logger.LogInformation("RootDSE {Attribute} resolved as default Base DN: {Dn}", attribute, dn);
            return dn;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RootDSE lookup failed; no default Base DN available.");
            return null;
        }
    }

    /// <summary>The domain's naming context off the RootDSE of an open connection (DYNAMIC-GROUPS-05: shared with the evaluator's clock reads); null when the RootDSE names none. Throws on a failed read.</summary>
    internal static string? ReadDefaultNamingContext(LdapConnection conn) => ReadNamingContext(conn).Dn;

    private static (string? Dn, string? Attribute) ReadNamingContext(LdapConnection conn)
    {
        var req = new SearchRequest(
            distinguishedName: string.Empty,
            ldapFilter: "(objectClass=*)",
            searchScope: SearchScope.Base,
            attributeList: new[] { "defaultNamingContext", "rootDomainNamingContext" });
        var resp = (SearchResponse)conn.SendRequest(req);
        if (resp.Entries.Count == 0) return (null, null);
        var attrs = resp.Entries[0].Attributes;
        foreach (var attribute in new[] { "defaultNamingContext", "rootDomainNamingContext" })
        {
            if (!attrs.Contains(attribute)) continue;
            var v = attrs[attribute][0]?.ToString();
            if (!string.IsNullOrWhiteSpace(v)) return (v, attribute);
        }
        return (null, null);
    }

    private enum AddOutcome { Added, SameAccountExists, OtherAccountExists }

    /// <summary>The name a user is created under when its display name is taken in the OU by another account: "Name (sam)".</summary>
    public static string CollisionCn(string cn, string sam) => $"{cn} ({sam})";

    /// <summary>Whether the entry already at a DN is the account being created (same sAMAccountName) or someone else.</summary>
    public static bool IsSameAccount(string? existingSam, string sam) =>
        !string.IsNullOrWhiteSpace(existingSam) && string.Equals(existingSam.Trim(), sam.Trim(), StringComparison.OrdinalIgnoreCase);

    private static AddOutcome TryAddUser(LdapConnection conn, AddRequest add, string sam)
    {
        try
        {
            conn.SendRequest(add);
            return AddOutcome.Added;
        }
        catch (DirectoryOperationException dex) when (
            dex.Response?.ResultCode == ResultCode.EntryAlreadyExists ||
            (dex.Message?.IndexOf("ENTRY_EXISTS", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
        {
            return IsSameAccount(ReadSamAtDn(conn, add.DistinguishedName), sam) ? AddOutcome.SameAccountExists : AddOutcome.OtherAccountExists;
        }
    }

    private static string? ReadSamAtDn(LdapConnection conn, string dn)
    {
        try
        {
            var resp = (SearchResponse)conn.SendRequest(new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, new[] { "sAMAccountName" }));
            var entry = resp.Entries.Count > 0 ? resp.Entries[0] : null;
            return entry is not null && entry.Attributes.Contains("sAMAccountName") ? entry.Attributes["sAMAccountName"][0]?.ToString() : null;
        }
        catch (DirectoryOperationException ex) when (ex.Response is { ResultCode: ResultCode.NoSuchObject })
        {
            return null;
        }
    }

    private static bool DnExists(LdapConnection conn, string dn)
    {
        try
        {
            var req = new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, new[] { "1.1" });
            var resp = (SearchResponse)conn.SendRequest(req);
            return resp.Entries.Count > 0;
        }
        catch (DirectoryOperationException ex) when (ex.Response is { ResultCode: ResultCode.NoSuchObject })
        {
            return false;
        }
    }

    private static string? FindDnByGuid(LdapConnection conn, string guid)
    {
        // Bind directly on AD's extended <GUID=...> DN with Base scope — the same form
        // ResolveByGuid uses. (The previous empty-base Subtree search ALWAYS failed against
        // AD: the RootDSE is not a search root, so every GUID lookup returned null and any
        // caller passing a GUID — e.g. MoveAsync — reported "object not found".)
        if (!Guid.TryParse(guid, out var g)) return null;
        var req = new SearchRequest($"<GUID={g}>", "(objectClass=*)", SearchScope.Base, new[] { "distinguishedName" });
        try
        {
            var resp = (SearchResponse)conn.SendRequest(req);
            if (resp.Entries.Count == 0) return null;
            var e = resp.Entries[0];
            // Read the distinguishedName ATTRIBUTE — a <GUID=...>-based entry reports its
            // Entry.DistinguishedName in GUID form, which AD then rejects for ModifyDN.
            var dn = e.Attributes.Contains("distinguishedName")
                ? e.Attributes["distinguishedName"][0]?.ToString()
                : e.DistinguishedName;
            return string.IsNullOrWhiteSpace(dn) || dn.StartsWith("<GUID=", StringComparison.OrdinalIgnoreCase)
                ? null
                : dn;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindDnByFilter(LdapConnection conn, string filter)
    {
        var req = new SearchRequest("", filter, SearchScope.Subtree, new[] { "distinguishedName" });
        try
        {
            var resp = (SearchResponse)conn.SendRequest(req);
            return resp.Entries.Count > 0 ? resp.Entries[0].DistinguishedName : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Hard guard. AD refuses unicodePwd over plaintext anyway, but we throw
    /// BEFORE the wire attempt so the operator gets a friendly error instead
    /// of a confusing 'constraintViolation' deep in the directory log.
    /// </summary>
    private static void RequireSecureForPasswordWrite(bool isSecure)
    {
        if (!isSecure)
            throw new InvalidOperationException(
                "Refusing to write 'unicodePwd' over a plaintext LDAP channel. " +
                "AD requires LDAPS (port 636) or a successful StartTLS upgrade. " +
                "Reconfigure the Connected System's Domain to host:636, or enable StartTLS on the AD side.");
    }

    private static void SetPassword(LdapConnection conn, string dn, string password)
    {
        var quoted = $"\"{password}\"";
        var bytes = Encoding.Unicode.GetBytes(quoted);
        var mod = new DirectoryAttributeModification
        {
            Name = "unicodePwd",
            Operation = DirectoryAttributeOperation.Replace
        };
        mod.Add(bytes);
        conn.SendRequest(new ModifyRequest(dn, mod));
    }

    /// <returns>
    /// true when the entry was read and now carries the requested flag state (written, or already so);
    /// false when the entry or its userAccountControl could not be read, so nothing was written.
    /// Throws when the write itself fails.
    /// </returns>
    private static bool SetUacFlag(LdapConnection conn, string dn, int flag, bool set)
    {
        var req = new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, new[] { "userAccountControl" });
        var resp = (SearchResponse)conn.SendRequest(req);
        if (resp.Entries.Count == 0) return false;
        var attrs = resp.Entries[0].Attributes;
        if (!attrs.Contains("userAccountControl")) return false;
        var current = int.Parse(attrs["userAccountControl"][0]!.ToString()!);
        var updated = set ? current | flag : current & ~flag;
        if (updated == current) return true;

        var mod = new DirectoryAttributeModification
        {
            Name = "userAccountControl",
            Operation = DirectoryAttributeOperation.Replace
        };
        mod.Add(updated.ToString());
        conn.SendRequest(new ModifyRequest(dn, mod));
        return true;
    }

    private static void AppendIfPresent(AddRequest add, ConnectorObject obj, params string[] keys)
    {
        var (name, value) = FirstPresent(obj, keys);
        if (value is not null)
        {
            add.Attributes.Add(new DirectoryAttribute(name, value));
        }
    }

    private static void AddReplace(List<DirectoryAttributeModification> mods, ConnectorObject obj, params string[] keys)
    {
        var (name, value) = FirstPresent(obj, keys);
        if (value is null) return;
        var mod = new DirectoryAttributeModification
        {
            Name = name,
            Operation = DirectoryAttributeOperation.Replace
        };
        mod.Add(value);
        mods.Add(mod);
    }

    /// <summary>
    /// Full-replace of the 'member' attribute. Accepts members / member / Members
    /// keys; values may be a string list or {value,type} dicts. If the orchestrator
    /// didn't include a members key at all, we leave the existing membership
    /// untouched (so per-attribute mapping projects that don't care about groups
    /// don't accidentally clear them).
    /// </summary>
    private static void ReplaceMembers(List<DirectoryAttributeModification> mods, ConnectorObject obj)
    {
        var dns = ExtractMemberDns(obj);
        if (dns is null) return; // no key supplied → don't touch
        var mod = new DirectoryAttributeModification
        {
            Name = "member",
            Operation = DirectoryAttributeOperation.Replace
        };
        foreach (var dn in dns) mod.Add(dn);
        mods.Add(mod);
    }

    private static void AppendMembersOnCreate(AddRequest add, ConnectorObject obj)
    {
        var dns = ExtractMemberDns(obj);
        if (dns is null || dns.Count == 0) return;
        add.Attributes.Add(new DirectoryAttribute("member", dns.ToArray()));
    }

    private static List<string>? ExtractMemberDns(ConnectorObject obj)
    {
        object? raw = null;
        foreach (var key in new[] { "member", "members", "Members" })
        {
            if (obj.Attributes.TryGetValue(key, out var v) && v is not null) { raw = v; break; }
        }
        if (raw is null) return null;
        var result = new List<string>();
        if (raw is string s && !string.IsNullOrWhiteSpace(s)) { result.Add(s); return result; }
        if (raw is System.Collections.IEnumerable list)
        {
            foreach (var item in list)
            {
                if (item is null) continue;
                if (item is string str) { if (!string.IsNullOrWhiteSpace(str)) result.Add(str); continue; }
                if (item is System.Collections.IDictionary dict && dict["value"] is string dv && !string.IsNullOrWhiteSpace(dv))
                {
                    result.Add(dv); continue;
                }
                var asString = item.ToString();
                if (!string.IsNullOrWhiteSpace(asString)) result.Add(asString!);
            }
        }
        return result;
    }

    private static (string Name, string? Value) FirstPresent(ConnectorObject obj, string[] keys)
    {
        // First key wins as the canonical AD attribute name; remaining keys are
        // fallbacks the orchestrator/mapping layer might have used.
        foreach (var k in keys)
        {
            if (obj.Attributes.TryGetValue(k, out var v) && v is not null)
            {
                var s = v switch
                {
                    string str => str,
                    System.Collections.IList list when list.Count > 0 => list[0]?.ToString(),
                    _ => v.ToString()
                };
                if (!string.IsNullOrEmpty(s)) return (keys[0], s);
            }
        }
        return (keys[0], null);
    }

    // ─── credentials + parse helpers ───────────────────────────────────────

    private sealed record AdCredentials(
        string Username,
        string Password,
        bool AllowUntrustedCertificate,
        string? ExpectedServerCertificateThumbprint);

    private async Task<AdCredentials?> ReadCredsAsync()
    {
        var name = Conduit.Sync.Security.CredentialNameContext.Resolve("ldap", Conduit.Sync.Security.CredentialSide.Sink);
        var raw = await _protector.RetrieveAsync(_tenantId, name);
        if (string.IsNullOrEmpty(raw))
        {
            var srcName = Conduit.Sync.Security.CredentialNameContext.Resolve("ldap", Conduit.Sync.Security.CredentialSide.Source);
            if (!string.Equals(srcName, name, StringComparison.OrdinalIgnoreCase))
                raw = await _protector.RetrieveAsync(_tenantId, srcName);
        }
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            var doc = JsonDocument.Parse(raw);
            var u = doc.RootElement.TryGetProperty("Username", out var uEl) ? uEl.GetString() : null;
            var p = doc.RootElement.TryGetProperty("Password", out var pEl) ? pEl.GetString() : null;
            if (string.IsNullOrEmpty(u) || p is null) return null;
            // Per-connection TLS trust policy (defaults to secure/fail-closed when absent).
            var allowUntrusted = doc.RootElement.TryGetProperty("AllowUntrustedCertificate", out var aEl)
                && aEl.ValueKind == JsonValueKind.True;
            var pin = doc.RootElement.TryGetProperty("ExpectedServerCertificateThumbprint", out var tEl)
                ? tEl.GetString() : null;
            return new AdCredentials(u, p, allowUntrusted, pin);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetStr(ConnectorObject obj, string key)
    {
        if (!obj.Attributes.TryGetValue(key, out var v) || v is null) return null;
        if (v is string s) return s;
        if (v is System.Collections.IList list && list.Count > 0) return list[0]?.ToString();
        return v.ToString();
    }

    private static bool TryGetBool(ConnectorObject obj, string key, out bool value)
    {
        value = false;
        if (!obj.Attributes.TryGetValue(key, out var v) || v is null) return false;
        if (v is bool b) { value = b; return true; }
        if (bool.TryParse(v.ToString(), out var parsed)) { value = parsed; return true; }
        return false;
    }

    private static bool LooksLikeDn(string s) =>
        !string.IsNullOrEmpty(s) && s.Contains('=', StringComparison.Ordinal) && s.Contains(',', StringComparison.Ordinal);

    private static string EscapeFilter(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\5c"); break;
                case '*':  sb.Append(@"\2a"); break;
                case '(':  sb.Append(@"\28"); break;
                case ')':  sb.Append(@"\29"); break;
                case '\0': sb.Append(@"\00"); break;
                default:   sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeDnComponent(string s)
    {
        // RFC 4514 — escape reserved characters in a DN component value.
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (",+\"\\<>;=".IndexOf(c) >= 0) sb.Append('\\');
            if (c == '#' && i == 0) sb.Append('\\');
            if (c == ' ' && (i == 0 || i == s.Length - 1)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
