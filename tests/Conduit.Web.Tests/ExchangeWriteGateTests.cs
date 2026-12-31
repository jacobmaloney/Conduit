using System.Runtime.CompilerServices;
using System.Text.Json;
using Conduit.Connectors.EntraID;
using Conduit.Connectors.ExchangeOnline;
using Conduit.DataAccess;
using Conduit.DataAccess.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Conduit.Readers.ActiveDirectory;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// EXCHANGE-ONLINE-WRITE-01: every refusal of an Exchange Online mailbox change that needs neither a database nor
/// Exchange, each with its reason, and the cases that pass; and the order of the door, pinned in the source.
/// The people are made up, under example.com.
/// </summary>
public class ExchangeWriteGateTests
{
    private const string Mailbox = "aaaaaaaa-0000-0000-0000-000000000003";
    private const string Holder = "aaaaaaaa-0000-0000-0000-000000000002";

    private static string Payload(string operation, string? mailbox = Mailbox, string? connection = "Exchange Online", int schema = 1,
        string? address = null, bool? hidden = null, string? forwardTo = null, bool? keepCopy = null, string? accessKind = null, string? trustee = null, string? forwardToId = null,
        string? internalReply = null, string? externalReply = null)
    {
        var d = new Dictionary<string, object?> { ["schemaVersion"] = schema, ["operation"] = operation };
        if (connection != null) d["sourceConnectionName"] = connection;
        if (mailbox != null) d["mailboxObjectGuid"] = mailbox;
        if (address != null) d["address"] = address;
        if (hidden != null) d["hidden"] = hidden;
        if (forwardTo != null) d["forwardTo"] = forwardTo;
        if (keepCopy != null) d["keepCopy"] = keepCopy;
        if (accessKind != null) d["accessKind"] = accessKind;
        if (trustee != null) d["trusteeObjectGuid"] = trustee;
        if (forwardToId != null) d["forwardToObjectGuid"] = forwardToId;
        if (internalReply != null) d["internalReply"] = internalReply;
        if (externalReply != null) d["externalReply"] = externalReply;
        return JsonSerializer.Serialize(d);
    }

    [Fact]
    public void Eleven_changes_can_be_asked_for_and_three_of_them_need_the_second_switch()
    {
        Assert.Equal(new[]
        {
            "AddAddress", "RemoveAddress", "SetPrimaryAddress", "SetHiddenFromAddressLists", "SetForwarding", "ClearForwarding", "GrantAccess", "RemoveAccess", "ConvertToShared", "SetAutoReply", "ClearAutoReply"
        }, ExchangeWriteGate.Operations);
        Assert.Equal(new[] { "GrantAccess", "RemoveAccess" }, ExchangeWriteGate.Operations.Where(ExchangeWriteGate.IsAccess));
        // Setting a forward hands a mailbox's mail to somebody, as a grant does. Clearing one does not.
        Assert.Equal(new[] { "SetForwarding", "GrantAccess", "RemoveAccess" }, ExchangeWriteGate.Operations.Where(ExchangeWriteGate.NeedsSecondSwitch));
        Assert.Equal(new[] { "SetForwarding", "GrantAccess" }, ExchangeWriteGate.Operations.Where(ExchangeWriteGate.IsHandover));
        Assert.Equal(30, ExchangeWriteGate.MaxHandoversPerHour);
        Assert.Equal(new[] { "AddAddress", "RemoveAddress", "SetPrimaryAddress" }, ExchangeWriteGate.Operations.Where(ExchangeWriteGate.IsAddressChange));
        Assert.Equal("ApplyExchangeWrite", ExchangeWriteGate.CommandType);
    }

    [Fact]
    public void A_well_formed_change_of_each_kind_passes_with_its_ids_in_one_form()
    {
        var (add, addRefusal) = ExchangeWriteGate.Parse(Payload("AddAddress", mailbox: Mailbox.ToUpperInvariant(), address: " m.jones@example.com "));
        Assert.Null(addRefusal);
        Assert.Equal(Mailbox, add!.MailboxObjectGuid);
        Assert.Equal("m.jones@example.com", add.Address);

        Assert.NotNull(ExchangeWriteGate.Parse(Payload("RemoveAddress", address: "m.jones@example.com")).Payload);
        Assert.NotNull(ExchangeWriteGate.Parse(Payload("SetPrimaryAddress", address: "m.jones@example.com")).Payload);
        Assert.Equal(true, ExchangeWriteGate.Parse(Payload("SetHiddenFromAddressLists", hidden: true)).Payload!.Hidden);
        Assert.Equal("mary.elsewhere@example.net", ExchangeWriteGate.Parse(Payload("SetForwarding", forwardTo: " mary.elsewhere@example.net", keepCopy: false)).Payload!.ForwardTo);
        Assert.NotNull(ExchangeWriteGate.Parse(Payload("ClearForwarding")).Payload);

        var (grant, _) = ExchangeWriteGate.Parse(Payload("GrantAccess", accessKind: "FullAccess", trustee: Holder));
        Assert.Equal(Holder, grant!.TrusteeObjectGuid);
        Assert.NotNull(ExchangeWriteGate.Parse(Payload("RemoveAccess", accessKind: "SendOnBehalf", trustee: Holder)).Payload);
    }

