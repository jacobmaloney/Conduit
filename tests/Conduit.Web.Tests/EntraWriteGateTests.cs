using Conduit.Connectors.EntraID;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ENTRA-WRITE-VIA-AGENT-01: every refusal of an Entra change that needs neither a database nor Graph, each with its
/// reason, and the cases that pass. The operation list is closed; the class must fit the operation; a group whose
/// members confer admin roles, or whose answer cannot be read, is never changed from here.
/// </summary>
public class EntraWriteGateTests
{
    private const string GroupId = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string UserId = "7c9e6679-7425-40de-944b-e07fc1f90ae7";

    private static string Payload(string operation, string? objectClass = "group", string? target = GroupId, string? member = UserId,
        int schema = 1, string? connection = "Contoso Entra")
    {
        var parts = new List<string>
        {
            $"\"schemaVersion\":{schema}",
            $"\"operation\":\"{operation}\""
        };
        if (connection != null) parts.Add($"\"sourceConnectionName\":\"{connection}\"");
        if (objectClass != null) parts.Add($"\"objectClass\":\"{objectClass}\"");
        if (target != null) parts.Add($"\"objectGuid\":\"{target}\"");
        if (member != null) parts.Add($"\"memberObjectGuid\":\"{member}\"");
        return "{" + string.Join(",", parts) + "}";
    }

    private static string Refusal(string? json)
    {
        var (p, refusal) = EntraWriteGate.Parse(json);
        Assert.Null(p);
        return refusal!;
    }

    [Theory]
    [InlineData(null, "empty payload")]
    [InlineData("", "empty payload")]
    [InlineData("{not json", "malformed payload JSON")]
    [InlineData("{\"schemaVersion\":1,\"operation\":\"Enable\",}", "malformed payload JSON")]
    public void Malformed_payloads_are_refused(string? json, string reason)
    {
        Assert.Contains(reason, Refusal(json));
    }

    [Fact]
    public void An_oversized_payload_is_refused()
    {
        Assert.Contains("exceeds 16 KB", Refusal("{\"pad\":\"" + new string('x', 17 * 1024) + "\"}"));
    }

    [Fact]
    public void Only_schema_version_1_is_accepted()
    {
        Assert.Contains("unsupported schemaVersion 2", Refusal(Payload(EntraWriteGate.OpEnable, "user", UserId, null, schema: 2)));
    }

    [Theory]
    [InlineData("SetOwner")]
    [InlineData("AddPasswordCredential")]
    [InlineData("RevokeOAuthGrant")]
    [InlineData("DeleteObject")]
    [InlineData("SetManager")]
    [InlineData("enable")]      // the operation list is exact
    [InlineData("")]
    public void Operations_outside_the_closed_list_are_refused(string op)
    {
        Assert.Contains("is not allowed", Refusal(Payload(op)));
    }

