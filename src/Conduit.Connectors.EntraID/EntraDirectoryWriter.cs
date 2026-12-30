using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Sync.Security;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// ENTRA-WRITE-VIA-AGENT-01: the only code that sends a directory change IdentityCenter asked for to Microsoft Graph:
/// switch an account on or off, add a member to a group, remove one. The executor in Conduit.Web owns every
/// trust-boundary check (operation list, class, the live group check); this class validates the ids again and makes
/// the call. Needs User.ReadWrite.All (accountEnabled, account attributes), GroupMember.ReadWrite.All (members),
/// Group.ReadWrite.All (a group's name and description) and Directory.Read.All (the live checks). A licence is
/// assigned with User.ReadWrite.All too (Microsoft also takes LicenseAssignment.ReadWrite.All for it), and the
/// organisation's products are read with Directory.Read.All (or Organization.Read.All).
/// </summary>
public sealed class EntraDirectoryWriter
{
    private static readonly Regex GuidPattern = new(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", RegexOptions.CultureInvariant);

    private static readonly Regex GrantIdPattern = new(@"\A[A-Za-z0-9_-]{20,200}\z", RegexOptions.CultureInvariant);

    private readonly GraphServiceClient _client;
    // Null when the stored value is not an id: then nothing can be told apart from this job server's own app, and every app is refused.
    private readonly Guid? _ownAppId;
    private readonly Guid? _ownTenantId;

    private EntraDirectoryWriter(GraphServiceClient client, string ownAppId, string ownTenantId)
    {
        _client = client;
        _ownAppId = Guid.TryParse(ownAppId?.Trim(), out var app) ? app : null;
        _ownTenantId = Guid.TryParse(ownTenantId?.Trim(), out var tenant) ? tenant : null;
    }

    /// <summary>For tests in this connector's own test project: the writer over a client whose answers are canned.</summary>
    internal static EntraDirectoryWriter OverClient(GraphServiceClient client) => new(client, string.Empty, string.Empty);

    /// <summary>The writer for the Conduit tenant's stored Entra credential, or null when none is stored.</summary>
    public static async Task<EntraDirectoryWriter?> CreateAsync(CredentialProtector protector, Guid tenantId)
    {
        var made = await EntraGraph.TryCreateClientWithAppIdAsync(protector, tenantId);
        return made is null ? null : new EntraDirectoryWriter(made.Value.Client, made.Value.AppId, made.Value.EntraTenantId);
    }

    /// <summary>A consent's id is not a GUID: Entra gives it a longer token of letters, digits, '-' and '_'.</summary>
    public static bool IsValidGrantId(string? id) => !string.IsNullOrEmpty(id) && GrantIdPattern.IsMatch(id);

    // ---- Applications and service principals: owners and client secrets ----

    /// <summary>
    /// Whether an application permission only reads. The rule is the name's shape, the same on every resource API:
    /// "Mail.Read", "User.Read.All", "User.ReadBasic.All", "Sites.Read.All". Anything else (ReadWrite, Send, Manage,
    /// FullControl, full_access_as_app, a name with no verb at all) can change something on its own.
    /// </summary>
    public static bool IsReadOnlyPermission(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ReadOnlyPermission.IsMatch(name);

    private static readonly Regex ReadOnlyPermission =
        new(@"\A[A-Za-z][A-Za-z0-9]*(\.[A-Za-z][A-Za-z0-9]*)*\.(Read|ReadBasic)(\.(All|Shared|Selected|Directory|Chat|Group|User))?\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// What the app check needs to know, read live before an app's owners or secrets change.
    /// <paramref name="ChangingPermission"/> names the first application permission the app holds that is not read-only.
    /// </summary>
    public sealed record AppFacts(string? DisplayName, bool IsOwnApp, bool OwnedElsewhere, bool HoldsAdminRole, string? ChangingPermission);

    /// <summary>
    /// The application or service principal as Entra has it now; null when it does not exist. The roles and
    /// permissions are those of the app's service principal, which is what signs in. A read that fails throws, and
    /// the caller refuses: nothing here is assumed.
    /// </summary>
    public async Task<AppFacts?> GetAppFactsAsync(bool isApplication, string id, CancellationToken ct)
    {
        Require(id, isApplication ? "application" : "service principal");
        string? name, appId, principalId;
        var ownedElsewhere = false;
        try
        {
            if (isApplication)
            {
                // An app registration lives in this organisation by definition.
                var app = await _client.Applications[id].GetAsync(r => r.QueryParameters.Select = new[] { "id", "appId", "displayName" }, ct);
                if (app is null) return null;
                name = app.DisplayName; appId = app.AppId;
                principalId = null;
                if (IsValidId(appId))
                {
                    var found = await _client.ServicePrincipals.GetAsync(r =>
                    {
                        r.QueryParameters.Filter = $"appId eq '{appId}'";
                        r.QueryParameters.Select = new[] { "id" };
                    }, ct);
                    principalId = found?.Value?.FirstOrDefault()?.Id;
                }
            }
            else
            {
                var sp = await _client.ServicePrincipals[id].GetAsync(
                    r => r.QueryParameters.Select = new[] { "id", "appId", "displayName", "appOwnerOrganizationId" }, ct);
                if (sp is null) return null;
                name = sp.DisplayName; appId = sp.AppId; principalId = sp.Id;
                // A service principal of an app another organisation owns (Microsoft's own among them) has powers
                // that show in no role and no permission here. Only this organisation's own apps are changed.
                ownedElsewhere = _ownTenantId is null || sp.AppOwnerOrganizationId != _ownTenantId;
            }
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }

        var own = _ownAppId is null || !Guid.TryParse(appId?.Trim(), out var parsedAppId) || parsedAppId == _ownAppId;
        var role = false;
        string? changing = null;
        if (IsValidId(principalId))
        {
            var page = await _client.ServicePrincipals[principalId].TransitiveMemberOf.GetAsync(r => r.QueryParameters.Top = 999, ct);
            while (page is not null)
            {
                foreach (var item in page.Value ?? new())
                {
                    if (item is DirectoryRole) role = true;
                    else if (item is Microsoft.Graph.Models.Group g && g.IsAssignableToRole == true) role = true;
                }
                if (string.IsNullOrEmpty(page.OdataNextLink)) break;
                page = await _client.ServicePrincipals[principalId].TransitiveMemberOf.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
            }

            // Every role assignment, whatever its scope: a role over one administrative unit or one app, and a
            // custom role, do not appear as a membership above.
            var assignments = await _client.RoleManagement.Directory.RoleAssignments.GetAsync(r =>
            {
                r.QueryParameters.Filter = $"principalId eq '{principalId}'";
                r.QueryParameters.Top = RolePageSize;
            }, ct);
            if (assignments?.Value is { Count: > 0 }) role = true;

            // Every application permission the app holds, on every resource. A permission is harmless only when its
            // name says it reads; the names are read from each resource's own service principal, never assumed.
            var roleNames = new Dictionary<string, Dictionary<Guid, string?>>(StringComparer.OrdinalIgnoreCase);
            var held = await _client.ServicePrincipals[principalId].AppRoleAssignments.GetAsync(r => r.QueryParameters.Top = 999, ct);
            while (held is not null && changing is null)
            {
                foreach (var a in held.Value ?? new())
                {
                    if (a.AppRoleId is not { } roleId || roleId == Guid.Empty) continue;   // the default assignment of an app that defines no roles
                    var resourceId = a.ResourceId?.ToString();
                    if (!IsValidId(resourceId)) { changing = "a permission on a resource that could not be read"; break; }
                    if (!roleNames.TryGetValue(resourceId!, out var names))
                    {
                        var resource = await _client.ServicePrincipals[resourceId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "appRoles" }, ct);
                        names = (resource?.AppRoles ?? new()).Where(r => r.Id is not null).ToDictionary(r => r.Id!.Value, r => r.Value);
                        roleNames[resourceId!] = names;
                    }
                    if (!names.TryGetValue(roleId, out var permission) || !IsReadOnlyPermission(permission))
                    {
                        changing = string.IsNullOrWhiteSpace(permission) ? "a permission whose name could not be read" : permission;
                        break;
                    }
                }
                if (changing is not null || string.IsNullOrEmpty(held.OdataNextLink)) break;
                held = await _client.ServicePrincipals[principalId].AppRoleAssignments.WithUrl(held.OdataNextLink).GetAsync(cancellationToken: ct);
            }
        }
        return new AppFacts(name, own, ownedElsewhere, role, changing);
    }

    /// <summary>What the owner check needs to know about the account being made an owner.</summary>
    public sealed record OwnerFacts(string? DisplayName, bool Enabled, bool IsMember);

    /// <summary>The user account being made an owner; null when no such user exists (a service principal or a group is not one).</summary>
    public async Task<OwnerFacts?> GetOwnerFactsAsync(string ownerId, CancellationToken ct)
    {
        Require(ownerId, "owner");
        try
        {
            var u = await _client.Users[ownerId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "displayName", "accountEnabled", "userType" }, ct);
            return u is null ? null : new OwnerFacts(u.DisplayName, u.AccountEnabled == true, string.Equals(u.UserType, "Member", StringComparison.OrdinalIgnoreCase));
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>True when the owner was added; false when it was an owner already.</summary>
    public async Task<bool> AddOwnerAsync(bool isApplication, string id, string ownerId, CancellationToken ct)
    {
        Require(id, "app"); Require(ownerId, "owner");
        var body = new ReferenceCreate { OdataId = "https://graph.microsoft.com/v1.0/directoryObjects/" + ownerId };
        try
        {
            if (isApplication) await _client.Applications[id].Owners.Ref.PostAsync(body, cancellationToken: ct);
            else await _client.ServicePrincipals[id].Owners.Ref.PostAsync(body, cancellationToken: ct);
            return true;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 400
            && (e.Error?.Message?.Contains("already exist", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            throw new EntraWriteRejectedException("the owner was not found in Entra.");
        }
    }

    /// <summary>True when the owner was removed; false when it was not an owner.</summary>
    /// <summary>ENTRA-GROUP-OWNERS-01: makes an account an owner of a group. False when it already was one.</summary>
    public async Task<bool> AddGroupOwnerAsync(string groupId, string ownerId, CancellationToken ct)
    {
        Require(groupId, "group"); Require(ownerId, "owner");
        var body = new ReferenceCreate { OdataId = "https://graph.microsoft.com/v1.0/directoryObjects/" + ownerId };
        try
        {
            await _client.Groups[groupId].Owners.Ref.PostAsync(body, cancellationToken: ct);
            return true;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 400
            && (e.Error?.Message?.Contains("already exist", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            throw new EntraWriteRejectedException("the owner was not found in Entra.");
        }
    }

    /// <summary>Takes an account off a group's owners. False when it was not one.</summary>
    public async Task<bool> RemoveGroupOwnerAsync(string groupId, string ownerId, CancellationToken ct)
    {
        Require(groupId, "group"); Require(ownerId, "owner");
        try
        {
            await _client.Groups[groupId].Owners[ownerId].Ref.DeleteAsync(cancellationToken: ct);
            return true;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return false;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 400)
        {
            // Microsoft Entra keeps the last owner of a Microsoft 365 group.
            throw new EntraWriteRejectedException("Microsoft Entra refused it: a group keeps at least one owner. Add another owner first.");
        }
    }

    public async Task<bool> RemoveOwnerAsync(bool isApplication, string id, string ownerId, CancellationToken ct)
    {
        Require(id, "app"); Require(ownerId, "owner");
        try
        {
            if (isApplication) await _client.Applications[id].Owners[ownerId].Ref.DeleteAsync(cancellationToken: ct);
            else await _client.ServicePrincipals[id].Owners[ownerId].Ref.DeleteAsync(cancellationToken: ct);
            return true;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return false;
        }
    }

    /// <summary>Removes one client secret by its key id. Nothing is read back: a secret's value never passes through here.</summary>
    public async Task RemovePasswordAsync(bool isApplication, string id, string keyId, CancellationToken ct)
    {
        Require(id, "app");
        if (!IsValidId(keyId) || !Guid.TryParseExact(keyId, "D", out var key))
            throw new EntraWriteRejectedException("the key id is not a valid id.");
        if (isApplication)
            await _client.Applications[id].RemovePassword.PostAsync(
                new Microsoft.Graph.Applications.Item.RemovePassword.RemovePasswordPostRequestBody { KeyId = key }, cancellationToken: ct);
        else
            await _client.ServicePrincipals[id].RemovePassword.PostAsync(
                new Microsoft.Graph.ServicePrincipals.Item.RemovePassword.RemovePasswordPostRequestBody { KeyId = key }, cancellationToken: ct);
    }

    // ---- Consents (delegated permission grants) ----

    /// <summary>A consent as Entra has it now: what it allows, and whether it is this job server's own app's. Null when it does not exist.</summary>
    public sealed record GrantFacts(string Scope, bool ClientIsOwnApp);

    public async Task<GrantFacts?> GetGrantFactsAsync(string grantId, CancellationToken ct)
    {
        RequireGrant(grantId);
        try
        {
            var g = await _client.Oauth2PermissionGrants[grantId].GetAsync(cancellationToken: ct);
            if (g is null) return null;
            // Whose consent it is. One that cannot be told apart from this job server's own is treated as its own.
            var own = true;
            if (_ownAppId is not null && IsValidId(g.ClientId))
            {
                var client = await _client.ServicePrincipals[g.ClientId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "appId" }, ct);
                own = !Guid.TryParse(client?.AppId?.Trim(), out var clientAppId) || clientAppId == _ownAppId;
            }
            return new GrantFacts(g.Scope ?? string.Empty, own);
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    public Task RevokeGrantAsync(string grantId, CancellationToken ct)
    {
        RequireGrant(grantId);
        return _client.Oauth2PermissionGrants[grantId].DeleteAsync(cancellationToken: ct);
    }

    public Task SetGrantScopesAsync(string grantId, string scopes, CancellationToken ct)
    {
        RequireGrant(grantId);
        return _client.Oauth2PermissionGrants[grantId].PatchAsync(new OAuth2PermissionGrant { Scope = scopes }, cancellationToken: ct);
    }

    private static void RequireGrant(string id)
    {
        if (!IsValidGrantId(id)) throw new EntraWriteRejectedException("the consent id is not a valid id.");
    }

    public static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) && GuidPattern.IsMatch(id);

    /// <summary>What the group check needs to know about a group, read live before its members are changed.</summary>
    public sealed record GroupFacts(string? DisplayName, bool? IsAssignableToRole, bool IsDynamic, bool SyncedFromOnPremises);

    /// <summary>The group as Entra has it now, or null when no such group exists.</summary>
    public async Task<GroupFacts?> GetGroupFactsAsync(string groupId, CancellationToken ct)
    {
        Require(groupId, "group");
        try
        {
            var g = await _client.Groups[groupId].GetAsync(
                r => r.QueryParameters.Select = new[] { "id", "displayName", "isAssignableToRole", "groupTypes", "onPremisesSyncEnabled" }, ct);
            if (g is null) return null;
            var dynamic = g.GroupTypes?.Any(t => string.Equals(t, "DynamicMembership", StringComparison.OrdinalIgnoreCase)) == true;
            return new GroupFacts(g.DisplayName, g.IsAssignableToRole, dynamic, g.OnPremisesSyncEnabled == true);
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>What only a group's delete asks: whether anything is in it, and whether it carries a mail address.</summary>
    public sealed record GroupRemovalFacts(bool HasMembers, bool MailEnabled, bool HasLicences = false);

    /// <summary>
    /// ENTRA-GROUP-DELETE-01: read live before a group is deleted. Null when no such group exists. A read that fails
    /// throws, and the caller refuses: a group is never deleted on a question that was not answered.
    /// </summary>
    public async Task<GroupRemovalFacts?> GetGroupRemovalFactsAsync(string groupId, CancellationToken ct)
    {
        Require(groupId, "group");
        try
        {
            var g = await _client.Groups[groupId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "mailEnabled", "groupTypes", "assignedLicenses" }, ct);
            if (g is null) return null;
            var members = await _client.Groups[groupId].Members.GetAsync(r => r.QueryParameters.Select = new[] { "id" }, ct);
            // A Microsoft 365 group always carries a mailbox, whatever the flag says.
            var unified = g.GroupTypes?.Any(t => string.Equals(t, "Unified", StringComparison.OrdinalIgnoreCase)) == true;
            // A page that came back without its list was not answered, and an empty page that points at another is
            // not the whole answer: both are read as "has members", so nothing is deleted on them.
            return new GroupRemovalFacts(members?.Value is not { Count: 0 } || members.OdataNextLink is not null,
                g.MailEnabled != false || unified, g.AssignedLicenses is { Count: > 0 });
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>ENTRA-GROUP-DELETE-01: deletes the group. The executor has read it empty, with no mail address, first.</summary>
    public Task DeleteGroupAsync(string groupId, CancellationToken ct)
    {
        Require(groupId, "group");
        return _client.Groups[groupId].DeleteAsync(cancellationToken: ct);
    }

    /// <summary>True when the member was added; false when it was a member already.</summary>
    public async Task<bool> AddGroupMemberAsync(string groupId, string memberId, CancellationToken ct)
    {
        Require(groupId, "group");
        Require(memberId, "member");
        try
        {
            await _client.Groups[groupId].Members.Ref.PostAsync(
                new ReferenceCreate { OdataId = "https://graph.microsoft.com/v1.0/directoryObjects/" + memberId }, cancellationToken: ct);
            return true;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 400
            && (e.Error?.Message?.Contains("already exist", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }
    }

    /// <summary>True when the member was removed; false when it was not a member.</summary>
    public async Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, CancellationToken ct)
    {
        Require(groupId, "group");
        Require(memberId, "member");
        try
        {
            await _client.Groups[groupId].Members[memberId].Ref.DeleteAsync(cancellationToken: ct);
            return true;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return false;
        }
    }

    /// <summary>What the account check needs to know about an account, read live before it is switched on or off.</summary>
    /// <remarks><paramref name="Enabled"/> is null when Entra did not say; a check that needs it reads null as "not known to be off".</remarks>
    public sealed record AccountFacts(string? DisplayName, bool HoldsAdminRole, bool InAdminRoleGroup, bool SyncedFromOnPremises = false, bool? Enabled = null);

    /// <summary>
    /// The account as Entra has it now, with every group and role it is in, directly or through another group; null
    /// when no such account exists. A read that fails throws, and the caller refuses.
    /// </summary>
    public async Task<AccountFacts?> GetAccountFactsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        string? name;
        bool synced;
        bool? enabled;
        try
        {
            var u = await _client.Users[userId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "displayName", "onPremisesSyncEnabled", "accountEnabled" }, ct);
            if (u is null) return null;
            name = u.DisplayName;
            synced = u.OnPremisesSyncEnabled == true;
            enabled = u.AccountEnabled;
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }

        bool role = false, roleGroup = false;
        var page = await _client.Users[userId].TransitiveMemberOf.GetAsync(r => r.QueryParameters.Top = 999, ct);
        while (page is not null)
        {
            foreach (var item in page.Value ?? new())
            {
                if (item is DirectoryRole) role = true;
                else if (item is Microsoft.Graph.Models.Group g && g.IsAssignableToRole == true) roleGroup = true;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) break;
            page = await _client.Users[userId].TransitiveMemberOf.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }

        // Every role assignment, whatever its scope: a role over one administrative unit or one app, and a custom
        // role, do not appear as a membership above. The same question the app check asks.
        var assignments = await _client.RoleManagement.Directory.RoleAssignments.GetAsync(r =>
        {
            r.QueryParameters.Filter = $"principalId eq '{userId}'";
            r.QueryParameters.Top = RolePageSize;
        }, ct);
        if (assignments?.Value is { Count: > 0 }) role = true;
        return new AccountFacts(name, role, roleGroup, synced, enabled);
    }

    /// <summary>
    /// ROLE-PAGE-SIZE-01 (first live manager change, 2026-12-24: "This resource requires a minimum page size of 50"):
    /// the role addresses refuse a smaller page. Only whether there is one row is read, so the smallest they take is asked for.
    /// </summary>
    internal const int RolePageSize = 50;

    /// <summary>What only a delete needs to know: a role the account could switch on for itself, and what it owns.</summary>
    /// <summary>
    /// ENTRA-USER-PASSWORD-01: sets a new password the account must change at its next sign-in. The value is the
    /// caller's to make and to forget; it is never logged here.
    /// </summary>
    public Task ResetPasswordAsync(string userId, string password, CancellationToken ct)
    {
        Require(userId, "account");
        return _client.Users[userId].PatchAsync(new User
        {
            PasswordProfile = new PasswordProfile { Password = password, ForceChangePasswordNextSignIn = true }
        }, cancellationToken: ct);
    }

    /// <summary>ENTRA-FIRST-SIGN-IN-01: what says whether an account has ever been used. Null where Entra did not say.</summary>
    public sealed record FirstUseFacts(bool? Enabled, DateTimeOffset? CreatedAt, DateTimeOffset? LastPasswordChangeAt);

    /// <summary>The account's first-use facts as Entra has them now; null when no such account exists. A read that fails throws.</summary>
    public async Task<FirstUseFacts?> GetFirstUseFactsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        try
        {
            var u = await _client.Users[userId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "accountEnabled", "createdDateTime", "lastPasswordChangeDateTime" }, ct);
            return u is null ? null : new FirstUseFacts(u.AccountEnabled, u.CreatedDateTime, u.LastPasswordChangeDateTime);
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// ENTRA-FIRST-SIGN-IN-01: sets a password the account must change at its first sign-in and switches the account
    /// on, in one request, so neither is done without the other. The value is the caller's to make and to forget.
    /// </summary>
    public Task SetFirstPasswordAsync(string userId, string password, CancellationToken ct)
    {
        Require(userId, "account");
        return _client.Users[userId].PatchAsync(new User
        {
            AccountEnabled = true,
            PasswordProfile = new PasswordProfile { Password = password, ForceChangePasswordNextSignIn = true }
        }, cancellationToken: ct);
    }

    /// <summary>The domains this organisation has verified, lower case. A new account's sign-in name must end in one of them.</summary>
    public async Task<IReadOnlySet<string>> GetVerifiedDomainsAsync(CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var page = await _client.Domains.GetAsync(cancellationToken: ct);
        while (page is not null)
        {
            foreach (var d in page.Value ?? new())
                if (d.IsVerified == true && !string.IsNullOrWhiteSpace(d.Id)) found.Add(d.Id!.Trim().ToLowerInvariant());
            if (string.IsNullOrEmpty(page.OdataNextLink)) break;
            page = await _client.Domains.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
        return found;
    }

    /// <summary>True when an account already signs in under this name. A read that fails throws, and nothing is created.</summary>
    public async Task<bool> SignInNameTakenAsync(string userPrincipalName, CancellationToken ct)
    {
        var escaped = userPrincipalName.Replace("'", "''");
        var page = await _client.Users.GetAsync(r =>
        {
            r.QueryParameters.Filter = $"userPrincipalName eq '{escaped}'";
            r.QueryParameters.Select = new[] { "id" };
        }, ct);
        return page?.Value is { Count: > 0 };
    }

    /// <summary>What a new account is made with. Everything but the two names and the alias is optional.</summary>
    public sealed record NewAccount(string DisplayName, string UserPrincipalName, string MailNickname,
        string? GivenName = null, string? Surname = null, string? Department = null, string? JobTitle = null, string? UsageLocation = null);

    /// <summary>
    /// ENTRA-USER-CREATE-01: makes a member account, switched OFF, with a password it must change at its first
    /// sign-in. Returns the new account's Entra object id. The password is the caller's to make and to forget.
    /// </summary>
    public async Task<string> CreateUserAsync(NewAccount account, string password, CancellationToken ct)
    {
        var made = await _client.Users.PostAsync(new User
        {
            AccountEnabled = false,
            DisplayName = account.DisplayName,
            UserPrincipalName = account.UserPrincipalName,
            MailNickname = account.MailNickname,
            GivenName = account.GivenName,
            Surname = account.Surname,
            Department = account.Department,
            JobTitle = account.JobTitle,
            UsageLocation = account.UsageLocation,
            UserType = "Member",
            PasswordProfile = new PasswordProfile { Password = password, ForceChangePasswordNextSignIn = true }
        }, cancellationToken: ct);
        if (made?.Id is not { Length: > 0 } id || !IsValidId(id))
            throw new EntraWriteRejectedException("Microsoft Entra did not return the new account's id.");
        return id;
    }

    // ---- Licences ----

    /// <summary>What the licence check needs to know about an account: its usage location and the products it holds a licence of.</summary>
    /// <remarks><paramref name="IsMember"/> is false for a guest, and for an account whose kind Entra did not say.</remarks>
    public sealed record AccountLicenceFacts(string? DisplayName, string? UsageLocation, IReadOnlySet<Guid> SkuIds, bool IsMember = false);

    /// <summary>
    /// M365-LICENCE-IN-RUN-01: the account as Entra has it now, with every product it holds a licence of, whether
    /// given to it directly or through a group; null when no such account exists. A read that fails throws, and the
    /// caller refuses.
    /// </summary>
    public async Task<AccountLicenceFacts?> GetAccountLicenceFactsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        try
        {
            var u = await _client.Users[userId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "displayName", "usageLocation", "assignedLicenses", "userType" }, ct);
            if (u is null) return null;
            var held = new HashSet<Guid>();
            foreach (var licence in u.AssignedLicenses ?? new())
                if (licence.SkuId is { } sku) held.Add(sku);
            return new AccountLicenceFacts(u.DisplayName, string.IsNullOrWhiteSpace(u.UsageLocation) ? null : u.UsageLocation.Trim(), held,
                string.Equals(u.UserType, "Member", StringComparison.OrdinalIgnoreCase));
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// ENTRA-LEAVER-STEPS-01: the licences an account holds of its own (given to it directly) and how many it holds
    /// through a group, which only leaving the group takes away. Null when no such account exists.
    /// </summary>
    public sealed record OwnLicenceFacts(string? DisplayName, IReadOnlyList<Guid> Direct, int ThroughGroups);

    public async Task<OwnLicenceFacts?> GetOwnLicenceFactsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        try
        {
            var u = await _client.Users[userId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "displayName", "licenseAssignmentStates" }, ct);
            if (u is null) return null;
            var direct = new HashSet<Guid>();
            var grouped = new HashSet<Guid>();
            foreach (var state in u.LicenseAssignmentStates ?? new())
            {
                if (state.SkuId is not { } sku) continue;
                if (string.IsNullOrWhiteSpace(state.AssignedByGroup)) direct.Add(sku); else grouped.Add(sku);
            }
            return new OwnLicenceFacts(u.DisplayName, direct.ToList(), grouped.Count);
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>ENTRA-LEAVER-STEPS-01: takes the named licences away from the account in one request. Each must be one it holds of its own.</summary>
    public Task RemoveLicencesAsync(string userId, IReadOnlyCollection<Guid> skuIds, CancellationToken ct)
    {
        Require(userId, "account");
        if (skuIds is null || skuIds.Count == 0 || skuIds.Any(s => s == Guid.Empty)) throw new EntraWriteRejectedException("no licence was named to remove.");
        return _client.Users[userId].AssignLicense.PostAsync(new Microsoft.Graph.Users.Item.AssignLicense.AssignLicensePostRequestBody
        {
            AddLicenses = new List<AssignedLicense>(),
            RemoveLicenses = skuIds.Select(s => (Guid?)s).ToList(),
        }, cancellationToken: ct);
    }

    /// <summary>ENTRA-LEAVER-STEPS-01: ends every sign-in session of the account: it must sign in again everywhere. True when Entra said so.</summary>
    public async Task<bool> RevokeSignInSessionsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        var answer = await _client.Users[userId].RevokeSignInSessions.PostAsRevokeSignInSessionsPostResponseAsync(cancellationToken: ct);
        return answer?.Value != false;
    }

    /// <summary>
    /// One product the organisation holds. <paramref name="Seats"/> is how many licences of it can be in use: those
    /// paid for, and those of a subscription that has run out but is still in its grace period.
    /// </summary>
    public sealed record ProductFacts(Guid SkuId, string? PartNumber, string? CapabilityStatus, int Seats, int Consumed);

    /// <summary>The products this organisation holds, as Entra has them now. A read that fails throws, and nothing is assigned.</summary>
    public async Task<IReadOnlyList<ProductFacts>> GetProductsAsync(CancellationToken ct)
    {
        var found = new List<ProductFacts>();
        var page = await _client.SubscribedSkus.GetAsync(cancellationToken: ct);
        while (page is not null)
        {
            foreach (var s in page.Value ?? new())
                if (s.SkuId is { } sku)
                    found.Add(new ProductFacts(sku, s.SkuPartNumber, s.CapabilityStatus,
                        (s.PrepaidUnits?.Enabled ?? 0) + (s.PrepaidUnits?.Warning ?? 0), s.ConsumedUnits ?? 0));
            if (string.IsNullOrEmpty(page.OdataNextLink)) break;
            page = await _client.SubscribedSkus.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
        return found;
    }

    /// <summary>
    /// Sets the usage location of an account. The executor sends this only for an account that has none: Microsoft
    /// refuses a licence for an account whose country it does not know.
    /// </summary>
    public Task SetUsageLocationAsync(string userId, string usageLocation, CancellationToken ct)
    {
        Require(userId, "account");
        if (usageLocation is not { Length: 2 } || !usageLocation.All(char.IsAsciiLetterUpper))
            throw new EntraWriteRejectedException("the usage location is not a two-letter country code.");
        return _client.Users[userId].PatchAsync(new User { UsageLocation = usageLocation }, cancellationToken: ct);
    }

    /// <summary>
    /// M365-LICENCE-IN-RUN-01: gives the account one licence of one product, with every service of it on. Nothing is
    /// taken away: the list of licences to remove is always sent empty.
    /// </summary>
    public Task AssignLicenceAsync(string userId, Guid skuId, CancellationToken ct)
    {
        Require(userId, "account");
        if (skuId == Guid.Empty) throw new EntraWriteRejectedException("the product id is not a valid id.");
        return _client.Users[userId].AssignLicense.PostAsync(new Microsoft.Graph.Users.Item.AssignLicense.AssignLicensePostRequestBody
        {
            AddLicenses = new List<AssignedLicense> { new() { SkuId = skuId } },
            RemoveLicenses = new List<Guid?>(),
        }, cancellationToken: ct);
    }

    /// <summary>What the device check needs to know about a device, read live before it is switched on or off.</summary>
    /// <remarks><paramref name="PeopleUnread"/> is true when the people registered on it could not all be listed.</remarks>
    public sealed record DeviceFacts(string? DisplayName, string? OperatingSystem, string? TrustType, bool SyncedFromOnPremises,
        string? ProfileType, IReadOnlyList<string> PeopleIds, bool PeopleUnread, bool? Enabled = null, bool? IsManaged = null,
        DateTimeOffset? LastSignIn = null, bool EnrolledForSetup = false);

    /// <summary>
    /// ENTRA-DEVICE-SWITCH-01: the device as Entra has it now, with everyone registered as its owner or its user; null
    /// when no such device exists. A read that fails throws, and the caller refuses.
    /// </summary>
    public async Task<DeviceFacts?> GetDeviceFactsAsync(string deviceObjectId, CancellationToken ct)
    {
        Require(deviceObjectId, "device");
        try
        {
            var d = await _client.Devices[deviceObjectId].GetAsync(r => r.QueryParameters.Select =
                new[] { "id", "displayName", "operatingSystem", "trustType", "onPremisesSyncEnabled", "profileType", "accountEnabled", "isManaged", "approximateLastSignInDateTime", "physicalIds", "mdmAppId" }, ct);
            if (d is null) return null;
            var owners = await _client.Devices[deviceObjectId].RegisteredOwners.GetAsync(r => r.QueryParameters.Select = new[] { "id" }, ct);
            var users = await _client.Devices[deviceObjectId].RegisteredUsers.GetAsync(r => r.QueryParameters.Select = new[] { "id" }, ct);
            var listed = (owners?.Value ?? new()).Concat(users?.Value ?? new()).Select(p => p.Id).ToList();
            // A list Entra did not send, a further page, or an id that is not one: the people were not all read.
            var unread = owners?.Value is null || users?.Value is null || owners.OdataNextLink is not null || users.OdataNextLink is not null
                || listed.Any(id => !IsValidId(id));
            var people = listed.Where(IsValidId).Select(id => id!.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
            return new DeviceFacts(d.DisplayName, d.OperatingSystem, d.TrustType, d.OnPremisesSyncEnabled == true, d.ProfileType, people, unread, d.AccountEnabled,
                // A management app named on the record counts as managed, whatever the flag says.
                d.IsManaged == true || !string.IsNullOrWhiteSpace(d.MdmAppId) ? true : d.IsManaged,
                d.ApproximateLastSignInDateTime,
                // Windows Autopilot marks a registered device with a [ZTDID] entry; deleting the record breaks that registration.
                d.PhysicalIds?.Any(p => p is not null && p.Contains("[ZTDID]", StringComparison.OrdinalIgnoreCase)) == true);
        }
        catch (ODataError e) when (e.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// ENTRA-DEVICE-DELETE-01: deletes the device's record in Entra. Its BitLocker recovery keys and any local
    /// administrator password kept on the record go with it, and Entra does not keep a deleted device.
    /// </summary>
    public Task DeleteDeviceAsync(string deviceObjectId, CancellationToken ct)
    {
        Require(deviceObjectId, "device");
        return _client.Devices[deviceObjectId].DeleteAsync(cancellationToken: ct);
    }

    /// <summary>ENTRA-DEVICE-SWITCH-01: switches the device on or off in Entra. Nothing else about it is sent.</summary>
    public Task SetDeviceEnabledAsync(string deviceObjectId, bool enabled, CancellationToken ct)
    {
        Require(deviceObjectId, "device");
        return _client.Devices[deviceObjectId].PatchAsync(new Device { AccountEnabled = enabled }, cancellationToken: ct);
    }

    /// <summary>
    /// True only for Graph's own code for "this organisation has no licence for role eligibility". With no such
    /// licence nobody there can be made eligible for a role, so the read's refusal answers the question.
    /// </summary>
    public static bool NoRoleEligibilityHere(ODataError e) =>
        e.ResponseStatusCode is 400 or 403 && string.Equals(e.Error?.Code, "AadPremiumLicenseRequired", StringComparison.Ordinal);

    /// <remarks><paramref name="EligibilityUnlicensed"/>: the eligibility read was answered by "no licence here", taken as nobody eligible.</remarks>
    public sealed record RemovalFacts(bool EligibleForRole, bool OwnsSomething, bool EligibilityUnlicensed = false);

    /// <summary>
    /// ENTRA-USER-DELETE-01: the two things the account check cannot see. An account that is eligible for a role holds
    /// none until it activates one, and an account that owns an app or a group would leave it with no owner. A read
    /// that fails throws, and the caller refuses: an account is never deleted on a question that was not answered.
    /// </summary>
    public async Task<RemovalFacts> GetRemovalFactsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        bool eligibleForRole;
        var unlicensed = false;
        try
        {
            var eligible = await _client.RoleManagement.Directory.RoleEligibilityScheduleInstances.GetAsync(r =>
            {
                r.QueryParameters.Filter = $"principalId eq '{userId}'";
                r.QueryParameters.Top = RolePageSize;
            }, ct);
            eligibleForRole = eligible?.Value is { Count: > 0 };
        }
        catch (ODataError e) when (NoRoleEligibilityHere(e))
        {
            // First live run (2026-12-24): an organisation without the licence is refused the whole read, which
            // refused every account delete and password reset there. Any other failure of this read still throws.
            eligibleForRole = false;
            unlicensed = true;
        }
        var owned = await _client.Users[userId].OwnedObjects.GetAsync(cancellationToken: ct);
        return new RemovalFacts(eligibleForRole, owned?.Value is { Count: > 0 }, unlicensed);
    }

    public Task SetAccountEnabledAsync(string userId, bool enabled, CancellationToken ct)
    {
        Require(userId, "account");
        return _client.Users[userId].PatchAsync(new User { AccountEnabled = enabled }, cancellationToken: ct);
    }

    /// <summary>
    /// ENTRA-USER-MANAGER-01: makes <paramref name="managerId"/> the account's manager, or clears the manager when it
    /// is null. Clearing an account that has no manager is not an error.
    /// </summary>
    public async Task SetManagerAsync(string userId, string? managerId, CancellationToken ct)
    {
        Require(userId, "account");
        if (managerId is null)
        {
            try { await _client.Users[userId].Manager.Ref.DeleteAsync(cancellationToken: ct); }
            catch (ODataError e) when (e.ResponseStatusCode == 404) { }
            return;
        }
        Require(managerId, "manager");
        await _client.Users[userId].Manager.Ref.PutAsync(
            new ReferenceUpdate { OdataId = "https://graph.microsoft.com/v1.0/users/" + managerId }, cancellationToken: ct);
    }

    /// <summary>
    /// ENTRA-USER-DELETE-01: deletes the account. Entra keeps a deleted account for 30 days, during which an
    /// administrator can restore it there; this writer never removes it for good.
    /// </summary>
    public Task DeleteUserAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        return _client.Users[userId].DeleteAsync(cancellationToken: ct);
    }

    // The Graph properties this writer will patch. The executor's gate maps and checks the names IdentityCenter
    // sent; this is the second, independent list, so a property is sent only when both agree.
    private static readonly HashSet<string> UserProperties = new(StringComparer.Ordinal)
    {
        "displayName", "givenName", "surname", "department", "jobTitle", "companyName",
        "faxNumber", "streetAddress", "city", "state", "postalCode", "country", "officeLocation", "employeeId", "employeeType",
    };

    private static readonly HashSet<string> GroupProperties = new(StringComparer.Ordinal) { "displayName", "description" };

    /// <summary>Patches the named Graph properties of an account. A null value clears the property.</summary>
    public Task SetUserAttributesAsync(string userId, IReadOnlyDictionary<string, object?> patch, CancellationToken ct)
    {
        Require(userId, "account");
        return _client.Users[userId].PatchAsync(new User { AdditionalData = CheckedPatch(patch, UserProperties) }, cancellationToken: ct);
    }

    /// <summary>Patches a group's name or description. A null description clears it.</summary>
    public Task SetGroupAttributesAsync(string groupId, IReadOnlyDictionary<string, object?> patch, CancellationToken ct)
    {
        Require(groupId, "group");
        return _client.Groups[groupId].PatchAsync(new Microsoft.Graph.Models.Group { AdditionalData = CheckedPatch(patch, GroupProperties) }, cancellationToken: ct);
    }

    /// <summary>The patch as Graph is sent it, refused when it is empty or names a property outside the list.</summary>
    public static IDictionary<string, object> CheckedPatch(IReadOnlyDictionary<string, object?> patch, IReadOnlySet<string> allowed)
    {
        if (patch is null || patch.Count == 0) throw new EntraWriteRejectedException("no attribute was named.");
        var body = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (property, value) in patch)
        {
            if (!allowed.Contains(property)) throw new EntraWriteRejectedException($"'{property}' is not a property this job server changes.");
            body[property] = value!;   // a null stays a null: Graph reads it as "clear this property"
        }
        return body;
    }

    /// <summary>The account properties <see cref="SetUserAttributesAsync"/> takes.</summary>
    public static IReadOnlySet<string> UserPropertyNames => UserProperties;

    /// <summary>The group properties <see cref="SetGroupAttributesAsync"/> takes.</summary>
    public static IReadOnlySet<string> GroupPropertyNames => GroupProperties;

    private static void Require(string id, string what)
    {
        if (!IsValidId(id)) throw new EntraWriteRejectedException($"the {what} id is not a valid id.");
    }
}

/// <summary>
/// The writer's own refusal. Its message is ours and safe to hand back to IdentityCenter; any other exception's text
/// (the Graph SDK's included) is not.
/// </summary>
public sealed class EntraWriteRejectedException : Exception
{
    public EntraWriteRejectedException(string message) : base(message) { }
}