    public static TheoryData<string?, string> Refused => new()
    {
        { null, "carried nothing" },
        { "", "carried nothing" },
        { "{ not json", "could not be read" },
        { "null", "could not be read" },
        { Payload("AddAddress", schema: 2, address: "a@example.com"), "version this job server does not know" },
        { Payload("AddAddress", connection: null, address: "a@example.com"), "names no connection" },
        { Payload("AddAddress", connection: new string('c', 257), address: "a@example.com"), "names no connection" },
        { Payload("AddAddress", connection: "Exchange\nOnline", address: "a@example.com"), "names no connection" },
        { Payload("AddAddress", connection: new string('c', 9000), address: "a@example.com"), "larger than any change" },
        { Payload("DeleteMailbox"), "not a change this job server makes" },
        { Payload("Set-Mailbox"), "not a change this job server makes" },
        { Payload("AddAddress", mailbox: "mary.jones@example.com", address: "a@example.com"), "mailbox is not named by its Microsoft Entra object id" },
        { Payload("AddAddress", mailbox: null, address: "a@example.com"), "mailbox is not named by its Microsoft Entra object id" },
        { Payload("AddAddress", address: "not an address"), "not an e-mail address" },
        { Payload("AddAddress", address: "smtp:a@example.com"), "not an e-mail address" },
        { Payload("AddAddress", address: "a@example.com;b@example.com"), "not an e-mail address" },
        { Payload("RemoveAddress"), "not an e-mail address" },
        { Payload("SetHiddenFromAddressLists"), "hidden or shown was not said" },
        { Payload("SetForwarding", forwardTo: "nobody"), "forwarding address is not an e-mail address" },
        { Payload("SetForwarding"), "forwarding address is not an e-mail address" },
        // Version 2 is a forward that says whose address it goes to, whole or not at all; no other version is known.
        { Payload("SetForwarding", schema: 2, forwardTo: "mary.elsewhere@example.com"), "does not say whose address mail is forwarded to" },
        { Payload("SetForwarding", schema: 2, forwardTo: "mary.elsewhere@example.com", forwardToId: ""), "account mail is forwarded to is not named" },
        { Payload("SetForwarding", forwardTo: "mary.elsewhere@example.com", forwardToId: "mary.jones@example.com"), "account mail is forwarded to is not named" },
        { Payload("SetForwarding", schema: 2, forwardTo: "mary.elsewhere@example.com", forwardToId: Mailbox), "not forwarded to itself" },
        { Payload("SetForwarding", schema: 3, forwardTo: "mary.elsewhere@example.com", forwardToId: Holder), "version this job server does not know" },
        { Payload("GrantAccess", schema: 2, accessKind: "FullAccess", trustee: Holder), "version this job server does not know" },
        { Payload("GrantAccess", accessKind: "Owner", trustee: Holder), "kind of access is not one of" },
        { Payload("GrantAccess", trustee: Holder), "kind of access is not one of" },
        { Payload("GrantAccess", accessKind: "FullAccess", trustee: "mary.jones@example.com"), "other account is not named" },
        { Payload("GrantAccess", accessKind: "FullAccess"), "other account is not named" },
        { Payload("GrantAccess", accessKind: "FullAccess", trustee: Mailbox), "not given access to itself" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_change_that_is_not_shaped_as_it_must_be_is_refused_with_its_reason(string? payloadJson, string reason)
    {
        var (payload, refusal) = ExchangeWriteGate.Parse(payloadJson);

        Assert.Null(payload);
        Assert.StartsWith("ApplyExchangeWrite: refused: ", refusal);
        Assert.Contains(reason, refusal);
    }

    [Theory]
    [InlineData("GrantAccess", "FullAccess", ExchangeMailboxWrite.GrantFullAccess)]
    [InlineData("RemoveAccess", "FullAccess", ExchangeMailboxWrite.RemoveFullAccess)]
    [InlineData("GrantAccess", "SendAs", ExchangeMailboxWrite.GrantSendAs)]
    [InlineData("RemoveAccess", "SendAs", ExchangeMailboxWrite.RemoveSendAs)]
    [InlineData("GrantAccess", "SendOnBehalf", ExchangeMailboxWrite.GrantSendOnBehalf)]
    [InlineData("RemoveAccess", "SendOnBehalf", ExchangeMailboxWrite.RemoveSendOnBehalf)]
    public void Each_access_change_is_one_operation_of_the_write_script(string operation, string kind, string scriptOperation) =>
        Assert.Equal(scriptOperation, ExchangeWriteGate.ScriptOperationFor(operation, kind));

    [Fact]
    public void An_address_change_uses_the_one_address_list_rule()
    {
        Assert.Equal(AddressListChangeKind.Add, ExchangeWriteGate.KindOf("AddAddress"));
        Assert.Equal(AddressListChangeKind.Remove, ExchangeWriteGate.KindOf("RemoveAddress"));
        Assert.Equal(AddressListChangeKind.MakePrimary, ExchangeWriteGate.KindOf("SetPrimaryAddress"));

        var executor = Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs");
        Assert.Contains("AddressListChange.Apply(now.Addresses, ExchangeWriteGate.KindOf(op), payload.Address)", executor);
        // The new list is written only against the list it was worked out from, and never from a list with no primary.
        Assert.Contains("ExchangeMailboxWrite.AddressesOf(mailbox, outcome.NewList, now.Addresses)", executor);
        Assert.Contains("if (now.Addresses.Count(a => a.StartsWith(\"SMTP:\", StringComparison.Ordinal)) != 1)", executor);
        // The whole new list is written, worked out from the list read a moment before; a no-op writes nothing.
        Assert.Contains("writer.RunAsync(ExchangeMailboxWrite.ReadOf(mailbox), ct)", executor);
        Assert.Contains("result = now;   // the list already shows the change: nothing is written", executor);
    }

    [Fact]
    public void The_answer_carries_the_mailbox_as_Exchange_reported_it_afterwards()
    {
        var json = ExchangeWriteGate.ResultJson(new ExchangeMailboxWriteResult(
            true, null, new[] { "SMTP:mary.jones@example.com", "smtp:m.jones@example.com" }, "mary.jones@example.com", false, "mary.elsewhere@example.com", null, true));
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(2, doc.RootElement.GetProperty("proxyAddresses").GetArrayLength());
        Assert.Equal("mary.jones@example.com", doc.RootElement.GetProperty("primarySmtpAddress").GetString());
        Assert.False(doc.RootElement.GetProperty("hiddenFromAddressListsEnabled").GetBoolean());
        Assert.Equal("mary.elsewhere@example.com", doc.RootElement.GetProperty("forwardingSmtpAddress").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("forwardingAddress").ValueKind);
        Assert.True(doc.RootElement.GetProperty("deliverToMailboxAndForward").GetBoolean());
    }

    // ─── the switches, decided before anything is looked up ──────────────

    [Fact]
    public void With_the_first_switch_off_nothing_is_admitted_and_the_payload_is_not_even_read()
    {
        foreach (var payload in new[] { Payload("AddAddress", address: "m.jones@example.com"), "{ not json", null, Payload("GrantAccess", accessKind: "FullAccess", trustee: Holder) })
        {
            var (admitted, refusal) = ExchangeWriteGate.Admit(changesOn: false, accessOn: true, payload);
            Assert.Null(admitted);
            Assert.Equal(ExchangeWriteGate.SwitchedOff, refusal);
        }
    }

    [Theory]
    [InlineData("GrantAccess")]
    [InlineData("RemoveAccess")]
    [InlineData("SetForwarding")]
    public void With_the_second_switch_off_access_and_a_forward_are_refused(string operation)
    {
        var payload = Payload(operation, accessKind: "FullAccess", trustee: Holder, forwardTo: "mary.elsewhere@example.com");

        var (admitted, refusal) = ExchangeWriteGate.Admit(changesOn: true, accessOn: false, payload);
        Assert.Null(admitted);
        Assert.Equal(ExchangeWriteGate.AccessSwitchedOff, refusal);

        Assert.NotNull(ExchangeWriteGate.Admit(changesOn: true, accessOn: true, payload).Payload);
    }

    [Fact]
    public void With_the_second_switch_off_the_plain_changes_are_still_admitted()
    {
        Assert.NotNull(ExchangeWriteGate.Admit(true, false, Payload("AddAddress", address: "m.jones@example.com")).Payload);
        Assert.NotNull(ExchangeWriteGate.Admit(true, false, Payload("SetHiddenFromAddressLists", hidden: true)).Payload);
        // MAILBOX-TO-SHARED-01: converting hands the mail to nobody, so the first switch is enough; and it is refused with it off.
        Assert.NotNull(ExchangeWriteGate.Admit(true, false, Payload("ConvertToShared")).Payload);
        Assert.Equal(ExchangeWriteGate.SwitchedOff, ExchangeWriteGate.Admit(false, true, Payload("ConvertToShared")).Refusal);
        // AUTO-REPLY-01: an automatic reply answers mail and hands it to nobody, so the first switch is enough.
        var reply = ExchangeWriteGate.Admit(true, false, Payload("SetAutoReply", internalReply: "Mary Jones has left. Write to the office."));
        Assert.Equal(("Mary Jones has left. Write to the office.", "Mary Jones has left. Write to the office."), (reply.Payload!.InternalReply, reply.Payload.ExternalReply));   // outside says the same when the command does not
        Assert.Equal("Write to us.", ExchangeWriteGate.Admit(true, false, Payload("SetAutoReply", internalReply: "Gone.", externalReply: "Write to us.")).Payload!.ExternalReply);
        Assert.Equal(ExchangeWriteGate.SwitchedOff, ExchangeWriteGate.Admit(false, true, Payload("SetAutoReply", internalReply: "Gone.")).Refusal);
        Assert.Equal(ExchangeWriteGate.Refused("the automatic reply inside the organisation is empty."), ExchangeWriteGate.Admit(true, true, Payload("SetAutoReply")).Refusal);
        Assert.Equal(ExchangeWriteGate.Refused("the automatic reply inside the organisation is longer than 2000 characters."),
            ExchangeWriteGate.Admit(true, true, Payload("SetAutoReply", internalReply: new string('a', 2001))).Refusal);
        // AUTO-REPLY-OFF-01: switching a reply off needs the first switch and nothing else, and carries no words.
        Assert.NotNull(ExchangeWriteGate.Admit(true, false, Payload("ClearAutoReply")).Payload);
        Assert.Equal(ExchangeWriteGate.SwitchedOff, ExchangeWriteGate.Admit(false, true, Payload("ClearAutoReply")).Refusal);
        Assert.Equal("the automatic reply switched off", ExchangeWriteGate.AuditDetail(ExchangeWriteGate.Parse(Payload("ClearAutoReply")).Payload!));
        // The audit line says how long the replies are, never their words.
        Assert.Equal("an automatic reply of 5 characters inside, 12 outside", ExchangeWriteGate.AuditDetail(ExchangeWriteGate.Parse(Payload("SetAutoReply", internalReply: "Gone.", externalReply: "Write to us.")).Payload!));
        Assert.NotNull(ExchangeWriteGate.Admit(true, false, Payload("ClearForwarding")).Payload);
    }

    private sealed class NoGuard : IExchangeAccountGuard
    {
        public int Asked;
        public Task<ExchangeAccountLook> LookAsync(string mailboxId, string? holderId, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(new ExchangeAccountLook(false, null, null));
        }
    }

    private sealed class CountingShell : IExchangeOnlineShell
    {
        public int Calls;
        public Task<ExchangeShellRun> RunReadAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken) { Calls++; return Task.FromResult(new ExchangeShellRun(false, null, false, "", "")); }
        public Task<ExchangeShellRun> RunWriteAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken) { Calls++; return Task.FromResult(new ExchangeShellRun(false, null, false, "", "")); }
    }

