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
        // Blank is clear too, and it is made null so no blank text reaches a log line.
        var (blank, _) = EntraWriteGate.Parse(Payload("SetManager", extra: "\"managerObjectGuid\":\"  \\n \""));
        Assert.NotNull(blank);
        Assert.Null(blank!.ManagerObjectGuid);
    }

    [Fact]
    public void Set_manager_is_one_of_the_privileged_changes()
    {
        Assert.True(EntraWriteGate.IsPrivileged("SetManager"));
        Assert.Contains("an account's manager", EntraWriteGate.PrivilegedSwitchedOff);
    }

    [Fact]
    public void Delete_refuses_what_the_account_check_cannot_see()
    {
        Assert.Contains("could not be read", EntraWriteGate.CheckAccountRemoval(null));
        Assert.Contains("can switch an admin role on for itself", EntraWriteGate.CheckAccountRemoval(new EntraDirectoryWriter.RemovalFacts(true, false)));
        Assert.Contains("owns an app or a group", EntraWriteGate.CheckAccountRemoval(new EntraDirectoryWriter.RemovalFacts(false, true)));
        Assert.Null(EntraWriteGate.CheckAccountRemoval(new EntraDirectoryWriter.RemovalFacts(false, false)));
    }

    [Fact]
    public void The_ceiling_lets_the_set_number_through_in_a_window_and_no_more()
    {
        var ceiling = new SlidingCeiling(3, TimeSpan.FromHours(1));
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(ceiling.TryTake(start));
        Assert.True(ceiling.TryTake(start.AddMinutes(1)));
        Assert.True(ceiling.TryTake(start.AddMinutes(2)));
        Assert.False(ceiling.TryTake(start.AddMinutes(59)));
        // The first one leaves the window an hour after it was taken.
        Assert.True(ceiling.TryTake(start.AddMinutes(60)));
        Assert.False(ceiling.TryTake(start.AddMinutes(60)));
    }

    [Fact]
    public void A_delete_reads_both_checks_and_the_ceiling_before_it_sends()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var first = source.IndexOf("EntraWriteGate.CheckAccountDelete(live)", StringComparison.Ordinal);
        var second = source.IndexOf("EntraWriteGate.CheckAccountRemoval(await writer.GetRemovalFactsAsync(target, ct))", StringComparison.Ordinal);
        var ceiling = source.IndexOf("DeleteCeiling.TryTake(DateTime.UtcNow)", StringComparison.Ordinal);
        var send = source.IndexOf("await writer.DeleteUserAsync(target, ct);", StringComparison.Ordinal);
        Assert.True(first > 0 && second > first && ceiling > second && send > ceiling);
        // The account check now sees a role held at any scope, for every account change.
        var writer = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Connectors.EntraID", "EntraDirectoryWriter.cs"));
        Assert.Equal(2, writer.Split("_client.RoleManagement.Directory.RoleAssignments.GetAsync").Length - 1);
        // ROLE-PAGE-SIZE-01: the role addresses refuse a page under 50, and a refused read stops every account change.
        Assert.DoesNotContain("QueryParameters.Top = 1", writer);
        Assert.Contains("internal const int RolePageSize = 50;", writer);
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
        // One sentence for every refusal: the answer does not say which kind of account an id is.
        const string refusal = "a manager must be a switched-on member account of this organisation";
        Assert.Contains(refusal, EntraWriteGate.CheckManager(null));
        Assert.Contains(refusal, EntraWriteGate.CheckManager(new EntraDirectoryWriter.OwnerFacts("Guest", true, false)));
        Assert.Contains(refusal, EntraWriteGate.CheckManager(new EntraDirectoryWriter.OwnerFacts("Pat", false, true)));
        Assert.Null(EntraWriteGate.CheckManager(new EntraDirectoryWriter.OwnerFacts("Pat", true, true)));
    }

    [Fact]
    public void Delete_is_the_only_account_removal_and_is_not_one_of_the_privileged_five()
    {
        Assert.True(EntraWriteGate.IsAccountRemoval("DeleteUser"));
        Assert.False(EntraWriteGate.IsPrivileged("DeleteUser"));
        foreach (var other in new[] { "Enable", "Disable", "SetAttributes", "SetManager", "AddGroupMember", "AddOwner", "RevokeOAuthGrant" })   // none of these removes an account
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
        // Both dependent switches are written off before the first is written at all, on and off alike.
        var accounts = source.IndexOf("if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey)))\n            await SetAccountsAsync(false, changedBy);".Replace("\n", Environment.NewLine), StringComparison.Ordinal);
        if (accounts < 0) accounts = source.Replace("\r\n", "\n").IndexOf("if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey)))\n            await SetAccountsAsync(false, changedBy);", StringComparison.Ordinal);
        Assert.True(accounts > 0, "account removal is switched off whenever the first switch is written");
        Assert.Contains("&& ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey));", source);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Conduit.Web"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