    [Fact]
    public void A_missing_connection_is_refused()
    {
        Assert.Contains("sourceConnectionName is missing", Refusal(Payload(EntraWriteGate.OpAddMember, connection: null)));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e/owners")]
    [InlineData("../groups")]
    public void A_target_that_is_not_an_id_is_refused(string id)
    {
        Assert.Contains("objectGuid is not a valid id", Refusal(Payload(EntraWriteGate.OpAddMember, target: id)));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("7c9e6679-7425-40de-944b-e07fc1f90ae7/$ref")]
    [InlineData(null)]
    public void A_member_that_is_not_an_id_is_refused(string? id)
    {
        Assert.Contains("memberObjectGuid is not a valid id", Refusal(Payload(EntraWriteGate.OpRemoveMember, member: id)));
    }

    [Fact]
    public void A_group_is_never_added_to_itself()
    {
        Assert.Contains("cannot be a member of itself", Refusal(Payload(EntraWriteGate.OpAddMember, member: GroupId)));
    }

    [Theory]
    [InlineData("AddGroupMember", "user")]
    [InlineData("RemoveGroupMember", "serviceprincipal")]
    [InlineData("AddGroupMember", null)]
    public void A_membership_change_takes_a_group(string op, string? cls)
    {
        Assert.Contains("applies to a group", Refusal(Payload(op, cls)));
    }

    [Theory]
    [InlineData("Enable", "group")]
    [InlineData("Disable", "serviceprincipal")]
    [InlineData("Disable", "application")]
    [InlineData("Enable", null)]
    public void Enable_and_disable_take_a_user_account(string op, string? cls)
    {
        Assert.Contains("applies to a user account", Refusal(Payload(op, cls, UserId, null)));
    }

    [Theory]
    [InlineData("Enable", "user")]
    [InlineData("Disable", "User")]
    public void Enable_and_disable_of_a_user_pass(string op, string cls)
    {
        var (p, refusal) = EntraWriteGate.Parse(Payload(op, cls, UserId, null));
        Assert.Null(refusal);
        Assert.Equal(op, p!.Operation);
        Assert.Equal(UserId, p.ObjectGuid);
    }

    [Theory]
    [InlineData("AddGroupMember")]
    [InlineData("RemoveGroupMember")]
    public void A_membership_change_of_a_group_passes(string op)
    {
        var (p, refusal) = EntraWriteGate.Parse(Payload(op));
        Assert.Null(refusal);
        Assert.Equal(UserId, p!.MemberObjectGuid);
    }

    // ── The live group check ────────────────────────────────────────────────────────────────

    private static EntraDirectoryWriter.GroupFacts Group(bool? roleAssignable = false, bool dynamic = false, bool onPrem = false) =>
        new("Sales", roleAssignable, dynamic, onPrem);

    [Fact]
    public void An_ordinary_group_may_be_changed()
    {
        Assert.Null(EntraWriteGate.CheckGroup(Group()));
    }

    [Fact]
    public void A_group_that_is_not_found_is_refused()
    {
        Assert.Contains("was not found in Entra", EntraWriteGate.CheckGroup(null));
    }

    [Fact]
    public void A_group_that_can_hold_admin_roles_is_refused()
    {
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckGroup(Group(roleAssignable: true)));
    }

    [Fact]
    public void A_group_Entra_reports_no_admin_role_flag_for_is_an_ordinary_group()
    {
        // The first live write (2026-12-21): Entra returned the flag absent for an ordinary group, and every membership
        // change was refused. The flag is true or absent; a group that could not be read at all never gets this far.
        Assert.Null(EntraWriteGate.CheckGroup(Group(roleAssignable: null)));
        Assert.Null(EntraWriteGate.CheckGroup(Group(roleAssignable: false)));
    }

    [Fact]
    public void A_group_read_that_fails_refuses_the_change_because_nothing_is_written_before_the_check()
    {
        var src = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var read = src.IndexOf("var facts = await writer.GetGroupFactsAsync(target, ct);", StringComparison.Ordinal);
        var write = src.IndexOf("writer.AddGroupMemberAsync(", StringComparison.Ordinal);
        Assert.True(read > 0 && write > read);
        // A thrown read lands in the catch, which reports a failure and has written nothing.
        Assert.Contains("return (false, $\"ApplyEntraWrite: {op} failed (see the Conduit agent log).\");", src);
    }

    [Fact]
    public void A_group_Entra_fills_by_rule_is_refused()
    {
        Assert.Contains("fills this group by its own rule", EntraWriteGate.CheckGroup(Group(dynamic: true)));
    }