    [Fact]
    public async Task The_executor_run_with_a_switch_that_cannot_be_read_refuses_and_touches_nothing()
    {
        // Not a connection string at all: every read of the setting throws at once, which the switch reads as off.
        var settings = new SystemConfigurationService(new SystemConfigurationRepository(new DatabaseConfig { ConnectionString = "this is not a connection string" }));
        var writeSwitch = new ExchangeOnlineWriteSwitch(settings, new OpenAccessState(null!, NullLogger<OpenAccessState>.Instance), NullLogger<ExchangeOnlineWriteSwitch>.Instance);
        var shell = new CountingShell();
        var guard = new NoGuard();
        // No credential store and no repositories: reaching for any of them would throw, and the message would differ.
        var executor = new ExchangeAgentWriteExecutor(null!, null!, null!, writeSwitch, shell, guard, NullLoggerFactory.Instance, null!);

        var (ok, message) = await executor.ExecuteAsync(Guid.NewGuid(), Payload("GrantAccess", accessKind: "FullAccess", trustee: Holder), CancellationToken.None);

        Assert.False(ok);
        Assert.Equal(ExchangeWriteGate.SwitchedOff, message);
        Assert.Equal(0, shell.Calls);
        Assert.Equal(0, guard.Asked);
        Assert.Null(executor.LastResultJson);
    }

