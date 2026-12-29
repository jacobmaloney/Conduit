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
        var second = source.IndexOf("EntraWriteGate.CheckAccountRemoval(await ReadReachAsync(writer, target, commandId, op, tenantId.Value, ct))", StringComparison.Ordinal);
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

    // ── ENTRA-USER-PASSWORD-01 and ENTRA-USER-CREATE-01 ──

    private static (string X, string Y) Key()
    {
        using var ec = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var q = ec.ExportParameters(false).Q;
        static string B(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (B(q.X!), B(q.Y!));
    }

    private static string KeyJson()
    {
        var (x, y) = Key();
        return "\"recipientPublicKeyJwk\":{\"x\":\"" + x + "\",\"y\":\"" + y + "\"},\"recipientKeyFp\":\"fp-1\"";
    }

    private static string Create(string attributes, string? key = null, string extra = "") =>
        "{\"schemaVersion\":1,\"sourceConnectionName\":\"Contoso Entra\",\"operation\":\"CreateUser\",\"objectClass\":\"user\",\"attributes\":{" + attributes + "}"
        + (key is null ? "" : "," + key) + (extra.Length > 0 ? "," + extra : "") + "}";

    private const string Named = "\"displayName\":\"John Smith\",\"userPrincipalName\":\"John.Smith@Example.com\"";

    [Fact]
    public void A_password_reset_needs_a_user_account_and_the_key_of_whoever_asked()
    {
        var (ok, _) = EntraWriteGate.Parse(Payload("ResetPassword", extra: KeyJson()));
        Assert.NotNull(ok);
        Assert.Equal(EntraWriteGate.RecipientKeyMissing, Refusal(Payload("ResetPassword")));
        Assert.Equal(EntraWriteGate.RecipientKeyMissing, Refusal(Payload("ResetPassword", extra: "\"recipientPublicKeyJwk\":{\"x\":\"AAAA\",\"y\":\"AAAA\"}")));
        Assert.Contains("applies to a user account", Refusal(Payload("ResetPassword", cls: "group", extra: KeyJson())));
        // It is neither one of the app changes nor an account removal: it has a switch of its own.
        Assert.False(EntraWriteGate.IsPrivileged(EntraWriteGate.OpResetPassword));
        Assert.False(EntraWriteGate.IsAccountRemoval(EntraWriteGate.OpResetPassword));
    }

    [Fact]
    public void A_password_is_not_reset_for_an_administrator_a_synced_account_or_one_that_was_not_found()
    {
        Assert.Null(EntraWriteGate.CheckPasswordReset(Account()));
        Assert.Null(EntraWriteGate.CheckPasswordReset(Account(enabled: true)));   // switched on or off, either may be reset
        Assert.Contains("was not found", EntraWriteGate.CheckPasswordReset(null));
        Assert.Contains("holds an admin role", EntraWriteGate.CheckPasswordReset(Account(role: true)));
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckPasswordReset(Account(roleGroup: true)));
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckPasswordReset(Account(synced: true)));
    }

    [Fact]
    public void A_password_is_not_reset_for_an_account_with_an_indirect_way_to_admin_power_or_with_a_key_off_the_curve()
    {
        Assert.Null(EntraWriteGate.CheckPasswordResetReach(new EntraDirectoryWriter.RemovalFacts(false, false)));
        Assert.Contains("can switch an admin role on for itself", EntraWriteGate.CheckPasswordResetReach(new EntraDirectoryWriter.RemovalFacts(true, false)));
        Assert.Contains("owns an app or a group", EntraWriteGate.CheckPasswordResetReach(new EntraDirectoryWriter.RemovalFacts(false, true)));
        Assert.Contains("could not be read", EntraWriteGate.CheckPasswordResetReach(null));
        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var reach = executor.IndexOf("EntraWriteGate.CheckPasswordResetReach(await ReadReachAsync(writer, target, commandId, op, tenantId.Value, ct))", StringComparison.Ordinal);
        Assert.True(reach > 0 && reach < executor.IndexOf("await writer.ResetPasswordAsync(target, password, ct);", StringComparison.Ordinal));
        // 32 bytes each, but not a point on the curve: refused in the parse, before anything is changed.
        var offCurve = "\"recipientPublicKeyJwk\":{\"x\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAE\",\"y\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAE\"}";
        Assert.Equal(EntraWriteGate.RecipientKeyMissing, Refusal(Payload("ResetPassword", extra: offCurve)));
    }

    [Fact]
    public void A_new_account_is_read_whole_and_its_alias_comes_from_its_sign_in_name()
    {
        var (p, refusal) = EntraWriteGate.Parse(Create(Named + ",\"givenName\":\"John\",\"sn\":\"Smith\",\"department\":\"Sales\",\"title\":\"Rep\",\"usageLocation\":\"us\"", KeyJson()));
        Assert.Null(refusal);
        Assert.Equal(string.Empty, p!.ObjectGuid);
        var (account, _) = EntraWriteGate.NewAccountFrom(p.Attributes);
        Assert.Equal("John Smith", account!.DisplayName);
        Assert.Equal("john.smith@example.com", account.UserPrincipalName);   // one spelling
        Assert.Equal("John.Smith", account.MailNickname);
        Assert.Equal("US", account.UsageLocation);
        Assert.Equal(("John", "Smith", "Sales", "Rep"), (account.GivenName, account.Surname, account.Department, account.JobTitle));
    }

    [Theory]
    [InlineData("\"userPrincipalName\":\"john@example.com\"", "needs a display name")]
    [InlineData("\"displayName\":\"John Smith\"", "needs a sign-in name")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john smith@example.com\"", "needs a sign-in name")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john..smith@example.com\"", "needs a sign-in name")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john@example.com\",\"mailNickname\":\"john smith\"", "mail alias")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john@example.com\",\"usageLocation\":\"USA\"", "two-letter country code")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john@example.com\",\"accountEnabled\":\"true\"", "'accountEnabled' is not set on a new account")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john@example.com\",\"userType\":\"Guest\"", "'userType' is not set on a new account")]
    [InlineData("\"displayName\":\"John Smith\",\"userPrincipalName\":\"john@example.com\",\"passwordProfile\":\"x\"", "'passwordProfile' is not set on a new account")]
    public void A_new_account_that_is_not_whole_or_names_anything_else_is_refused(string attributes, string reason) =>
        Assert.Contains(reason, Refusal(Create(attributes, KeyJson())));

    [Fact]
    public void A_new_account_names_no_existing_object_needs_a_key_and_is_a_user()
    {
        Assert.Equal(EntraWriteGate.RecipientKeyMissing, Refusal(Create(Named)));
        Assert.Contains("names no existing object", Refusal(Create(Named, KeyJson(), "\"objectGuid\":\"" + UserId + "\"")));
        Assert.Contains("makes a user account", Refusal(Create(Named, KeyJson()).Replace("\"objectClass\":\"user\"", "\"objectClass\":\"group\"")));
        Assert.Contains("names no attribute", Refusal(Create("", KeyJson())));
    }

    [Fact]
    public void A_new_account_signs_in_under_a_domain_the_organisation_has_verified()
    {
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "example.com" };
        Assert.Null(EntraWriteGate.CheckNewAccountDomain("john@example.com", verified));
        Assert.Contains("'example.org' is not a domain this organisation has verified", EntraWriteGate.CheckNewAccountDomain("john@example.org", verified));
        Assert.Contains("sub.example.com", EntraWriteGate.CheckNewAccountDomain("john@sub.example.com", verified));   // a sub-domain is another domain
        Assert.Contains("could not be read", EntraWriteGate.CheckNewAccountDomain("john@example.com", new HashSet<string>()));
        Assert.Contains("could not be read", EntraWriteGate.CheckNewAccountDomain("john@example.com", null));
    }

    [Fact]
    public void What_comes_back_is_the_sealed_password_and_what_was_made_and_never_the_password()
    {
        var (x, y) = Key();
        var sealedJson = AdAgentWriteExecutor.SealToRecipient("Correct-Horse-9!", new AdAgentWriteExecutor.RecipientJwk { X = x, Y = y }, "fp-1");
        var result = EntraWriteGate.CreatedResult(sealedJson, UserId, new EntraDirectoryWriter.NewAccount("John Smith", "john@example.com", "john"));
        using var doc = System.Text.Json.JsonDocument.Parse(result);
        Assert.Equal(UserId, doc.RootElement.GetProperty("objectGuid").GetString());
        Assert.Equal("john@example.com", doc.RootElement.GetProperty("userPrincipalName").GetString());
        Assert.True(doc.RootElement.TryGetProperty("sealedPassword", out _));
        Assert.DoesNotContain("Correct-Horse-9!", result);
    }

    [Fact]
    public void Each_has_a_switch_of_its_own_asked_before_any_credential_and_the_first_switch_takes_both_off()
    {
        Assert.Equal(new[] { "EntraWrites.Passwords.Enabled", "EntraWrites.Create.Enabled", "EntraWrites.GroupRemoval.Enabled", "EntraWrites.DeviceRemoval.Enabled", "EntraWrites.Licences.Enabled", "EntraWrites.FirstSignIn.Enabled" }, EntraWriteSwitch.Dependents.Select(d => d.Key));
        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs")).Replace("\r\n", "\n");
        var passwords = executor.IndexOf("if (op == EntraWriteGate.OpResetPassword && !await _switch.IsOnAsync(EntraWriteSwitch.Passwords))", StringComparison.Ordinal);
        var create = executor.IndexOf("if (op == EntraWriteGate.OpCreateUser && !await _switch.IsOnAsync(EntraWriteSwitch.Create))", StringComparison.Ordinal);
        var credential = executor.IndexOf("EntraDirectoryWriter.CreateAsync(_protector", StringComparison.Ordinal);
        Assert.True(passwords > 0 && create > passwords && credential > create);
        // The password leaves only sealed, and the reference is dropped whatever happens.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(executor, @"finally \{ password = null!; \}").Count);
        Assert.DoesNotContain("{password}", executor);
        var sw = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraWriteSwitch.cs")).Replace("\r\n", "\n");
        Assert.Contains("foreach (var choice in Dependents)\n            if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(choice.Key)))\n                await SetAsync(choice, false, changedBy);", sw);
        // A new account is made switched off, a member, with a password it must change.
        var writer = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Connectors.EntraID", "EntraDirectoryWriter.cs"));
        Assert.Contains("AccountEnabled = false,", writer);
        Assert.Contains("UserType = \"Member\",", writer);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(writer, "ForceChangePasswordNextSignIn = true").Count);
    }


    // ── ENTRA-GROUP-DELETE-01 ──

    [Fact]
    public void A_group_is_deleted_only_when_it_is_empty_has_no_mail_address_and_cannot_hold_admin_roles()
    {
        var ordinary = new EntraDirectoryWriter.GroupFacts("Old project", null, false, false);
        var empty = new EntraDirectoryWriter.GroupRemovalFacts(HasMembers: false, MailEnabled: false);
        Assert.Null(EntraWriteGate.CheckGroupDelete(ordinary, empty));
        // Security review 2026-12-24: a rule that matches nobody today, and a group that assigns licences.
        Assert.Contains("fills this group by its own rule", EntraWriteGate.CheckGroupDelete(new EntraDirectoryWriter.GroupFacts("Rule", false, true, false), empty));
        Assert.Contains("assigns licences", EntraWriteGate.CheckGroupDelete(ordinary, new(HasMembers: false, MailEnabled: false, HasLicences: true)));
        Assert.Contains("was not found", EntraWriteGate.CheckGroupDelete(null, empty));
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckGroupDelete(new EntraDirectoryWriter.GroupFacts("Admins", true, false, false), empty));
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckGroupDelete(new EntraDirectoryWriter.GroupFacts("Sales", null, false, true), empty));
        Assert.Contains("members could not be read", EntraWriteGate.CheckGroupDelete(ordinary, null));
        Assert.Contains("still has members", EntraWriteGate.CheckGroupDelete(ordinary, new(HasMembers: true, MailEnabled: false)));
        Assert.Contains("has a mail address", EntraWriteGate.CheckGroupDelete(ordinary, new(HasMembers: false, MailEnabled: true)));
    }

    [Fact]
    public void A_group_delete_names_a_group_has_its_own_switch_and_reads_before_it_sends()
    {
        var (delete, _) = EntraWriteGate.Parse(Payload("DeleteGroup", cls: "group"));
        Assert.NotNull(delete);
        Assert.False(EntraWriteGate.IsPrivileged(delete!.Operation!));
        Assert.False(EntraWriteGate.IsAccountRemoval(delete.Operation!));
        Assert.Contains("applies to a group, not to 'user'", Refusal(Payload("DeleteGroup")));
        Assert.Contains("applies to a user account", Refusal(Payload("DeleteUser", cls: "group")));

        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var sw = executor.IndexOf("if (op == EntraWriteGate.OpDeleteGroup && !await _switch.IsOnAsync(EntraWriteSwitch.GroupRemoval))", StringComparison.Ordinal);
        var credential = executor.IndexOf("EntraDirectoryWriter.CreateAsync(_protector", StringComparison.Ordinal);
        var check = executor.IndexOf("EntraWriteGate.CheckGroupDelete(group,", StringComparison.Ordinal);
        var ceiling = executor.IndexOf("GroupDeleteCeiling.TryTake(", StringComparison.Ordinal);
        var send = executor.IndexOf("await writer.DeleteGroupAsync(target, ct);", StringComparison.Ordinal);
        Assert.True(sw > 0 && credential > sw && check > credential && ceiling > check && send > ceiling);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"writer\.DeleteGroupAsync\("));

        // What the writer reads: a page with no list is "has members", and a Microsoft 365 group always has a mailbox.
        var writer = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Connectors.EntraID", "EntraDirectoryWriter.cs"));
        Assert.Contains("members?.Value is not { Count: 0 } || members.OdataNextLink is not null", writer);
        Assert.Contains("g.MailEnabled != false || unified, g.AssignedLicenses is { Count: > 0 }", writer);
    }


    // ── ENTRA-DEVICE-SWITCH-01 ──

    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private static EntraDirectoryWriter.DeviceFacts Device(string? os = "Windows", string? trust = "AzureAd", bool synced = false,
        string? profile = "RegisteredDevice", int people = 1, bool unread = false) =>
        new("FRONT-DESK-01", os, trust, synced, profile, Enumerable.Range(0, people).Select(i => ManagerId[..^2] + i.ToString("00")).ToList(), unread);

    [Fact]
    public void A_device_is_switched_only_when_it_is_a_cloud_Windows_device_whose_people_were_all_read()
    {
        foreach (var enable in new[] { true, false })
        {
            Assert.Null(EntraWriteGate.CheckDevice(Device(), enable));
            Assert.Null(EntraWriteGate.CheckDevice(Device(trust: "Workplace", profile: null), enable));
            Assert.Contains("was not found", EntraWriteGate.CheckDevice(null, enable));
            Assert.Contains("on-premises domain", EntraWriteGate.CheckDevice(Device(trust: "ServerAd"), enable));
            Assert.Contains("on-premises domain", EntraWriteGate.CheckDevice(Device(synced: true), enable));
            Assert.Contains("only a Windows device", EntraWriteGate.CheckDevice(Device(os: "iOS"), enable));
            Assert.Contains("only a Windows device", EntraWriteGate.CheckDevice(Device(os: null), enable));
            Assert.Contains("not a person's registered device", EntraWriteGate.CheckDevice(Device(profile: "Printer"), enable));
            Assert.Contains("could not all be read", EntraWriteGate.CheckDevice(Device(unread: true), enable));
            Assert.Contains("could not all be read", EntraWriteGate.CheckDevice(Device(people: EntraWriteGate.MaxDevicePeople + 1), enable));
        }
        // Nobody registered: there is no one to read, so it is switched off but never on.
        Assert.Null(EntraWriteGate.CheckDevice(Device(people: 0), enable: false));
        Assert.Contains("nobody is registered", EntraWriteGate.CheckDevice(Device(people: 0), enable: true));

        Assert.Null(EntraWriteGate.CheckDevicePerson(Account(), eligibleForRole: false));
        Assert.Contains("could not be read", EntraWriteGate.CheckDevicePerson(null, false));
        Assert.Contains("registered to an administrator", EntraWriteGate.CheckDevicePerson(Account(role: true), false));
        Assert.Contains("registered to an administrator", EntraWriteGate.CheckDevicePerson(Account(roleGroup: true), false));
        Assert.Contains("registered to an administrator", EntraWriteGate.CheckDevicePerson(Account(), eligibleForRole: true));
    }

    [Fact]
    public void Only_switching_on_or_off_takes_a_device_and_the_device_is_read_before_anything_is_sent()
    {
        Assert.NotNull(EntraWriteGate.Parse(Payload("Enable", cls: "device")).Payload);
        Assert.NotNull(EntraWriteGate.Parse(Payload("Disable", cls: "Device")).Payload);
        Assert.Contains("applies to a user account or a device, not to 'group'", Refusal(Payload("Disable", cls: "group")));
        foreach (var other in new[] { "DeleteUser", "SetManager", "ResetPassword" })
            Assert.Contains("applies to a user account, not to 'device'", Refusal(Payload(other, cls: "device")));
        Assert.Contains("applies to a user account or a group", Refusal(Payload("SetAttributes", cls: "device", extra: "\"attributes\":{\"displayName\":\"x\"}")));
        Assert.Contains("applies to a group", Refusal(Payload("DeleteGroup", cls: "device")));

        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var read = executor.IndexOf("writer.GetDeviceFactsAsync(target, ct)", StringComparison.Ordinal);
        var check = executor.IndexOf("EntraWriteGate.CheckDevice(device, enable)", StringComparison.Ordinal);
        var person = executor.IndexOf("EntraWriteGate.CheckDevicePerson(personFacts, eligible)", StringComparison.Ordinal);
        var ceiling = executor.IndexOf("DeviceCeiling.TryTake(", StringComparison.Ordinal);
        var send = executor.IndexOf("await writer.SetDeviceEnabledAsync(target, enable, ct);", StringComparison.Ordinal);
        var already = executor.IndexOf("if (deviceRefusal is null && device!.Enabled == enable)", StringComparison.Ordinal);
        Assert.True(read > 0 && check > read && person > check && already > person && ceiling > already && send > ceiling);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"writer\.SetDeviceEnabledAsync\("));

        // The writer sends one property, and a missing licence for role eligibility is the one read refusal taken as "nobody".
        var writer = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Connectors.EntraID", "EntraDirectoryWriter.cs"));
        Assert.Contains("PatchAsync(new Device { AccountEnabled = enabled }", writer);
        Assert.Contains("catch (ODataError e) when (NoRoleEligibilityHere(e))", writer);
        Assert.Contains("e.ResponseStatusCode is 400 or 403 && string.Equals(e.Error?.Code, \"AadPremiumLicenseRequired\", StringComparison.Ordinal);", writer);
    }

    // ── ENTRA-DEVICE-DELETE-01 ──

    [Fact]
    public void A_devices_record_is_deleted_only_after_it_was_switched_off_and_never_a_managed_or_an_administrators_one()
    {
        EntraDirectoryWriter.DeviceFacts Off(string? os = "Windows", string? trust = "AzureAd", bool synced = false, string? profile = "RegisteredDevice",
            int people = 1, bool unread = false, bool? enabled = false, bool? managed = false) =>
            Device(os, trust, synced, profile, people, unread) with { Enabled = enabled, IsManaged = managed, LastSignIn = Now.AddDays(-45) };
        var now = Now;

        Assert.Null(EntraWriteGate.CheckDeviceDelete(Off(), now));
        Assert.Null(EntraWriteGate.CheckDeviceDelete(Off(os: "iOS", managed: null), now));          // any operating system
        Assert.Null(EntraWriteGate.CheckDeviceDelete(Off(people: 0), now));                          // a leaver's device has nobody on it
        Assert.Contains("was not found", EntraWriteGate.CheckDeviceDelete(null, now));
        Assert.Contains("still switched on", EntraWriteGate.CheckDeviceDelete(Off(enabled: true), now));
        Assert.Contains("still switched on", EntraWriteGate.CheckDeviceDelete(Off(enabled: null), now));   // not known to be off
        Assert.Contains("still manages this device", EntraWriteGate.CheckDeviceDelete(Off(managed: true), now));
        Assert.Contains("Windows Autopilot", EntraWriteGate.CheckDeviceDelete(Off() with { EnrolledForSetup = true }, now));
        Assert.Contains("on-premises domain", EntraWriteGate.CheckDeviceDelete(Off(trust: "ServerAd"), now));
        Assert.Contains("on-premises domain", EntraWriteGate.CheckDeviceDelete(Off(synced: true), now));
        Assert.Contains("not a person's registered device", EntraWriteGate.CheckDeviceDelete(Off(profile: "Printer"), now));
        Assert.Contains("could not all be read", EntraWriteGate.CheckDeviceDelete(Off(unread: true), now));
        // Security review: the one condition IdentityCenter cannot bring about. Switched off a moment ago is not stale.
        Assert.Contains("nobody has signed in on for 30 days", EntraWriteGate.CheckDeviceDelete(Off() with { LastSignIn = now.AddDays(-29) }, now));
        Assert.Contains("nobody has signed in on for 30 days", EntraWriteGate.CheckDeviceDelete(Off() with { LastSignIn = null }, now));
        Assert.Null(EntraWriteGate.CheckDeviceDelete(Off() with { LastSignIn = now.AddDays(-31) }, now));
        Assert.Contains("Delete it in Microsoft Entra", EntraWriteGate.CheckDevicePerson(Account(role: true), false, deleting: true));
        Assert.Contains("Delete it in Microsoft Entra", EntraWriteGate.CheckDevicePerson(null, false, deleting: true));
        Assert.Null(EntraWriteGate.CheckDevicePerson(Account(), false, deleting: true));

        Assert.NotNull(EntraWriteGate.Parse(Payload("DeleteDevice", cls: "device")).Payload);
        Assert.Contains("applies to a device, not to 'user'", Refusal(Payload("DeleteDevice")));
        Assert.Contains("applies to a group", Refusal(Payload("DeleteGroup", cls: "device")));
        Assert.False(EntraWriteGate.IsPrivileged(EntraWriteGate.OpDeleteDevice));
        Assert.False(EntraWriteGate.IsAccountRemoval(EntraWriteGate.OpDeleteDevice));

        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var sw = executor.IndexOf("if (op == EntraWriteGate.OpDeleteDevice && !await _switch.IsOnAsync(EntraWriteSwitch.DeviceRemoval))", StringComparison.Ordinal);
        var credential = executor.IndexOf("EntraDirectoryWriter.CreateAsync(_protector", StringComparison.Ordinal);
        var check = executor.IndexOf("EntraWriteGate.CheckDeviceDelete(device, DateTimeOffset.UtcNow)", StringComparison.Ordinal);
        var person = executor.IndexOf("EntraWriteGate.CheckDevicePerson(personFacts, eligible, deleting: true)", StringComparison.Ordinal);
        var day = executor.IndexOf("DeviceDeleteDayCeiling.TryTake(", StringComparison.Ordinal);
        var ceiling = executor.IndexOf("DeviceDeleteCeiling.TryTake(", StringComparison.Ordinal);
        var send = executor.IndexOf("await writer.DeleteDeviceAsync(target, ct);", StringComparison.Ordinal);
        Assert.True(sw > 0 && credential > sw && check > credential && person > check && day > person && ceiling > day && send > ceiling);
        var writer = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Connectors.EntraID", "EntraDirectoryWriter.cs"));
        Assert.Contains("\"approximateLastSignInDateTime\", \"physicalIds\", \"mdmAppId\"", writer);
        Assert.Contains("p.Contains(\"[ZTDID]\", StringComparison.OrdinalIgnoreCase)", writer);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"writer\.DeleteDeviceAsync\("));
        // Every read of what the account check cannot see goes through the one that leaves an audit line.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"writer\.GetRemovalFactsAsync\("));
    }

    // ── ENTRA-GROUP-OWNERS-01 ──

    [Fact]
    public void A_groups_owners_are_changed_behind_the_second_switch_and_never_on_a_group_that_can_hold_admin_roles()
    {
        var (add, _) = EntraWriteGate.Parse(Payload("AddOwner", cls: "group", extra: "\"ownerObjectGuid\":\"" + ManagerId + "\""));
        Assert.NotNull(add);
        Assert.True(EntraWriteGate.IsPrivileged(add!.Operation!));
        Assert.Contains("cannot own itself", Refusal(Payload("AddOwner", cls: "group", extra: "\"ownerObjectGuid\":\"" + UserId + "\"")));
        Assert.Contains("ownerObjectGuid is not a valid id", Refusal(Payload("RemoveOwner", cls: "group")));
        // A group has no client secret, and a device has no owners to change from here.
        Assert.Contains("applies to an application or a service principal", Refusal(Payload("RemoveCredential", cls: "group", extra: "\"keyId\":\"" + ManagerId + "\"")));
        Assert.Contains("applies to an application, a service principal or a group", Refusal(Payload("AddOwner", cls: "device", extra: "\"ownerObjectGuid\":\"" + ManagerId + "\"")));

        Assert.Null(EntraWriteGate.CheckGroupOwnerChange(new EntraDirectoryWriter.GroupFacts("Sales", null, false, false)));
        Assert.Null(EntraWriteGate.CheckGroupOwnerChange(new EntraDirectoryWriter.GroupFacts("Sales", false, true, false)));   // a group filled by rule still has owners
        Assert.Contains("was not found", EntraWriteGate.CheckGroupOwnerChange(null));
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckGroupOwnerChange(new EntraDirectoryWriter.GroupFacts("Admins", true, false, false)));
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckGroupOwnerChange(new EntraDirectoryWriter.GroupFacts("Sales", null, false, true)));

        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        // The group is read, and the new owner is read, before anything is sent.
        var check = executor.IndexOf("EntraWriteGate.CheckGroupOwnerChange(group)", StringComparison.Ordinal);
        Assert.True(check > 0 && check < executor.IndexOf("await writer.AddGroupOwnerAsync(target, groupOwner, ct)", StringComparison.Ordinal));
        Assert.Contains("EntraWriteGate.CheckOwner(await writer.GetOwnerFactsAsync(groupOwner, ct))", executor);
    }

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    // ── ENTRA-FIRST-SIGN-IN-01: the first password of an account that has never been used ──

    private static readonly DateTimeOffset FirstNow = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private static EntraDirectoryWriter.FirstUseFacts Unused(bool? enabled = false, double madeDaysAgo = 2, double? passwordSetMinutesAfter = 0.05) =>
        new(enabled, FirstNow.AddDays(-madeDaysAgo), passwordSetMinutesAfter is double m ? FirstNow.AddDays(-madeDaysAgo).AddMinutes(m) : null);

    [Fact]
    public void A_first_password_parses_only_for_a_user_account_with_a_key_to_seal_to()
    {
        var (ok, _) = EntraWriteGate.Parse(Payload("SetFirstPassword", extra: KeyJson()));
        Assert.Equal(EntraWriteGate.OpFirstPassword, ok!.Operation);
        Assert.Equal(EntraWriteGate.RecipientKeyMissing, Refusal(Payload("SetFirstPassword")));
        Assert.Contains("applies to a user account", Refusal(Payload("SetFirstPassword", cls: "group", extra: KeyJson())));
        Assert.False(EntraWriteGate.IsPrivileged(EntraWriteGate.OpFirstPassword));
        Assert.False(EntraWriteGate.IsAccountRemoval(EntraWriteGate.OpFirstPassword));
    }

    [Fact]
    public void An_account_that_is_off_made_lately_and_has_the_password_it_was_made_with_may_be_given_its_first()
    {
        Assert.Null(EntraWriteGate.CheckFirstUse(Unused(), FirstNow));
        // Entra records the two moments a little apart, either way round.
        Assert.Null(EntraWriteGate.CheckFirstUse(Unused(passwordSetMinutesAfter: 9), FirstNow));
        Assert.Null(EntraWriteGate.CheckFirstUse(Unused(passwordSetMinutesAfter: -1), FirstNow));
        Assert.Null(EntraWriteGate.CheckFirstUse(Unused(madeDaysAgo: 29.9), FirstNow));
    }

    [Fact]
    public void Anything_else_is_refused_with_its_reason_and_what_is_not_known_is_not_taken_as_so()
    {
        Assert.Equal("ApplyEntraWrite: refused: the account was not found in Entra.", EntraWriteGate.CheckFirstUse(null, FirstNow));
        const string on = "ApplyEntraWrite: refused: this account is switched on already, so its first sign-in is not handed over. Reset its password instead.";
        Assert.Equal(on, EntraWriteGate.CheckFirstUse(Unused(enabled: true), FirstNow));
        Assert.Equal(on, EntraWriteGate.CheckFirstUse(Unused(enabled: null), FirstNow));   // not said: not known to be off
        const string unknown = "ApplyEntraWrite: refused: Microsoft Entra did not say when this account was made or when its password was last set, so it is not known to be unused. Reset its password and switch it on in Microsoft Entra.";
        Assert.Equal(unknown, EntraWriteGate.CheckFirstUse(Unused(passwordSetMinutesAfter: null), FirstNow));
        Assert.Equal(unknown, EntraWriteGate.CheckFirstUse(new EntraDirectoryWriter.FirstUseFacts(false, null, FirstNow), FirstNow));
        Assert.Equal("ApplyEntraWrite: refused: this account was made more than 30 days ago, so its first sign-in is not handed over. Reset its password and switch it on in Microsoft Entra.",
            EntraWriteGate.CheckFirstUse(Unused(madeDaysAgo: 30.1), FirstNow));
        Assert.Equal("ApplyEntraWrite: refused: this account's password was set again after the account was made, so somebody may hold it. Reset its password and switch it on in Microsoft Entra.",
            EntraWriteGate.CheckFirstUse(Unused(passwordSetMinutesAfter: 11), FirstNow));
    }

    [Fact]
    public void A_first_password_has_its_own_switch_reads_everything_a_reset_reads_first_and_is_one_request()
    {
        Assert.Equal("EntraWrites.FirstSignIn.Enabled", EntraWriteSwitch.FirstSignIn.Key);
        Assert.Equal("EntraFirstSignInSwitchedOn", EntraWriteSwitch.FirstSignIn.AuditOn);
        Assert.Equal("EntraFirstSignInSwitchedOff", EntraWriteSwitch.FirstSignIn.AuditOff);
        var executor = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs")).Replace("\r\n", "\n");
        var sw = executor.IndexOf("if (op == EntraWriteGate.OpFirstPassword && !await _switch.IsOnAsync(EntraWriteSwitch.FirstSignIn))\n            return (false, EntraWriteGate.FirstSignInSwitchedOff);", StringComparison.Ordinal);
        var credential = executor.IndexOf("EntraDirectoryWriter.CreateAsync(_protector", StringComparison.Ordinal);
        Assert.True(sw > 0 && credential > sw);
        // The account, its reach and its first use are all read, in that order, before anything is sent.
        var body = executor[executor.IndexOf("case EntraWriteGate.OpFirstPassword:", StringComparison.Ordinal)..executor.IndexOf("case EntraWriteGate.OpCreateUser:", StringComparison.Ordinal)];
        var account = body.IndexOf("EntraWriteGate.CheckPasswordReset(live)", StringComparison.Ordinal);
        var reach = body.IndexOf("?? EntraWriteGate.CheckPasswordResetReach(", StringComparison.Ordinal);
        var firstUse = body.IndexOf("?? EntraWriteGate.CheckFirstUse(await writer.GetFirstUseFactsAsync(target, ct), DateTimeOffset.UtcNow);", StringComparison.Ordinal);
        var ceiling = body.IndexOf("if (!ResetCeiling.TryTake(DateTime.UtcNow))", StringComparison.Ordinal);
        var send = body.IndexOf("await writer.SetFirstPasswordAsync(target, password, ct);", StringComparison.Ordinal);
        Assert.True(account > 0 && reach > account && firstUse > reach && ceiling > firstUse && send > ceiling);
        // It leaves only sealed, the reference is dropped, and no other write is in the case.
        Assert.Contains("LastResultJson = AdAgentWriteExecutor.SealToRecipient(password, payload.RecipientPublicKeyJwk!, payload.RecipientKeyFp);", body);
        Assert.Contains("finally { password = null!; }", body);
        Assert.Equal(1, body.Split("await writer.Set").Length - 1);
        Assert.DoesNotContain("ResetPasswordAsync", body);
        Assert.DoesNotContain("SetAccountEnabledAsync", body);

        var writer = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Connectors.EntraID", "EntraDirectoryWriter.cs")).Replace("\r\n", "\n");
        Assert.Contains("AccountEnabled = true,\n            PasswordProfile = new PasswordProfile { Password = password, ForceChangePasswordNextSignIn = true }", writer);

        var page = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Pages", "Configuration.razor"));
        Assert.Contains("ReferenceEquals(choice, EntraWriteSwitch.FirstSignIn) ? \"Also hand over first sign-ins\"", page);
        Assert.Equal(3, page.Split("ReferenceEquals(choice, EntraWriteSwitch.FirstSignIn)").Length - 1);
    }
}
