using Conduit.Connectors.EntraID;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ENTRA-USER-MANAGER-01 and ENTRA-USER-DELETE-01: who an account reports to, and deleting an account. Each refusal
/// with its reason, and the cases that pass.
/// </summary>
public class EntraUserLifecycleGateTests
{
    private const string UserId = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    private const string ManagerId = "0f8fad5b-d9cb-469f-a165-70867728950e";

    private static string Payload(string operation, string cls = "user", string extra = "") =>
        "{\"schemaVersion\":1,\"sourceConnectionName\":\"Contoso Entra\",\"operation\":\"" + operation + "\",\"objectClass\":\"" + cls
        + "\",\"objectGuid\":\"" + UserId + "\"" + (extra.Length > 0 ? "," + extra : "") + "}";

    private static string Refusal(string json)
    {
        var (p, refusal) = EntraWriteGate.Parse(json);
        Assert.Null(p);
        return refusal!;
    }

    private static EntraDirectoryWriter.AccountFacts Account(bool role = false, bool roleGroup = false, bool synced = false, bool? enabled = false) =>
        new("Pat Example", role, roleGroup, synced, enabled);

    [Fact]
    public void Set_manager_parses_with_a_manager_and_with_none()
    {
        var (set, _) = EntraWriteGate.Parse(Payload("SetManager", extra: "\"managerObjectGuid\":\"" + ManagerId + "\""));
        Assert.Equal(ManagerId, set!.ManagerObjectGuid);
        var (clear, _) = EntraWriteGate.Parse(Payload("SetManager"));
        Assert.NotNull(clear);
        Assert.Null(clear!.ManagerObjectGuid);
    }

    [Fact]
    public void Set_manager_refuses_a_malformed_id_and_an_account_as_its_own_manager()
    {
        Assert.Contains("managerObjectGuid is not a valid id", Refusal(Payload("SetManager", extra: "\"managerObjectGuid\":\"someone\"")));
        Assert.Contains("cannot be its own manager", Refusal(Payload("SetManager", extra: "\"managerObjectGuid\":\"" + UserId + "\"")));
    }

    [Theory]
    [InlineData("SetManager")]
    [InlineData("DeleteUser")]
    public void Both_apply_to_a_user_account_only(string op) =>
        Assert.Contains("applies to a user account", Refusal(Payload(op, cls: "group")));

    [Fact]
    public void A_manager_must_be_a_member_account_that_exists()
    {
        Assert.Contains("no such user was found", EntraWriteGate.CheckManager(null));
        Assert.Contains("a guest is not made a manager", EntraWriteGate.CheckManager(new EntraDirectoryWriter.OwnerFacts("Guest", true, false)));
        Assert.Null(EntraWriteGate.CheckManager(new EntraDirectoryWriter.OwnerFacts("Pat", true, true)));
        // A switched-off account can still be named: a reporting line is a record, not an access.
        Assert.Null(EntraWriteGate.CheckManager(new EntraDirectoryWriter.OwnerFacts("Pat", false, true)));
    }

    [Fact]
    public void Delete_is_the_only_account_removal_and_is_not_one_of_the_privileged_five()
    {
        Assert.True(EntraWriteGate.IsAccountRemoval("DeleteUser"));
        Assert.False(EntraWriteGate.IsPrivileged("DeleteUser"));
        foreach (var other in new[] { "Enable", "Disable", "SetAttributes", "SetManager", "AddGroupMember", "AddOwner", "RevokeOAuthGrant" })
            Assert.False(EntraWriteGate.IsAccountRemoval(other));
    }

    [Fact]
    public void Delete_refuses_each_protected_account_with_its_reason()
    {
        Assert.Contains("was not found", EntraWriteGate.CheckAccountDelete(null));
        Assert.Contains("holds an admin role", EntraWriteGate.CheckAccountDelete(Account(role: true)));
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckAccountDelete(Account(roleGroup: true)));
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckAccountDelete(Account(synced: true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Delete_refuses_an_account_that_is_not_known_to_be_switched_off(bool? enabled) =>
        Assert.Contains("still switched on", EntraWriteGate.CheckAccountDelete(Account(enabled: enabled)));

    [Fact]
    public void Delete_passes_an_ordinary_account_that_is_switched_off() =>
        Assert.Null(EntraWriteGate.CheckAccountDelete(Account(enabled: false)));

    [Fact]
    public void The_executor_asks_the_third_switch_before_it_reads_a_credential()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var gate = source.IndexOf("if (EntraWriteGate.IsAccountRemoval(op) && !await _switch.IsAccountsEnabledAsync())", StringComparison.Ordinal);
        var credential = source.IndexOf("EntraDirectoryWriter.CreateAsync(_protector", StringComparison.Ordinal);
        Assert.True(gate > 0 && credential > gate, "the account-removal switch must be asked before any credential is read");
    }

    [Fact]
    public void Switching_Entra_changes_off_switches_account_removal_off_with_it()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Web", "Services", "EntraWriteSwitch.cs"));
        Assert.Contains("if (!enabled && ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey)))", source);
        Assert.Contains("&& ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey));", source);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Conduit.Web"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