    // ─── whose mailbox it is ──────────────────────────────────────────────

    [Fact]
    public void An_administrators_mailbox_is_never_changed_and_an_account_Entra_does_not_know_is_refused()
    {
        Assert.Equal(ExchangeWriteGate.NoDirectory, ExchangeWriteGate.CheckMailboxAccount(null));
        Assert.Contains("holds an admin role", ExchangeWriteGate.CheckMailboxAccount(new EntraDirectoryWriter.AccountFacts("Mary Jones", HoldsAdminRole: true, InAdminRoleGroup: false)));
        // Eligible, not active: holds nothing at this moment and is refused all the same.
        Assert.Contains("can switch an admin role on for itself", ExchangeWriteGate.CheckMailboxAccount(new EntraDirectoryWriter.AccountFacts("Mary Jones", false, false), eligibleForRole: true));
        Assert.Contains("group that can be given admin roles", ExchangeWriteGate.CheckMailboxAccount(new EntraDirectoryWriter.AccountFacts("Mary Jones", false, InAdminRoleGroup: true)));
        Assert.Contains("synced from on-premises", ExchangeWriteGate.CheckMailboxAccount(new EntraDirectoryWriter.AccountFacts("Mary Jones", false, false, SyncedFromOnPremises: true)));
        Assert.Null(ExchangeWriteGate.CheckMailboxAccount(new EntraDirectoryWriter.AccountFacts("Mary Jones", false, false)));
        // A shared mailbox's own account is switched off: that is no reason to refuse it.
        Assert.Null(ExchangeWriteGate.CheckMailboxAccount(new EntraDirectoryWriter.AccountFacts("Sales", false, false, false, Enabled: false)));
    }

    [Fact]
    public void A_mailbox_is_given_only_to_an_enabled_member_user()
    {
        Assert.Contains("no such user was found", ExchangeWriteGate.CheckHolder(null));
        Assert.Contains("guest", ExchangeWriteGate.CheckHolder(new EntraDirectoryWriter.OwnerFacts("Guest", Enabled: true, IsMember: false)));
        Assert.Contains("switched-off", ExchangeWriteGate.CheckHolder(new EntraDirectoryWriter.OwnerFacts("Mary Jones", Enabled: false, IsMember: true)));
        Assert.Null(ExchangeWriteGate.CheckHolder(new EntraDirectoryWriter.OwnerFacts("Mary Jones", true, true)));
    }