    [Fact]
    public void A_group_synced_from_on_premises_is_refused()
    {
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckGroup(Group(onPrem: true)));
    }

    [Theory]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e\n")]
    [InlineData(" 0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("{0f8fad5b-d9cb-469f-a165-70867728950e}")]
    public void An_id_is_exact_with_nothing_before_or_after_it(string id)
    {
        Assert.False(EntraDirectoryWriter.IsValidId(id));
    }

    // ── The live account check ──────────────────────────────────────────────────────────────

    [Fact]
    public void An_ordinary_account_may_be_switched_on_or_off()
    {
        Assert.Null(EntraWriteGate.CheckAccount(new EntraDirectoryWriter.AccountFacts("John Smith", false, false)));
    }

    [Fact]
    public void An_account_that_is_not_found_is_refused()
    {
        Assert.Contains("was not found in Entra", EntraWriteGate.CheckAccount(null));
    }

    [Fact]
    public void An_account_that_holds_an_admin_role_is_refused()
    {
        Assert.Contains("holds an admin role", EntraWriteGate.CheckAccount(new EntraDirectoryWriter.AccountFacts("Admin", true, false)));
    }

    [Fact]
    public void An_account_in_a_group_that_can_hold_admin_roles_is_refused()
    {
        Assert.Contains("in a group that can be given admin roles", EntraWriteGate.CheckAccount(new EntraDirectoryWriter.AccountFacts("Admin", false, true)));
    }

    // ── The switch and the order of the checks ──────────────────────────────────────────────

    [Fact]
    public void Only_the_stored_word_true_switches_Entra_changes_on()
    {
        Assert.Equal("EntraWrites.Enabled", EntraWriteSwitch.Key);
        Assert.False(ScriptRunSwitch.IsOn(null));
        Assert.False(ScriptRunSwitch.IsOn("1"));
        Assert.True(ScriptRunSwitch.IsOn("true"));
    }

    [Fact]
    public void The_switch_is_read_before_the_payload_and_each_live_check_before_its_write()
    {
        var src = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var off = src.IndexOf("if (!await _switch.IsEnabledAsync()) return (false, EntraWriteGate.SwitchedOff);", StringComparison.Ordinal);
        var parse = src.IndexOf("EntraWriteGate.Parse(payloadJson)", StringComparison.Ordinal);
        Assert.True(off > 0 && parse > off, "the switch is read first");
        var accountCheck = src.IndexOf("EntraWriteGate.CheckAccount(account)", StringComparison.Ordinal);
        var enable = src.IndexOf("writer.SetAccountEnabledAsync(", StringComparison.Ordinal);
        Assert.True(accountCheck > 0 && enable > accountCheck, "the account is checked before it is switched");
        var groupCheck = src.IndexOf("EntraWriteGate.CheckGroup(facts)", StringComparison.Ordinal);
        var add = src.IndexOf("writer.AddGroupMemberAsync(", StringComparison.Ordinal);
        Assert.True(groupCheck > 0 && add > groupCheck, "the group is checked before a member changes");
    }

    // ---- SetAttributes ----

    private static string AttributePayload(string cls, string attributesJson) =>
        "{\"schemaVersion\":1,\"operation\":\"SetAttributes\",\"sourceConnectionName\":\"Contoso Entra\",\"objectClass\":\""
        + cls + "\",\"objectGuid\":\"" + UserId + "\",\"attributes\":" + attributesJson + "}";

    [Fact]
    public void Plain_attributes_of_an_account_pass_and_become_their_Graph_properties()
    {
        var (p, refusal) = EntraWriteGate.Parse(AttributePayload("user",
            "{\"title\":\"Estimator\",\"department\":\"\",\"physicalDeliveryOfficeName\":\"Yard 2\",\"company\":null}"));
        Assert.Null(refusal);
        var patch = EntraWriteGate.BuildPatch(false, p!.Attributes!);
        Assert.Equal("Estimator", patch["jobTitle"]);
        Assert.Null(patch["department"]);                       // an empty value clears
        Assert.Null(patch["companyName"]);
        Assert.Equal("Yard 2", patch["officeLocation"]);
        Assert.Equal(4, patch.Count);
    }

    [Theory]
    [InlineData("mobile")]
    [InlineData("telephoneNumber")]
    [InlineData("mobilePhone")]
    [InlineData("businessPhones")]
    public void A_phone_that_can_receive_a_password_reset_code_is_never_changed_from_here(string name)
    {
        Assert.Contains("is not an attribute this job server changes on an account", Refusal(AttributePayload("user", "{\"" + name + "\":\"555-0100\"}")));
        Assert.DoesNotContain(name, EntraDirectoryWriter.UserPropertyNames);
    }

    [Theory]
    [InlineData("{\"displayName\":\"   \"}", "a display name cannot be emptied")]
    [InlineData("{\"displayName\":\"Sam\\u202EnimdA\"}", "holds a character that is not shown")]
    [InlineData("{\"title\":\"a\\u200Bb\"}", "holds a character that is not shown")]
    public void A_name_made_to_pass_for_another_is_refused(string attributesJson, string reason)
    {
        Assert.Contains(reason, Refusal(AttributePayload("user", attributesJson)));
    }

    [Theory]
    [InlineData("userPrincipalName")]
    [InlineData("mail")]
    [InlineData("sAMAccountName")]
    [InlineData("mailNickname")]
    [InlineData("proxyAddresses")]
    [InlineData("accountEnabled")]
    [InlineData("passwordProfile")]
    [InlineData("description")]
    [InlineData("jobTitle")]            // the Graph name is not the name IdentityCenter sends
    [InlineData("")]
    public void An_account_attribute_outside_the_list_is_refused_by_name(string name)
    {
        var refusal = Refusal(AttributePayload("user", "{\"" + name + "\":\"x\"}"));
        Assert.Contains("'" + name + "' is not an attribute this job server changes on an account", refusal);
    }

    [Theory]
    [InlineData("mail")]
    [InlineData("groupTypes")]
    [InlineData("isAssignableToRole")]
    [InlineData("membershipRule")]
    [InlineData("title")]
    public void A_group_attribute_outside_the_list_is_refused_by_name(string name)
    {
        var refusal = Refusal(AttributePayload("group", "{\"" + name + "\":\"x\"}"));
        Assert.Contains("'" + name + "' is not an attribute this job server changes on a group", refusal);
    }

    [Fact]
    public void A_group_takes_its_name_and_description()
    {
        var (p, refusal) = EntraWriteGate.Parse(AttributePayload("group", "{\"displayName\":\"Estimating\",\"description\":\"\"}"));
        Assert.Null(refusal);
        var patch = EntraWriteGate.BuildPatch(true, p!.Attributes!);
        Assert.Equal("Estimating", patch["displayName"]);
        Assert.Null(patch["description"]);
    }

    [Theory]
    [InlineData("{}", "names no attribute")]
    [InlineData("null", "names no attribute")]
    [InlineData("{\"displayName\":\"\"}", "a display name cannot be emptied")]
    [InlineData("{\"displayName\":null}", "a display name cannot be emptied")]
    [InlineData("{\"title\":\"a\\u0007b\"}", "holds a control character")]
    [InlineData("{\"title\":\"a\\nb\"}", "holds a control character")]
    [InlineData("{\"title\":\"a\",\"TITLE\":\"b\"}", "is named twice")]
    public void A_bad_attribute_set_is_refused(string attributesJson, string reason)
    {
        Assert.Contains(reason, Refusal(AttributePayload("user", attributesJson)));
    }

    [Fact]
    public void A_value_that_is_too_long_is_refused()
    {
        var longValue = new string('x', EntraWriteGate.MaxValueLength + 1);
        Assert.Contains("longer than 256 characters", Refusal(AttributePayload("user", "{\"title\":\"" + longValue + "\"}")));
        // A description has its own, longer, limit.
        var (ok, _) = EntraWriteGate.Parse(AttributePayload("group", "{\"description\":\"" + longValue + "\"}"));
        Assert.NotNull(ok);
        Assert.Contains("longer than 1024 characters",
            Refusal(AttributePayload("group", "{\"description\":\"" + new string('x', EntraWriteGate.MaxDescriptionLength + 1) + "\"}")));
    }

    [Fact]
    public void More_attributes_than_the_limit_are_refused()
    {
        var many = string.Join(",", Enumerable.Range(0, EntraWriteGate.MaxAttributes + 1).Select(i => "\"a" + i + "\":\"x\""));
        Assert.Contains("at most 20 attributes", Refusal(AttributePayload("user", "{" + many + "}")));
    }

    [Theory]
    [InlineData("device")]
    [InlineData("application")]
    [InlineData("serviceprincipal")]
    [InlineData("")]
    public void Attributes_are_changed_on_an_account_or_a_group_only(string cls)
    {
        Assert.Contains("applies to a user account or a group", Refusal(AttributePayload(cls, "{\"displayName\":\"x\"}")));
    }

    [Fact]
    public void An_administrators_details_are_not_changed_from_here()
    {
        Assert.Null(EntraWriteGate.CheckAccountEdit(new EntraDirectoryWriter.AccountFacts("Sam", false, false)));
        Assert.Contains("was not found", EntraWriteGate.CheckAccountEdit(null));
        Assert.Contains("holds an admin role", EntraWriteGate.CheckAccountEdit(new EntraDirectoryWriter.AccountFacts("Sam", true, false)));
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckAccountEdit(new EntraDirectoryWriter.AccountFacts("Sam", false, true)));
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckAccountEdit(new EntraDirectoryWriter.AccountFacts("Sam", false, false, true)));
    }

    [Fact]
    public void A_group_that_can_hold_admin_roles_or_is_synced_is_not_renamed_from_here()
    {
        Assert.Null(EntraWriteGate.CheckGroupEdit(new EntraDirectoryWriter.GroupFacts("G", null, false, false)));
        // A group Entra fills by rule keeps its own name and description: only its members are Entra's.
        Assert.Null(EntraWriteGate.CheckGroupEdit(new EntraDirectoryWriter.GroupFacts("G", false, true, false)));
        Assert.Contains("was not found", EntraWriteGate.CheckGroupEdit(null));
        Assert.Contains("can be given admin roles", EntraWriteGate.CheckGroupEdit(new EntraDirectoryWriter.GroupFacts("G", true, false, false)));
        Assert.Contains("synced from on-premises", EntraWriteGate.CheckGroupEdit(new EntraDirectoryWriter.GroupFacts("G", null, false, true)));
    }

    [Fact]
    public void Every_property_the_gate_maps_to_is_one_the_writer_takes_and_no_other()
    {
        Assert.Equal(EntraDirectoryWriter.UserPropertyNames.OrderBy(x => x), EntraWriteGate.UserAttributes.Values.OrderBy(x => x));
        Assert.Equal(EntraDirectoryWriter.GroupPropertyNames.OrderBy(x => x), EntraWriteGate.GroupAttributes.Values.OrderBy(x => x));
    }

    [Fact]
    public void The_writer_refuses_a_property_outside_its_own_list()
    {
        var bad = new Dictionary<string, object?> { ["userPrincipalName"] = "x@example.com" };
        var ex = Assert.Throws<EntraWriteRejectedException>(() => EntraDirectoryWriter.CheckedPatch(bad, EntraDirectoryWriter.UserPropertyNames));
        Assert.Contains("'userPrincipalName' is not a property", ex.Message);
        Assert.Throws<EntraWriteRejectedException>(() =>
            EntraDirectoryWriter.CheckedPatch(new Dictionary<string, object?>(), EntraDirectoryWriter.UserPropertyNames));
    }

    [Fact]
    public async Task A_cleared_value_reaches_Graph_as_null()
    {
        // What is asserted is the request body itself: a clear that was silently dropped would leave the old value in Entra.
        var patch = new Dictionary<string, object?> { ["jobTitle"] = "Estimator", ["department"] = null };
        var user = new Microsoft.Graph.Models.User { AdditionalData = EntraDirectoryWriter.CheckedPatch(patch, EntraDirectoryWriter.UserPropertyNames) };
        using var writer = new Microsoft.Kiota.Serialization.Json.JsonSerializationWriter();
        writer.WriteObjectValue(null, user);
        using var reader = new StreamReader(writer.GetSerializedContent());
        var json = await reader.ReadToEndAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("Estimator", doc.RootElement.GetProperty("jobTitle").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, doc.RootElement.GetProperty("department").ValueKind);
        Assert.False(doc.RootElement.TryGetProperty("accountEnabled", out _));
    }

    [Fact]
    public void The_live_check_runs_before_attributes_are_sent()
    {
        var source = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "Conduit.Web", "Services", "EntraAgentWriteExecutor.cs"));
        var arm = source.IndexOf("case EntraWriteGate.OpSetAttributes:", StringComparison.Ordinal);
        Assert.True(arm > 0);
        var check = source.IndexOf("EntraWriteGate.CheckAccountEdit(live)", arm, StringComparison.Ordinal);
        var groupCheck = source.IndexOf("EntraWriteGate.CheckGroupEdit(live)", arm, StringComparison.Ordinal);
        var send = source.IndexOf("writer.SetUserAttributesAsync", arm, StringComparison.Ordinal);
        var groupSend = source.IndexOf("writer.SetGroupAttributesAsync", arm, StringComparison.Ordinal);
        Assert.True(check > arm && send > check, "the account is read before its attributes change");
        Assert.True(groupCheck > arm && groupSend > groupCheck, "the group is read before its attributes change");
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
