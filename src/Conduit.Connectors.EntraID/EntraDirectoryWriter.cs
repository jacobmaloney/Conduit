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
/// Group.ReadWrite.All (a group's name and description) and Directory.Read.All (the live checks).
/// </summary>
public sealed class EntraDirectoryWriter
{
    private static readonly Regex GuidPattern = new(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", RegexOptions.CultureInvariant);

    private readonly GraphServiceClient _client;

    private EntraDirectoryWriter(GraphServiceClient client) => _client = client;

    /// <summary>The writer for the Conduit tenant's stored Entra credential, or null when none is stored.</summary>
    public static async Task<EntraDirectoryWriter?> CreateAsync(CredentialProtector protector, Guid tenantId)
    {
        var client = await EntraGraph.TryCreateClientAsync(protector, tenantId);
        return client is null ? null : new EntraDirectoryWriter(client);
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
    public sealed record AccountFacts(string? DisplayName, bool HoldsAdminRole, bool InAdminRoleGroup, bool SyncedFromOnPremises = false);

    /// <summary>
    /// The account as Entra has it now, with every group and role it is in, directly or through another group; null
    /// when no such account exists. A read that fails throws, and the caller refuses.
    /// </summary>
    public async Task<AccountFacts?> GetAccountFactsAsync(string userId, CancellationToken ct)
    {
        Require(userId, "account");
        string? name;
        bool synced;
        try
        {
            var u = await _client.Users[userId].GetAsync(r => r.QueryParameters.Select = new[] { "id", "displayName", "onPremisesSyncEnabled" }, ct);
            if (u is null) return null;
            name = u.DisplayName;
            synced = u.OnPremisesSyncEnabled == true;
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
        return new AccountFacts(name, role, roleGroup, synced);
    }

    public Task SetAccountEnabledAsync(string userId, bool enabled, CancellationToken ct)
    {
        Require(userId, "account");
        return _client.Users[userId].PatchAsync(new User { AccountEnabled = enabled }, cancellationToken: ct);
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