    [Fact]
    public void Mail_is_forwarded_to_a_named_account_only_when_it_is_an_enabled_member_user()
    {
        Assert.Contains("not a user account in this organisation", ExchangeWriteGate.CheckForwardTarget(null));
        Assert.Contains("guest", ExchangeWriteGate.CheckForwardTarget(new EntraDirectoryWriter.OwnerFacts("Guest", Enabled: true, IsMember: false)));
        Assert.Contains("switched-off", ExchangeWriteGate.CheckForwardTarget(new EntraDirectoryWriter.OwnerFacts("Mary Jones", Enabled: false, IsMember: true)));
        Assert.Null(ExchangeWriteGate.CheckForwardTarget(new EntraDirectoryWriter.OwnerFacts("Mary Jones", true, true)));

        // Who is looked up: the holder of an access given, the account a forward names, and nobody for anything else.
        string? Other(string json) => ExchangeWriteGate.OtherAccount(ExchangeWriteGate.Parse(json).Payload!);
        foreach (var version in new[] { 1, 2 })
            Assert.Equal(Holder, Other(Payload("SetForwarding", schema: version, forwardTo: "mary.elsewhere@example.com", forwardToId: Holder.ToUpperInvariant())));
        Assert.Null(Other(Payload("SetForwarding", forwardTo: "mary.elsewhere@example.com")));
        Assert.Equal(Holder, Other(Payload("GrantAccess", accessKind: "FullAccess", trustee: Holder)));
        Assert.Null(Other(Payload("RemoveAccess", accessKind: "FullAccess", trustee: Holder)));
        // It reaches the script, which reads that mailbox itself.
        Assert.Contains("ExchangeMailboxWrite.ForwardingOf(mailbox, payload.ForwardTo!, payload.KeepCopy ?? true, payload.ForwardToObjectGuid)", Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs"));
        Assert.Contains("ExchangeWriteGate.OtherAccount(payload) is not null ? ExchangeWriteGate.CheckForwardTarget(look.Holder) : null", Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs"));
    }

    [Fact]
    public void The_account_is_checked_after_the_switches_and_before_the_ceiling_and_before_Exchange_is_reached()
    {
        var executor = Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs").Replace("\r\n", "\n");
        var body = executor[executor.IndexOf("public async Task<(bool Success, string Message)> ExecuteAsync", StringComparison.Ordinal)..];

        var admit = body.IndexOf("ExchangeWriteGate.Admit(changes, access, payloadJson)", StringComparison.Ordinal);
        var credential = body.IndexOf("_credentialMap.GetTenantIdByNameAsync(connection)", StringComparison.Ordinal);
        var systemType = body.IndexOf("string.Equals(mapped.SystemType, ExchangeOnlineAdapter.Type, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal);
        var look = body.IndexOf("await _guard.LookAsync(mailbox, ExchangeWriteGate.OtherAccount(payload), ct)", StringComparison.Ordinal);
        var unread = body.IndexOf("return Refuse(commandId, op, mailbox, connection, asked, ExchangeWriteGate.DirectoryUnread);", StringComparison.Ordinal);
        var ceiling = body.IndexOf("if (ExchangeWriteGate.IsHandover(op) && !HandoverCeiling.TryTake(DateTime.UtcNow))", StringComparison.Ordinal);
        var writer = body.IndexOf("ExchangeOnlineMailboxWriter.Create(", StringComparison.Ordinal);

        Assert.True(admit > 0 && admit < credential && credential < systemType && systemType < look && look < unread && unread < ceiling && ceiling < writer);
        // Only one place builds a writer, and only one reads the switch.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, @"ExchangeOnlineMailboxWriter\.Create\("));
        // What Exchange itself said goes to the log, never into the answer: the answer is the writer's fixed sentence.
        Assert.Contains("return (false, \"ApplyExchangeWrite: \" + said);", body);
        Assert.DoesNotContain("+ result.Detail", body);
        Assert.DoesNotContain("payloadJson", body[(admit + 60)..]);
    }

    [Fact]
    public void The_audit_line_says_what_was_asked_for()
    {
        T P<T>(Func<ApplyExchangeWritePayload, T> read, string json) => read(ExchangeWriteGate.Parse(json).Payload!);
        Assert.Equal("address m.jones@example.com", P(ExchangeWriteGate.AuditDetail, Payload("AddAddress", address: "m.jones@example.com")));
        Assert.Equal("hidden", P(ExchangeWriteGate.AuditDetail, Payload("SetHiddenFromAddressLists", hidden: true)));
        Assert.Equal("to a shared mailbox", P(ExchangeWriteGate.AuditDetail, Payload("ConvertToShared")));
        Assert.Equal("to mary.elsewhere@example.com, no copy kept", P(ExchangeWriteGate.AuditDetail, Payload("SetForwarding", forwardTo: "mary.elsewhere@example.com", keepCopy: false)));
        Assert.Equal("to mary.elsewhere@example.com of " + Holder + ", copy kept", P(ExchangeWriteGate.AuditDetail, Payload("SetForwarding", schema: 2, forwardTo: "mary.elsewhere@example.com", forwardToId: Holder)));
        Assert.Equal("SendAs for " + Holder, P(ExchangeWriteGate.AuditDetail, Payload("GrantAccess", accessKind: "SendAs", trustee: Holder)));
    }

    [Fact]
    public void Both_switches_are_off_until_set_and_off_while_portal_sign_in_is_off()
    {
        var source = Source("src/Conduit.Web/Services/ExchangeOnlineWriteSwitch.cs");

        Assert.Contains("if (_openAccess.IsEnabled) return (false, false);", source);
        Assert.Contains("return (changes, changes && ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccessKey)));", source);
        // A setting that cannot be read is off, not on.
        Assert.Contains("return (false, false);\n        }\n    }", source.Replace("\r\n", "\n"));
        // Moving the first either way leaves the second off: it never comes back without being chosen again.
        Assert.Contains("        if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccessKey)))\n            await SetAccessAsync(false, changedBy);", source.Replace("\r\n", "\n"));
        Assert.DoesNotContain("if (!enabled && ScriptRunSwitch.IsOn", source);
        // And it goes off before the first moves.
        var set = source[source.IndexOf("public async Task SetAsync(bool enabled, string changedBy)", StringComparison.Ordinal)..];
        Assert.True(set.IndexOf("await SetAccessAsync(false, changedBy);", StringComparison.Ordinal) < set.IndexOf("await _configuration.SetAsync(Key,", StringComparison.Ordinal));
        Assert.Equal("ExchangeOnlineWrites.Enabled", ExchangeOnlineWriteSwitch.Key);
        Assert.Equal("ExchangeOnlineWrites.Access.Enabled", ExchangeOnlineWriteSwitch.AccessKey);
    }

    [Fact]
    public void The_refusals_for_a_switch_that_is_off_say_where_it_is_switched_on()
    {
        Assert.Contains("under Configuration, General", ExchangeWriteGate.SwitchedOff);
        Assert.Contains("under Configuration, General", ExchangeWriteGate.AccessSwitchedOff);
        Assert.StartsWith("ApplyExchangeWrite: refused: ", ExchangeWriteGate.SwitchedOff);
    }

    [Fact]
    public void The_job_server_dispatches_the_command_to_the_executor_and_sends_back_the_mailbox_afterwards()
    {
        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("private const string CommandApplyExchangeWrite = ExchangeWriteGate.CommandType;", poller);
        Assert.Contains("(success, message, resultJson) = await ApplyExchangeWriteAsync(command.Id, command.PayloadJson, ct);", poller);
        Assert.Contains("return (ok, message, executor.LastResultJson);", poller);

        var program = Source("src/Conduit.Web/Program.cs");
        Assert.Contains("builder.Services.AddScoped<Conduit.Web.Services.ExchangeOnlineWriteSwitch>();", program);
        Assert.Contains("builder.Services.AddScoped<Conduit.Web.Services.ExchangeAgentWriteExecutor>();", program);
        Assert.Contains("builder.Services.AddScoped<Conduit.Web.Services.IExchangeAccountGuard, Conduit.Web.Services.EntraExchangeAccountGuard>();", program);
    }

    [Fact]
    public void The_configuration_page_offers_both_switches_and_turning_open_access_on_switches_them_off()
    {
        var page = Source("src/Conduit.Web/Pages/Configuration.razor");
        Assert.Contains("@bind:set=\"OnToggleExchangeWrites\"", page);
        Assert.Contains("@bind:set=\"OnToggleExchangeAccess\"", page);
        // The second cannot be switched on while the first is off.
        Assert.Contains("disabled=\"@(exchangeWritesToggling || !exchangeWritesRead || !exchangeWritesState.Enabled)\"", page);
        Assert.Contains("Switch open access off before switching Exchange Online mailbox changes on.", page);
        Assert.Contains("Exchange Online mailbox changes from IdentityCenter switched off for this job server, because open access was switched on.", page);
        Assert.Contains("resourceType: \"JobServerExchangeChanges\"", page);
        Assert.Contains("Moving an address from one mailbox to another moves the mail sent to that address with it.", page);

        // The guard asks about eligibility in the account's own directory, and one unreadable connection does not stop another.
        var executor = Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs");
        Assert.Contains("eligible = (await directory.GetRemovalFactsAsync(mailboxId, ct)).EligibleForRole;", executor);
        Assert.Contains("return new ExchangeAccountLook(true, account, holder, eligible, notLicensed);", executor);
        // Taking the missing licence as the answer is said in the audit log, before the refusal check, so it is
        // there whether the change goes ahead or not; and only that one catch sets it.
        Assert.Contains("if (look.EligibilityNotLicensed)", executor);
        // A command refused at the switch or for its shape leaves an audit line too, carrying only its id and this door's own sentence.
        Assert.Contains("_logger.LogWarning(\"AUDIT ApplyExchangeWrite {CommandId}: refused before anything was read: {Reason}\", commandId, refusal);", executor);
        Assert.Contains("role eligibility was not read. Microsoft Entra answered that this organisation has no licence for it, so nobody is taken as eligible.", executor);
        Assert.True(executor.IndexOf("if (look.EligibilityNotLicensed)", StringComparison.Ordinal) < executor.IndexOf("var accountRefusal =", StringComparison.Ordinal));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(executor, "notLicensed = true;"));
        Assert.False(new ExchangeAccountLook(true, null, null).EligibilityNotLicensed);
        Assert.Contains("ExchangeWriteGate.CheckMailboxAccount(look.Mailbox, look.EligibleForRole)", executor);
        Assert.Contains("if (unread is not null) throw new InvalidOperationException(", executor);
    }

    [Theory]
    [InlineData("AadPremiumLicenseRequired", true)]
    [InlineData("aadpremiumlicenserequired", false)]
    [InlineData("Authorization_RequestDenied", false)]
    [InlineData("Forbidden", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_missing_licence_for_role_eligibility_counts_as_nobody_is_eligible(string? code, bool expected)
    {
        Assert.Equal(expected, EntraExchangeAccountGuard.NoRoleEligibilityHere(code));
    }

    [Fact]
    public void Every_other_failure_of_the_eligibility_read_still_refuses_and_the_other_reads_are_not_excused()
    {
        var executor = Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs").Replace("\r\n", "\n");
        var guard = executor[executor.IndexOf("public sealed class EntraExchangeAccountGuard", StringComparison.Ordinal)..executor.IndexOf("public sealed class ExchangeAgentWriteExecutor", StringComparison.Ordinal)];

        // One excuse, on one read, for one code.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(guard, @"NoRoleEligibilityHere\(ex\.Error\?\.Code\)"));
        Assert.Contains("catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (NoRoleEligibilityHere(ex.Error?.Code))", guard);
        var excuse = guard.IndexOf("catch (Microsoft.Graph.Models.ODataErrors.ODataError ex)", StringComparison.Ordinal);
        var eligibility = guard.IndexOf("directory.GetRemovalFactsAsync(mailboxId, ct)", StringComparison.Ordinal);
        var holder = guard.IndexOf("directory.GetOwnerFactsAsync(holderId, ct)", StringComparison.Ordinal);
        Assert.True(eligibility > 0 && eligibility < excuse && excuse < holder);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(200, false)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    [InlineData(500, false)]
    public void A_finished_commands_outcome_is_reported_again_only_while_nobody_answers(int status, bool again) =>
        Assert.Equal(again, CompletionReport.IsNoAnswer(status));

    [Fact]
    public void The_outcome_is_reported_again_for_longer_than_a_restart_takes_and_never_runs_the_change_again()
    {
        Assert.InRange(CompletionReport.RetryDelays.Sum(d => d.TotalSeconds), 240, 600);
        Assert.All(CompletionReport.RetryDelays, d => Assert.True(d > TimeSpan.Zero));

        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs").Replace("\r\n", "\n");
        // Set aside, never waited for where commands are handled: the others claimed with it are not held up.
        var handle = poller[poller.IndexOf("var completeUrl = ", StringComparison.Ordinal)..];
        handle = handle[..handle.IndexOf("private sealed class UnreportedCompletion", StringComparison.Ordinal)];
        Assert.Contains("if (CompletionReport.IsNoAnswer(status))", handle);
        Assert.Contains("await ParkAsync(new UnreportedCompletion", handle);
        Assert.DoesNotContain("Task.Delay", handle);
        // Sent again at the start of a pass, before anything new is claimed.
        Assert.True(poller.IndexOf("await ReportParkedAsync(ct);\n        foreach (var endpoint in await _endpoints.DiscoverAsync())", StringComparison.Ordinal) > 0);
        // The sender holds the report and nothing else: it cannot carry a command out again.
        var parked = poller[poller.IndexOf("private async Task ReportParkedAsync(", StringComparison.Ordinal)..];
        parked = parked[..parked.IndexOf("private async Task ConcludeReportAsync(", StringComparison.Ordinal)];
        Assert.Contains("await PostForStatusAsync(client, report.Url, report.Body, ct);", parked);
        Assert.Contains("if (report.Attempt < CompletionReport.RetryDelays.Count)", parked);
        Assert.Contains("is no longer sent; run outcome", parked);
        Assert.DoesNotContain("PayloadJson", parked);
        Assert.DoesNotContain("HandleCommandAsync", parked);
        Assert.DoesNotContain("PayloadJson", poller[poller.IndexOf("private sealed class UnreportedCompletion", StringComparison.Ordinal)..poller.IndexOf("private readonly List<UnreportedCompletion>", StringComparison.Ordinal)]);
    }

    [Fact]
    public void A_read_that_saw_nothing_removes_records_only_on_the_sources_own_proof_and_only_when_complete()
    {
        var engine = Source("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs").Replace("\r\n", "\n");
        // The proof is worth nothing without a complete read, and a source that throws has proved nothing.
        Assert.Contains("try { emptyIsTheAnswer = readWasComplete && enumeration.EmptyIsTheAnswer(); }\n        catch { emptyIsTheAnswer = false; }", engine);
        // The refusal of an empty read stands for every source that does not give it.
        Assert.Contains("else if ((read == 0 || seenSourceIds.Count == 0) && !(emptyIsTheAnswer && read == 0))", engine);
        Assert.Contains("Tombstoning REFUSED: read reported complete but saw 0 objects", engine);
        // It comes after the complete-read, cancellation and first-run checks, never before them.
        var gate = engine[engine.IndexOf("var complete = readWasComplete;", StringComparison.Ordinal)..];
        Assert.True(gate.IndexOf("if (!complete)", StringComparison.Ordinal) < gate.IndexOf("!(emptyIsTheAnswer", StringComparison.Ordinal));
        Assert.True(gate.IndexOf("priorIdsForDelete.Count == 0", StringComparison.Ordinal) < gate.IndexOf("!(emptyIsTheAnswer", StringComparison.Ordinal));

        var contract = Source("src/Conduit.Sync/Connectors/IConnectorAdapter.cs");
        Assert.Contains("public Func<bool> EmptyIsTheAnswer { get; init; } = () => false;", contract);
        // Only the Exchange Online read of access gives it, and only with at least one mailbox read.
        var givers = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f).Contains("EmptyIsTheAnswer = "))
            .Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "ExchangeOnlineSource.cs" }, givers);
        var exchange = Source("src/Conduit.Connectors.ExchangeOnline/ExchangeOnlineSource.cs").Replace("\r\n", "\n");
        Assert.Contains("EmptyIsTheAnswer = () => tracker.Complete && tracker.MailboxesAnsweredForAccess > 0", exchange);
        // The count is set in one place only: after Exchange PowerShell answered for every mailbox it was asked about.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(exchange, "MailboxesAnsweredForAccess = "));
        Assert.Contains("        else\n        {\n            tracker.MailboxesAnsweredForAccess = ids.Count;\n        }\n        return read.Grants;", exchange);
    }

    [Fact]
    public void A_record_not_seen_is_reported_gone_only_if_the_read_speaks_for_it()
    {
        var engine = Source("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs").Replace("\r\n", "\n");
        // Asked per record, after "not seen"; a source that throws has spoken for nothing; it can only take records out.
        Assert.Contains("if (seenSourceIds.Contains(priorId)) continue;", engine);
        Assert.Contains("try { spokenFor = enumeration.SpeaksFor(priorId); }\n                    catch { spokenFor = false; }\n                    if (spokenFor) disappeared.Add(priorId);\n                    else notSpokenFor++;", engine);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(engine, "disappeared\\.Add\\("));
        Assert.Contains("public Func<string, bool> SpeaksFor { get; init; } = _ => true;", Source("src/Conduit.Sync/Connectors/IConnectorAdapter.cs"));
        // Only the Exchange Online source narrows it.
        var narrowers = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f).Contains("SpeaksFor = "))
            .Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "ExchangeOnlineSource.cs" }, narrowers);
    }

    [Fact]
    public void A_change_sent_to_Exchange_makes_the_next_sync_send_the_mailbox_again()
    {
        // The stored hash is CHAR(44): the mark must fill it exactly, and can never equal a real hash (base64 has no '-').
        Assert.Equal(44, Conduit.DataAccess.Repositories.SinkRecordHashRepository.NotTrusted.Length);
        Assert.DoesNotContain(Conduit.DataAccess.Repositories.SinkRecordHashRepository.NotTrusted, c => c != '-');

        var repository = Source("src/Conduit.DataAccess/Repositories/SinkRecordHashRepository.cs").Replace("\r\n", "\n");
        // Marked, never deleted: the rows are also what delete detection compares against. Scoped to the source connection.
        Assert.Contains("UPDATE h SET ContentHash = @notTrusted\n  FROM SinkRecordHashes h\n  JOIN SyncProjects p ON p.Id = h.SyncProjectId\n WHERE p.SourceTenantId = @sourceTenantId\n   AND h.ExternalId IN @externalIds;", repository);

        var executor = Source("src/Conduit.Web/Services/ExchangeAgentWriteExecutor.cs").Replace("\r\n", "\n");
        // Set immediately before each of the two places a change is sent, and nowhere else; acted on however the command ends.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(executor, "sent = true;").Count);
        Assert.Contains("sent = true;\n                    result = await writer.RunAsync(ExchangeMailboxWrite.AddressesOf(", executor);
        Assert.Contains("sent = true;\n                result = await writer.RunAsync(request, ct);", executor);
        Assert.Contains("finally\n        {\n            if (sent) await ForgetSyncedMailboxAsync(commandId, tenantId, mailbox, IsAccessChange(op));\n        }", executor);
        // Access is kept as records of its own: a change of access marks those of this mailbox too. The dependency is required.
        Assert.Contains("if (accessToo) await _syncMemory.MarkNotTrustedByPrefixAsync(tenantId, ExchangeOnlineMailboxWriter.SyncedAccessIdPrefixOf(mailbox));", executor);
        Assert.Contains("private static bool IsAccessChange(string op) => op is ExchangeWriteGate.GrantAccess or ExchangeWriteGate.RemoveAccess;", executor);
        Assert.Contains("        SinkRecordHashRepository syncMemory)", executor);
        Assert.Equal("mailboxpermission/0a1b2c3d-0000-0000-0000-00000000000f/", Conduit.Connectors.ExchangeOnline.ExchangeOnlineMailboxWriter.SyncedAccessIdPrefixOf("0A1B2C3D-0000-0000-0000-00000000000F"));
        Assert.Contains("AND LEFT(h.ExternalId, LEN(@idPrefix)) = @idPrefix;", repository);
        // The mark is of the mailbox record only, and failing to mark never changes the command's outcome.
        Assert.Contains("var id = ExchangeOnlineMailboxWriter.SyncedRecordIdOf(mailbox);", executor);
        Assert.Equal("mailbox/0a1b2c3d-0000-0000-0000-00000000000f", Conduit.Connectors.ExchangeOnline.ExchangeOnlineMailboxWriter.SyncedRecordIdOf(" 0A1B2C3D-0000-0000-0000-00000000000F "));
        Assert.Contains("could not be marked. A full sync of the connection re-sends it.", executor);
    }

    [Fact]
    public void A_404_on_an_outcome_sent_again_reads_as_taken_and_only_there()
    {
        // Review, 2026-12-25: a second report of a finished command is answered 404, as an unknown one is.
        Assert.True(CompletionReport.AlreadyTaken(404));
        Assert.False(CompletionReport.AlreadyTaken(400));
        Assert.False(CompletionReport.AlreadyTaken(200));
        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs").Replace("\r\n", "\n");
        var parked = poller[poller.IndexOf("private async Task ReportParkedAsync(", StringComparison.Ordinal)..];
        parked = parked[..parked.IndexOf("private async Task ConcludeReportAsync(", StringComparison.Ordinal)];
        var taken = parked.IndexOf("if (CompletionReport.AlreadyTaken(status))", StringComparison.Ordinal);
        Assert.True(taken > 0 && taken < parked.IndexOf("await ConcludeReportAsync(", StringComparison.Ordinal));
        // The first send's 404 is still a refusal: only the set-aside path reads it as taken.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(poller, "CompletionReport\\.AlreadyTaken\\("));
    }

    private static string ThisFile([CallerFilePath] string thisFile = "") => thisFile;

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));
}
