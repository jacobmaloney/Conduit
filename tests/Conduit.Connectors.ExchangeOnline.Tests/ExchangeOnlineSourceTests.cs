using System.Net;
using System.Text.Json;
using Conduit.Connectors.ExchangeOnline;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Conduit.Sync.Templates;
using Xunit;
using static Conduit.Connectors.ExchangeOnline.Tests.RecordedExchange;

namespace Conduit.Connectors.ExchangeOnline.Tests;

/// <summary>
/// EXCHANGE-ONLINE-READ-01. Every class is read through the real source against the recorded organisation, so
/// the whole path (request, paging, mapping, links, completeness) runs with no organisation behind it.
/// </summary>
public class ExchangeOnlineSourceTests
{
    private static async Task<(List<ConnectorObject> Objects, bool Complete)> RunAsync(
        RecordedExchange exchange, string objectClass, int? maxObjects = null, List<TimeSpan>? waits = null)
    {
        var source = Source(exchange, waits);
        var result = await source.EnumerateAsync(objectClass, new SyncProjectScope { MaxObjects = maxObjects }, null, CancellationToken.None);
        var objects = new List<ConnectorObject>();
        await foreach (var obj in result.Objects) objects.Add(obj);
        return (objects, result.WasCompleteRead());
    }

    private static ConnectorObject One(IEnumerable<ConnectorObject> objects, string sourceId) =>
        Assert.Single(objects, o => o.SourceId == sourceId);

    // ─── mailbox ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Mailboxes_arrive_from_every_page_with_their_type_and_their_Entra_link()
    {
        var exchange = new RecordedExchange();
        var (objects, complete) = await RunAsync(exchange, "mailbox");

        Assert.True(complete);
        Assert.Equal(5, objects.Count);
        Assert.All(objects, o => Assert.Equal("mailbox", o.ObjectClass));

        var types = objects.ToDictionary(o => (string)o.Attributes["displayName"]!, o => (string)o.Attributes["mailboxType"]!);
        Assert.Equal("User", types["John Smith"]);
        Assert.Equal("User", types["Mary Jones"]);
        Assert.Equal("Shared", types["Sales"]);
        Assert.Equal("Room", types["Board Room"]);
        Assert.Equal("Equipment", types["Pool Van"]);

        var john = One(objects, $"mailbox/{JohnId}");
        Assert.Equal(JohnId, john.Attributes["entraObjectId"]);
        Assert.Equal($"mailbox/{JohnId}", john.Attributes["id"]);
        Assert.Equal("john.smith@example.com", john.Attributes["userPrincipalName"]);
        Assert.Equal("john.smith@example.com", john.Attributes["primarySmtpAddress"]);
        Assert.Equal("SMTP:john.smith@example.com;smtp:jsmith@mail.example.com", john.Attributes["emailAddresses"]);
        Assert.Equal("UserMailbox", john.Attributes["recipientTypeDetails"]);
    }

    [Fact]
    public async Task A_mailbox_says_which_enabled_rules_forward_and_whether_any_goes_outside_the_organisation()
    {
        var (objects, _) = await RunAsync(new RecordedExchange(), "mailbox");
        var john = One(objects, $"mailbox/{JohnId}");

        Assert.Equal(true, john.Attributes["inboxRulesRead"]);
        Assert.Equal(2, john.Attributes["forwardingRuleCount"]);
        // The switched-off forward and the rule that only files mail are not kept.
        Assert.Equal(new[] { "Copy to my other address", "To my assistant" }, (List<string>)john.Attributes["forwardingRuleNames"]!);
        Assert.Equal(new[] { "john.personal@example.org", "mary.jones@example.com" }, (List<string>)john.Attributes["forwardingRuleTargets"]!);
        Assert.Equal(true, john.Attributes["forwardsOutside"]);
        Assert.Equal(new[] { "john.personal@example.org" }, (List<string>)john.Attributes["forwardsOutsideTo"]!);

        // The mailbox-level forward, present because the recording carries the whole record.
        Assert.Equal("john.personal@example.org", john.Attributes["forwardingSmtpAddress"]);
        Assert.Equal(true, john.Attributes["deliverToMailboxAndForward"]);
        Assert.Equal(false, john.Attributes["litigationHoldEnabled"]);

        var mary = One(objects, $"mailbox/{MaryId}");
        Assert.Equal(true, mary.Attributes["inboxRulesRead"]);
        Assert.Equal(0, mary.Attributes["forwardingRuleCount"]);
        Assert.Equal(false, mary.Attributes["forwardsOutside"]);
        // The service did not send these for her, so nothing is claimed.
        Assert.False(mary.Attributes.ContainsKey("litigationHoldEnabled"));
        Assert.False(mary.Attributes.ContainsKey("forwardingSmtpAddress"));
    }

    [Fact]
    public async Task A_mailbox_whose_rules_cannot_be_opened_says_so_and_claims_nothing_about_forwarding()
    {
        var (objects, complete) = await RunAsync(new RecordedExchange(), "mailbox");
        var room = One(objects, $"mailbox/{RoomId}");

        Assert.Equal(false, room.Attributes["inboxRulesRead"]);
        Assert.False(room.Attributes.ContainsKey("forwardingRuleCount"));
        Assert.False(room.Attributes.ContainsKey("forwardsOutside"));
        Assert.True(complete);   // the mailbox LIST was complete; one unreadable rule list does not hide a mailbox
    }

    [Fact]
    public async Task When_the_rules_permission_is_missing_mailboxes_still_arrive_and_the_service_is_asked_once()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/messageRules")
                ? Json("{\"error\":{\"code\":\"ErrorAccessDenied\",\"message\":\"Access is denied.\"}}", HttpStatusCode.Forbidden)
                : null
        };
        var (objects, complete) = await RunAsync(exchange, "mailbox");

        Assert.Equal(5, objects.Count);
        Assert.True(complete);
        Assert.All(objects, o => Assert.Equal(false, o.Attributes["inboxRulesRead"]));
        Assert.Single(exchange.Requests, r => r.Uri.AbsolutePath.EndsWith("/messageRules"));
    }

    [Fact]
    public async Task Without_the_accepted_domains_nothing_is_said_about_outside()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain")
                ? Json("{\"error\":{\"code\":\"Forbidden\"}}", HttpStatusCode.Forbidden)
                : null
        };
        var (objects, _) = await RunAsync(exchange, "mailbox");
        var john = One(objects, $"mailbox/{JohnId}");

        Assert.Equal(2, john.Attributes["forwardingRuleCount"]);
        Assert.False(john.Attributes.ContainsKey("forwardsOutside"));
        Assert.False(john.Attributes.ContainsKey("forwardsOutsideTo"));
    }

    [Fact]
    public async Task A_mailbox_the_service_keeps_for_itself_is_not_reported_and_its_rules_and_delegates_are_not_read()
    {
        // The recording's last mailbox is the Discovery Search Mailbox, as the first real read returned it.
        var exchange = new RecordedExchange();
        var (mailboxes, complete) = await RunAsync(exchange, "mailbox");
        var (permissions, _) = await RunAsync(exchange, "mailboxpermission");

        Assert.True(complete);
        Assert.Equal(5, mailboxes.Count);
        Assert.DoesNotContain(mailboxes, o => o.SourceId.Contains("DiscoverySearchMailbox"));
        Assert.DoesNotContain(mailboxes, o => (string?)o.Attributes["mailboxType"] == "Other");
        Assert.DoesNotContain(permissions, o => o.SourceId.Contains("DiscoverySearchMailbox"));
        Assert.Equal(3, permissions.Count);
        Assert.Equal(5, exchange.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/messageRules")));
    }

    [Theory]
    [InlineData("DiscoveryMailbox", true)]
    [InlineData("ArbitrationMailbox", true)]
    [InlineData("AuditLogMailbox", true)]
    [InlineData("MonitoringMailbox", true)]
    [InlineData("UserMailbox", false)]
    [InlineData("SharedMailbox", false)]
    [InlineData("RoomMailbox", false)]
    [InlineData("SchedulingMailbox", false)]
    public void Only_the_services_own_mailboxes_are_left_out(string details, bool system)
    {
        using var doc = JsonDocument.Parse($"{{\"RecipientTypeDetails\":\"{details}\"}}");
        Assert.Equal(system, ExchangeOnlineMapping.IsSystemMailbox(doc.RootElement));
    }

    // ─── a refused sign-in says why ───────────────────────────────────────

    [Fact]
    public void A_refused_sign_in_names_the_code_and_what_to_do_and_none_of_the_services_long_text()
    {
        // The shape the library threw in the first real test: its own message ends at the colon.
        var service = new InvalidOperationException(
            "A configuration issue is preventing authentication. Original exception: AADSTS700027: The certificate with identifier used to sign the client assertion is not registered on application. Trace ID: 1b2c Correlation ID: 3d4e Timestamp: 2026-12-24");
        var thrown = new Azure.Identity.AuthenticationFailedException("ClientCertificateCredential authentication failed: ", service);

        var said = SignInFailure.Describe(thrown);

        Assert.Equal(
            "Exchange Online: Microsoft refused the sign-in (AADSTS700027). This certificate is not on the app registration. Upload its public half under Certificates & secrets, or check the thumbprint.",
            said);
        Assert.DoesNotContain("Trace ID", said);
        Assert.DoesNotContain("Correlation", said);
    }

    [Theory]
    [InlineData("AADSTS700016: Application with identifier 'x' was not found in the directory", "AADSTS700016", "Check both IDs")]
    [InlineData("AADSTS90002: Tenant 'x' not found.", "AADSTS90002", "Directory (tenant) ID")]
    [InlineData("AADSTS53003: Access has been blocked by Conditional Access policies.", "AADSTS53003", "Conditional Access")]
    [InlineData("AADSTS1234567: something new", "AADSTS1234567", "Look the code up")]
    public void Each_sign_in_code_is_named(string serviceText, string code, string advice)
    {
        var said = SignInFailure.Describe(new Azure.Identity.AuthenticationFailedException("failed: ", new Exception(serviceText)));
        Assert.Contains($"({code})", said);
        Assert.Contains(advice, said);
    }

    [Fact]
    public void A_sign_in_that_never_reached_Microsoft_says_what_stopped_it()
    {
        var said = SignInFailure.Describe(new Azure.Identity.AuthenticationFailedException(
            "ClientCertificateCredential authentication failed: ", new HttpRequestException("No such host is known.")));
        Assert.Equal("Exchange Online: the sign-in failed before Microsoft answered. No such host is known.", said);
    }

    [Theory]
    [InlineData("UserMailbox", "User")]
    [InlineData("SharedMailbox", "Shared")]
    [InlineData("RoomMailbox", "Room")]
    [InlineData("EquipmentMailbox", "Equipment")]
    [InlineData("SchedulingMailbox", "Other")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_mailbox_type_is_worded_from_the_recipient_type(string? details, string? expected) =>
        Assert.Equal(expected, ExchangeOnlineMapping.MailboxTypeOf(details));

    // ─── mailbox permission ───────────────────────────────────────────────

    [Fact]
    public async Task Send_on_behalf_rows_link_the_mailbox_and_the_holder_to_their_Entra_objects()
    {
        var (objects, complete) = await RunAsync(new RecordedExchange(), "mailboxpermission");

        Assert.True(complete);
        Assert.Equal(3, objects.Count);
        Assert.All(objects, o =>
        {
            Assert.Equal("mailboxpermission", o.ObjectClass);
            Assert.Equal("SendOnBehalf", o.Attributes["permissionKind"]);
        });

        var mary = One(objects, $"mailboxpermission/{SalesId}/sendonbehalf/{MaryId}");
        Assert.Equal(SalesId, mary.Attributes["mailboxEntraObjectId"]);
        Assert.Equal("Sales", mary.Attributes["mailboxDisplayName"]);
        Assert.Equal(MaryId, mary.Attributes["trusteeEntraObjectId"]);
        Assert.Equal("Mary Jones", mary.Attributes["trusteeDisplayName"]);
        Assert.Equal(true, mary.Attributes["trusteeResolved"]);
        Assert.Equal("Mary Jones: may send on behalf of Sales", mary.Attributes["displayName"]);

        // A holder named by a secondary address is still linked to the account it is.
        var john = One(objects, $"mailboxpermission/{RoomId}/sendonbehalf/{JohnId}");
        Assert.Equal(JohnId, john.Attributes["trusteeEntraObjectId"]);

        // A holder that is no mailbox of this organisation is kept as typed, not linked, and says so.
        var stranger = One(objects, $"mailboxpermission/{SalesId}/sendonbehalf/former.agency@example.org");
        Assert.Equal("former.agency@example.org", stranger.Attributes["trustee"]);
        Assert.Equal(false, stranger.Attributes["trusteeResolved"]);
        Assert.False(stranger.Attributes.ContainsKey("trusteeEntraObjectId"));
    }

    [Theory]
    [InlineData(ExchangeOnlineMapping.FullAccess, "fullaccess", "full access to")]
    [InlineData(ExchangeOnlineMapping.SendAs, "sendas", "may send as")]
    [InlineData(ExchangeOnlineMapping.SendOnBehalf, "sendonbehalf", "may send on behalf of")]
    public void The_permission_row_carries_all_three_kinds(string kind, string idPart, string words)
    {
        var mailbox = new MailboxRef(SalesId, SalesId, "Sales", "sales@example.com");
        var holder = new MailboxRef(MaryId, MaryId, "Mary Jones", "mary.jones@example.com");

        var row = ExchangeOnlineMapping.Permission(kind, mailbox, "mary.jones@example.com", holder);

        Assert.Equal($"mailboxpermission/{SalesId}/{idPart}/{MaryId}", row.SourceId);
        Assert.Equal(kind, row.Attributes["permissionKind"]);
        Assert.Equal($"Mary Jones: {words} Sales", row.Attributes["displayName"]);
        Assert.Equal(SalesId, row.Attributes["mailboxEntraObjectId"]);
        Assert.Equal(MaryId, row.Attributes["trusteeEntraObjectId"]);
    }

    // ─── full access and send-as (Exchange PowerShell) ────────────────────

    private static readonly string AccessOutput =
        "WARNING: something the module printed first\n"
        + "{\"ok\":true,\"failed\":0,\"rows\":["
        + $"{{\"k\":\"FullAccess\",\"m\":\"{SalesId}\",\"t\":\"NT AUTHORITY\\\\SELF\"}},"
        + $"{{\"k\":\"FullAccess\",\"m\":\"{SalesId}\",\"t\":\"mary.jones@example.com\"}},"
        + $"{{\"k\":\"FullAccess\",\"m\":\"{SalesId}\",\"t\":\"mary.jones@example.com\"}},"
        + $"{{\"k\":\"FullAccess\",\"m\":\"{RoomId}\",\"t\":\"S-1-5-21-1-2-3-1105\"}},"
        + $"{{\"k\":\"SendAs\",\"m\":\"{SalesId}\",\"t\":\"john.smith@example.com\"}},"
        + $"{{\"k\":\"SendAs\",\"m\":\"{SalesId}\",\"t\":\"NT AUTHORITY\\\\SELF\"}},"
        + "{\"k\":\"SendAs\",\"m\":\"99999999-9999-9999-9999-999999999999\",\"t\":\"john.smith@example.com\"},"
        + $"{{\"k\":\"ChangeOwner\",\"m\":\"{SalesId}\",\"t\":\"john.smith@example.com\"}}"
        + "]}\n";

    private static RecordedExchange WithSignInDomain() => new()
    {
        Override = sent => sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain") ? Json(AcceptedDomainsWithSignInDomain) : null
    };

    // ─── an empty read of access ──────────────────────────────────────────

    private static async Task<(int Objects, bool Complete, bool EmptyIsTheAnswer)> DrainAsync(
        RecordedExchange exchange, string objectClass, RecordedShell? shell = null, bool readAccess = false)
    {
        var result = await Source(exchange, shell: shell, readAccess: readAccess).EnumerateAsync(objectClass, new SyncProjectScope(), null, CancellationToken.None);
        var count = 0;
        await foreach (var _ in result.Objects) count++;
        return (count, result.WasCompleteRead(), result.EmptyIsTheAnswer());
    }

    private static string NobodyDelegated(string page) =>
        System.Text.RegularExpressions.Regex.Replace(page, "\"GrantSendOnBehalfTo\": \\[[^\\]]*\\]", "\"GrantSendOnBehalfTo\": []");

    /// <summary>The recorded organisation with a sign-in domain and no mailbox that has a send-on-behalf delegate.</summary>
    private static RecordedExchange NobodyOnBehalf() => new()
    {
        Override = sent => sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain") ? Json(AcceptedDomainsWithSignInDomain)
            : sent.Uri.AbsolutePath.EndsWith("/Mailbox")
                ? Json(NobodyDelegated(Uri.UnescapeDataString(sent.Uri.Query).Contains("page=2") ? MailboxesPageTwo : MailboxesPageOne))
                : null
    };

    private const string NoGrants = "{\"ok\":true,\"failed\":0,\"rows\":[]}\n";

    [Fact]
    public async Task With_Exchange_PowerShell_asked_about_every_mailbox_and_nobody_given_access_an_empty_read_is_the_answer() =>
        Assert.Equal((0, true, true), await DrainAsync(NobodyOnBehalf(), "mailboxpermission", new RecordedShell(NoGrants), readAccess: true));

    [Fact]
    public async Task An_empty_read_is_the_answer_only_when_the_script_counted_every_mailbox_it_was_asked_about()
    {
        // Security review 2026-12-25: the proof was the number this side asked about. It is now the script's own count.
        var shortCount = new RecordedShell("{\"ok\":true,\"failed\":0,\"answered\":1,\"rows\":[]}\n");
        var counted = await DrainAsync(NobodyOnBehalf(), "mailboxpermission", shortCount, readAccess: true);
        Assert.False(counted.Complete);
        Assert.False(counted.EmptyIsTheAnswer);
        // A script that does not say how many it answered for proves nothing either.
        var unsaid = new RecordedShell(input => new ExchangeShellRun(true, null, false, "{\"ok\":true,\"rows\":[]}\n", ""));
        Assert.False((await DrainAsync(NobodyOnBehalf(), "mailboxpermission", unsaid, readAccess: true)).EmptyIsTheAnswer);
    }

    [Fact]
    public void The_script_counts_a_mailbox_only_after_both_of_its_reads_answered()
    {
        var script = ExchangeOnlineShellReads.Script;
        var access = script[script.IndexOf("'access' {", StringComparison.Ordinal)..script.IndexOf("'mailboxes' {", StringComparison.Ordinal)];
        Assert.True(access.IndexOf("Get-RecipientPermission", StringComparison.Ordinal) < access.IndexOf("$answered++", StringComparison.Ordinal));
        Assert.True(access.IndexOf("$answered++", StringComparison.Ordinal) < access.IndexOf("catch { $failed++ }", StringComparison.Ordinal));
        Assert.Contains("ok = $true; failed = $failed; answered = $answered; rows = $rows.ToArray()", script);
    }

    [Fact]
    public async Task With_the_read_of_full_access_switched_off_an_empty_read_is_not_the_answer()
    {
        // Review, 2026-12-25: rows synced while that read was on would all be reported gone the day it is switched
        // off, though Exchange still holds them. The read is complete (send on behalf was read); it proves nothing.
        var shell = new RecordedShell(NoGrants);
        Assert.Equal((0, true, false), await DrainAsync(NobodyOnBehalf(), "mailboxpermission", shell, readAccess: false));
        Assert.Empty(shell.Runs);
    }

    [Fact]
    public async Task An_empty_read_proves_nothing_where_PowerShell_did_not_answer_for_every_mailbox_or_no_mailbox_was_read()
    {
        // One mailbox could not be read: not complete, and not an answer.
        var partly = await DrainAsync(NobodyOnBehalf(), "mailboxpermission", new RecordedShell("{\"ok\":true,\"failed\":1,\"rows\":[]}\n"), readAccess: true);
        Assert.False(partly.Complete);
        Assert.False(partly.EmptyIsTheAnswer);
        // PowerShell could not answer at all.
        Assert.False((await DrainAsync(NobodyOnBehalf(), "mailboxpermission", new RecordedShell("{\"ok\":false,\"error\":\"UnAuthorized\"}"), readAccess: true)).EmptyIsTheAnswer);

        // No mailbox came back at all: a broken sign-in or filter looks exactly like this, and nothing was asked.
        var none = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain") ? Json(AcceptedDomainsWithSignInDomain)
                : sent.Uri.AbsolutePath.EndsWith("/Mailbox") ? Json("{\"value\":[]}") : null
        };
        var nothing = await DrainAsync(none, "mailboxpermission", new RecordedShell(NoGrants), readAccess: true);
        Assert.Equal(0, nothing.Objects);
        Assert.False(nothing.EmptyIsTheAnswer);

        // The mailbox read failed: not complete, so not an answer either.
        var failing = new RecordedExchange { Override = sent => sent.Uri.AbsolutePath.EndsWith("/Mailbox") ? Json("{}", HttpStatusCode.InternalServerError) : null };
        var failed = await Source(failing, shell: new RecordedShell(NoGrants), readAccess: true).EnumerateAsync("mailboxpermission", new SyncProjectScope(), null, CancellationToken.None);
        try { await foreach (var _ in failed.Objects) { } } catch (Exception) { }
        Assert.False(failed.WasCompleteRead() && failed.EmptyIsTheAnswer());

        // Classes read on their own never claim it, however the read went.
        foreach (var objectClass in new[] { "mailbox", "accepteddomain", "distributionlist", "mailcontact" })
            Assert.False((await DrainAsync(new RecordedExchange(), objectClass)).EmptyIsTheAnswer);
    }

    // ─── which earlier records a read of access speaks for ────────────────

    private static async Task<SyncEnumerationResult> DrainedAsync(RecordedExchange exchange, string objectClass, RecordedShell? shell, bool readAccess)
    {
        var result = await Source(exchange, shell: shell, readAccess: readAccess).EnumerateAsync(objectClass, new SyncProjectScope(), null, CancellationToken.None);
        await foreach (var _ in result.Objects) { }
        return result;
    }

    [Fact]
    public async Task A_run_that_did_not_read_full_access_and_send_as_speaks_for_send_on_behalf_alone()
    {
        var onBehalf = $"mailboxpermission/{SalesId}/sendonbehalf/{MaryId}";
        var full = $"mailboxpermission/{SalesId}/fullaccess/{MaryId}";
        var sendAs = $"mailboxpermission/{SalesId}/sendas/{JohnId}";

        // The connection does not ask for them: the read is complete, a send-on-behalf row no longer there is
        // gone, and the rows of an earlier run that did ask are left exactly as they are.
        var off = await DrainedAsync(WithSignInDomain(), "mailboxpermission", new RecordedShell(AccessOutput), readAccess: false);
        Assert.True(off.WasCompleteRead());
        Assert.True(off.SpeaksFor(onBehalf));
        Assert.False(off.SpeaksFor(full));
        Assert.False(off.SpeaksFor(sendAs));
        Assert.False(off.SpeaksFor("mailboxpermission/not-an-id"));

        // It asked and Exchange PowerShell answered for every mailbox: it speaks for all of them.
        var on = await DrainedAsync(WithSignInDomain(), "mailboxpermission", new RecordedShell(AccessOutput), readAccess: true);
        Assert.True(on.WasCompleteRead());
        Assert.All(new[] { onBehalf, full, sendAs }, id => Assert.True(on.SpeaksFor(id)));

        // It asked and got no answer: not complete, and it would speak for send on behalf alone in any case.
        var unanswered = await DrainedAsync(WithSignInDomain(), "mailboxpermission", new RecordedShell("{\"ok\":false,\"error\":\"UnAuthorized\"}"), readAccess: true);
        Assert.False(unanswered.WasCompleteRead());
        Assert.False(unanswered.SpeaksFor(full));

        // A class read whole speaks for every record of it.
        var mailboxes = await DrainedAsync(new RecordedExchange(), "mailbox", null, readAccess: false);
        Assert.True(mailboxes.SpeaksFor($"mailbox/{JohnId}"));
    }

    [Theory]
    [InlineData("mailboxpermission/aaaaaaaa-0000-0000-0000-000000000003/sendonbehalf/aaaaaaaa-0000-0000-0000-000000000002", true)]
    [InlineData("mailboxpermission/aaaaaaaa-0000-0000-0000-000000000003/sendonbehalf/former.agency@example.org", true)]
    [InlineData("mailboxpermission/aaaaaaaa-0000-0000-0000-000000000003/fullaccess/aaaaaaaa-0000-0000-0000-000000000002", false)]
    [InlineData("mailboxpermission/aaaaaaaa-0000-0000-0000-000000000003/sendas/aaaaaaaa-0000-0000-0000-000000000002", false)]
    [InlineData("mailboxpermission/aaaaaaaa-0000-0000-0000-000000000003/fullaccess/sendonbehalf", false)]
    [InlineData("mailbox/sendonbehalf/sendonbehalf/x", false)]
    [InlineData("mailboxpermission/sendonbehalf", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_send_on_behalf_rows_own_id_reads_as_one(string? id, bool expected) =>
        Assert.Equal(expected, ExchangeOnlineMapping.IsSendOnBehalfId(id));

    [Fact]
    public async Task The_ids_the_read_writes_are_the_ids_it_recognises()
    {
        var (objects, _) = await RunPermissionsAsync(WithSignInDomain(), new RecordedShell(AccessOutput), readAccess: true);
        Assert.All(objects, o => Assert.Equal((string)o.Attributes["permissionKind"]! == "SendOnBehalf", ExchangeOnlineMapping.IsSendOnBehalfId(o.SourceId)));
        Assert.Contains(objects, o => ExchangeOnlineMapping.IsSendOnBehalfId(o.SourceId));
        Assert.Contains(objects, o => !ExchangeOnlineMapping.IsSendOnBehalfId(o.SourceId));
    }

    private static async Task<(List<ConnectorObject> Objects, bool Complete)> RunPermissionsAsync(
        RecordedExchange exchange, RecordedShell? shell, bool readAccess)
    {
        var source = Source(exchange, shell: shell, readAccess: readAccess);
        var result = await source.EnumerateAsync("mailboxpermission", new SyncProjectScope(), null, CancellationToken.None);
        var objects = new List<ConnectorObject>();
        await foreach (var obj in result.Objects) objects.Add(obj);
        return (objects, result.WasCompleteRead());
    }

    [Fact]
    public async Task Full_access_and_send_as_arrive_linked_beside_send_on_behalf_when_the_connection_asks_for_them()
    {
        var shell = new RecordedShell(AccessOutput);
        var (objects, complete) = await RunPermissionsAsync(WithSignInDomain(), shell, readAccess: true);

        Assert.True(complete);
        Assert.Equal(3, objects.Count(o => (string)o.Attributes["permissionKind"]! == "SendOnBehalf"));
        // A mailbox's grant to itself, a second copy of the same grant, a kind that is neither, and a mailbox the
        // read never saw are all left out.
        Assert.Equal(2, objects.Count(o => (string)o.Attributes["permissionKind"]! == "FullAccess"));
        Assert.Equal(1, objects.Count(o => (string)o.Attributes["permissionKind"]! == "SendAs"));
        Assert.Equal(6, objects.Count);

        var full = One(objects, $"mailboxpermission/{SalesId}/fullaccess/{MaryId}");
        Assert.Equal(SalesId, full.Attributes["mailboxEntraObjectId"]);
        Assert.Equal(MaryId, full.Attributes["trusteeEntraObjectId"]);
        Assert.Equal("Mary Jones: full access to Sales", full.Attributes["displayName"]);

        var sendAs = One(objects, $"mailboxpermission/{SalesId}/sendas/{JohnId}");
        Assert.Equal(JohnId, sendAs.Attributes["trusteeEntraObjectId"]);
        Assert.Equal("John Smith: may send as Sales", sendAs.Attributes["displayName"]);

        // A holder Exchange can only name by a security identifier (an account that is gone) is kept and says so.
        var orphan = One(objects, $"mailboxpermission/{RoomId}/fullaccess/s-1-5-21-1-2-3-1105");
        Assert.Equal(false, orphan.Attributes["trusteeResolved"]);
        Assert.Equal("S-1-5-21-1-2-3-1105", orphan.Attributes["trustee"]);
    }

    [Fact]
    public async Task The_script_is_given_its_values_as_data_and_only_real_mailboxes_to_ask_about()
    {
        var shell = new RecordedShell(AccessOutput);
        await RunPermissionsAsync(WithSignInDomain(), shell, readAccess: true);

        var run = Assert.Single(shell.Runs);
        Assert.Equal(TimeSpan.FromMinutes(15), run.Timeout);

        using var input = JsonDocument.Parse(run.Input);
        Assert.Equal(ClientId, input.RootElement.GetProperty("appId").GetString());
        Assert.Equal("example.onmicrosoft.com", input.RootElement.GetProperty("organization").GetString());
        Assert.Equal(new string('A', 40), input.RootElement.GetProperty("thumbprint").GetString());
        var asked = input.RootElement.GetProperty("mailboxes").EnumerateArray().Select(m => m.GetString()).ToArray();
        Assert.Equal(new[] { JohnId, MaryId, SalesId, RoomId, VanId }, asked);   // not the service's own mailbox

        // Nothing that varies is in the script itself, and the script is a compile-time constant.
        Assert.DoesNotContain(ClientId, ExchangeOnlineShellScript.Text);
        Assert.DoesNotContain("example", ExchangeOnlineShellScript.Text);
        Assert.NotNull(typeof(ExchangeOnlineShellScript).GetField(nameof(ExchangeOnlineShellScript.Text))!.GetRawConstantValue());
        // The runner interface has no way to be handed a script.
        Assert.DoesNotContain(typeof(IExchangeOnlineShell).GetMethods().SelectMany(m => m.GetParameters()), p => p.Name!.Contains("script", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_script_can_only_read()
    {
        var script = ExchangeOnlineShellReads.Script;

        // The session loads two cmdlets and both are readers.
        Assert.Contains("-CommandName Get-MailboxPermission,Get-RecipientPermission,Get-DistributionGroup,Get-Recipient", script);
        // The module's own reader is used but never named there (naming it is what broke the first real trial).
        Assert.DoesNotContain("-CommandName Get-EXO", script);
        Assert.DoesNotContain(",Get-EXO", script);

        var cmdlets = System.Text.RegularExpressions.Regex.Matches(script, @"\b([A-Z][A-Za-z]+)-([A-Z][A-Za-z]+)\b")
            .Select(m => m.Value).Distinct().OrderBy(c => c).ToArray();
        Assert.Equal(new[]
        {
            "Connect-ExchangeOnline", "ConvertFrom-Json", "ConvertTo-Json", "Disconnect-ExchangeOnline",
            "Get-DistributionGroup", "Get-EXOMailbox", "Get-EXOMailboxStatistics", "Get-Item", "Get-MailboxPermission", "Get-Recipient",
            "Get-RecipientPermission", "Import-Module", "New-Object", "Select-Object"
        }, cmdlets);

        // Its inputs come from standard input and nowhere else; nothing is ever evaluated as script.
        Assert.Contains("[Console]::In.ReadToEnd() | ConvertFrom-Json", script);
        Assert.DoesNotContain("Invoke-Expression", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iex ", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$args", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$env:", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_connection_that_did_not_ask_never_starts_Exchange_PowerShell()
    {
        var shell = new RecordedShell(AccessOutput);
        var (objects, complete) = await RunPermissionsAsync(WithSignInDomain(), shell, readAccess: false);

        Assert.Empty(shell.Runs);
        Assert.Equal(3, objects.Count);
        Assert.True(complete);
    }

    [Theory]
    [InlineData("{\"ok\":false,\"error\":\"The specified module 'ExchangeOnlineManagement' was not loaded because no valid module file was found in any module directory.\"}")]
    [InlineData("{\"ok\":false,\"error\":\"UnAuthorized\"}")]
    [InlineData("{\"ok\":false,\"error\":\"certificate-not-found\"}")]
    [InlineData("the module wrote only this")]
    [InlineData("")]
    public async Task When_Exchange_PowerShell_cannot_answer_send_on_behalf_still_arrives_and_nothing_may_be_removed(string stdout)
    {
        var (objects, complete) = await RunPermissionsAsync(WithSignInDomain(), new RecordedShell(stdout), readAccess: true);

        Assert.Equal(3, objects.Count);
        Assert.All(objects, o => Assert.Equal("SendOnBehalf", o.Attributes["permissionKind"]));
        Assert.False(complete);
    }

    [Fact]
    public async Task A_run_that_times_out_or_cannot_start_or_has_no_runner_is_not_a_complete_read()
    {
        var timedOut = new RecordedShell(_ => new ExchangeShellRun(true, null, true, "", ""));
        var notStarted = new RecordedShell(_ => new ExchangeShellRun(false, "no such file", false, "", ""));

        Assert.False((await RunPermissionsAsync(WithSignInDomain(), timedOut, readAccess: true)).Complete);
        Assert.False((await RunPermissionsAsync(WithSignInDomain(), notStarted, readAccess: true)).Complete);
        var (objects, complete) = await RunPermissionsAsync(WithSignInDomain(), shell: null, readAccess: true);
        Assert.Equal(3, objects.Count);
        Assert.False(complete);
    }

    [Fact]
    public async Task Mailboxes_Exchange_PowerShell_could_not_ask_about_make_the_read_incomplete_but_keep_what_was_read()
    {
        var shell = new RecordedShell($"{{\"ok\":true,\"failed\":2,\"rows\":{{\"k\":\"SendAs\",\"m\":\"{SalesId}\",\"t\":\"john.smith@example.com\"}}}}");
        var (objects, complete) = await RunPermissionsAsync(WithSignInDomain(), shell, readAccess: true);

        Assert.Equal(4, objects.Count);   // a list of one arrives as the one object, and is read
        Assert.Single(objects, o => (string)o.Attributes["permissionKind"]! == "SendAs");
        Assert.False(complete);
    }

    [Fact]
    public async Task Without_the_organisations_sign_in_domain_Exchange_PowerShell_is_not_started()
    {
        // The plain recording's accepted domains hold no sign-in domain.
        var shell = new RecordedShell(AccessOutput);
        var (objects, complete) = await RunPermissionsAsync(new RecordedExchange(), shell, readAccess: true);

        Assert.Empty(shell.Runs);
        Assert.Equal(3, objects.Count);
        Assert.False(complete);
    }

    [Theory]
    [InlineData(new[] { "example.com", "example.mail.onmicrosoft.com", "example.onmicrosoft.com" }, "example.onmicrosoft.com")]
    [InlineData(new[] { "example.com", "example.mail.onmicrosoft.com" }, null)]
    [InlineData(new[] { "example.com" }, null)]
    [InlineData(new[] { "bad name.onmicrosoft.com", "example.onmicrosoft.com" }, "example.onmicrosoft.com")]
    public void The_sign_in_domain_is_the_one_Microsoft_gave_the_organisation(string[] domains, string? expected) =>
        Assert.Equal(expected, ExchangeOnlineShellReads.OrganizationOf(domains));

    [Fact]
    public void A_value_that_is_not_what_it_should_be_never_reaches_the_script()
    {
        var creds = new ExchangeOnlineCredentials(Tenant, ClientId, new string('A', 40), true);
        Assert.Throws<ArgumentException>(() => ExchangeOnlineShellReads.BuildInput(creds, "example.onmicrosoft.com; Remove-Mailbox x", new[] { JohnId }));

        using var input = JsonDocument.Parse(ExchangeOnlineShellReads.BuildInput(creds, "example.onmicrosoft.com", new[] { JohnId, "x' ; Remove-Mailbox y", JohnId }));
        Assert.Equal(new[] { JohnId }, input.RootElement.GetProperty("mailboxes").EnumerateArray().Select(m => m.GetString()));
    }

    [Theory]
    [InlineData("UnAuthorized", "Exchange.ManageAsApp")]
    [InlineData("Module could not be correctly formed. Please run Connect-ExchangeOnline again.", "was given no commands for this app")]
    [InlineData("AADSTS700027: The certificate is not registered", "(AADSTS700027)")]
    [InlineData("The specified module 'ExchangeOnlineManagement' was not loaded", "module is not installed")]
    [InlineData("Invalid provider type specified. CNG", "older key provider")]
    [InlineData("certificate-not-found", "No certificate with that thumbprint")]
    [InlineData("something else entirely", "Exchange PowerShell failed: something else entirely")]
    [InlineData("", "without saying why")]
    public void A_failure_of_Exchange_PowerShell_is_worded_for_an_administrator(string error, string expected) =>
        Assert.Contains(expected, ExchangeOnlineShellReads.Explain(error));

    [Theory]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"ABCDEF0123456789ABCDEF0123456789ABCDEF01\",\"ReadMailboxAccess\":true}", true)]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"ABCDEF0123456789ABCDEF0123456789ABCDEF01\",\"ReadMailboxAccess\":\"true\"}", true)]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"ABCDEF0123456789ABCDEF0123456789ABCDEF01\",\"ReadMailboxAccess\":false}", false)]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"ABCDEF0123456789ABCDEF0123456789ABCDEF01\"}", false)]
    public void Reading_full_access_and_send_as_is_off_unless_the_connection_says_so(string stored, bool expected) =>
        Assert.Equal(expected, ExchangeOnlineCredentialReader.Parse(stored)!.ReadMailboxAccess);

    // ─── litigation hold, archive, mailbox-level forwarding, list owners (Exchange PowerShell) ───

    private static readonly string MailboxFactsOutput =
        "{\"ok\":true,\"failed\":0,\"rows\":["
        + $"{{\"m\":\"{JohnId}\",\"lh\":true,\"lhd\":\"2026-03-04T15:30:00Z\",\"lho\":\"Mary Jones\",\"lhu\":\"Unlimited\",\"ast\":\"Active\",\"an\":\"In-Place Archive -John Smith\",\"aex\":true,\"fs\":\"smtp:john.elsewhere@example.net\",\"fa\":\"\",\"df\":true,\"st\":true,\"sz\":9500000000,\"ic\":120,\"lua\":\"2026-12-20T09:00:00Z\",\"pq\":10000000000,\"wq\":9000000000}},"
        + $"{{\"m\":\"{MaryId}\",\"lh\":false,\"lhd\":null,\"lho\":\"\",\"lhu\":\"Unlimited\",\"ast\":\"None\",\"an\":\"\",\"aex\":false,\"fs\":\"\",\"fa\":\"\",\"df\":false,\"st\":true,\"sz\":1048576,\"ic\":3,\"lua\":\"2026-05-01T00:00:00Z\",\"pq\":null,\"wq\":null}},"
        + $"{{\"m\":\"{SalesId}\",\"lh\":false,\"lhd\":null,\"lho\":\"\",\"lhu\":\"Unlimited\",\"ast\":\"None\",\"an\":\"\",\"aex\":false,\"fs\":\"\",\"fa\":\"Mary Jones\",\"df\":false,\"st\":false,\"sz\":null,\"ic\":null,\"lua\":null,\"pq\":10000000000,\"wq\":9000000000}},"
        + "{\"m\":\"\",\"lh\":true}"
        + "]}";

    private static readonly string ListOwnersOutput =
        "{\"ok\":true,\"failed\":0,\"rows\":["
        + $"{{\"g\":\"{AllStaffId}\",\"o\":[{{\"i\":\"{MaryId}\",\"n\":\"Mary Jones\",\"a\":\"mary.jones@example.com\"}},{{\"i\":\"\",\"n\":\"Old Admin\",\"a\":\"\"}}]}},"
        + $"{{\"g\":\"{FinanceId}\",\"o\":[]}}"
        + "]}";

    private static RecordedShell ShellFor(string? mailboxes = null, string? lists = null, string? access = null) => new(input =>
    {
        using var doc = JsonDocument.Parse(input);
        var stdout = doc.RootElement.GetProperty("operation").GetString() switch
        {
            "mailboxes" => mailboxes,
            "lists" => lists,
            "access" => access,
            _ => null
        };
        return new ExchangeShellRun(true, null, false, stdout ?? "{\"ok\":false,\"error\":\"not recorded\"}", "");
    });

    private static async Task<(List<ConnectorObject> Objects, bool Complete)> RunAskingAsync(RecordedExchange exchange, RecordedShell? shell, string objectClass)
    {
        var source = Source(exchange, shell: shell, readAccess: true);
        var result = await source.EnumerateAsync(objectClass, new SyncProjectScope(), null, CancellationToken.None);
        var objects = new List<ConnectorObject>();
        await foreach (var obj in result.Objects) objects.Add(obj);
        return (objects, result.WasCompleteRead());
    }

    /// <summary>
    /// MAILBOX-HYGIENE-01: the mailbox statistics and quotas from the same read. What Exchange did not answer is left
    /// out, and so is what would be worked out from it: no "unused" without a last action, no "near its limit" on an
    /// unlimited quota or without a size.
    /// </summary>
    [Fact]
    public async Task Mailbox_size_use_and_quota_arrive_on_the_mailbox_and_nothing_is_guessed()
    {
        var (objects, _) = await RunAskingAsync(WithSignInDomain(), ShellFor(mailboxes: MailboxFactsOutput), "mailbox");

        var john = One(objects, $"mailbox/{JohnId}");
        Assert.Equal(true, john.Attributes["mailboxStatisticsRead"]);
        Assert.Equal(9500000000L, john.Attributes["mailboxSizeBytes"]);
        Assert.Equal("8.8 GB", john.Attributes["mailboxSize"]);
        Assert.Equal(120L, john.Attributes["mailboxItemCount"]);
        Assert.Equal("2026-12-20T09:00:00Z", john.Attributes["lastUserActionTime"]);
        Assert.Equal(10000000000L, john.Attributes["sendQuotaBytes"]);
        Assert.Equal(95, john.Attributes["percentOfSendQuota"]);
        Assert.Equal(true, john.Attributes["pastWarningQuota"]);

        var mary = One(objects, $"mailbox/{MaryId}");
        Assert.Equal("1.0 MB", mary.Attributes["mailboxSize"]);
        Assert.Equal("2026-05-01T00:00:00Z", mary.Attributes["lastUserActionTime"]);
        // An unlimited quota: no percentage and no "past the warning".
        Assert.False(mary.Attributes.ContainsKey("sendQuotaBytes"));
        Assert.False(mary.Attributes.ContainsKey("percentOfSendQuota"));
        Assert.False(mary.Attributes.ContainsKey("pastWarningQuota"));

        // Statistics refused for this mailbox: it says so, keeps its quota, and claims no size or use.
        var sales = One(objects, $"mailbox/{SalesId}");
        Assert.Equal(false, sales.Attributes["mailboxStatisticsRead"]);
        Assert.False(sales.Attributes.ContainsKey("mailboxSizeBytes"));
        Assert.False(sales.Attributes.ContainsKey("lastUserActionTime"));
        Assert.False(sales.Attributes.ContainsKey("percentOfSendQuota"));
        Assert.False(sales.Attributes.ContainsKey("pastWarningQuota"));

        // Not asked: no statistics attribute at all.
        var room = One(objects, $"mailbox/{RoomId}");
        Assert.False(room.Attributes.ContainsKey("mailboxStatisticsRead"));
    }

    [Theory]
    [InlineData(0L, "0 bytes")]
    [InlineData(1023L, "1023 bytes")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5.0 GB")]
    [InlineData(150L * 1024 * 1024 * 1024, "150 GB")]
    public void A_mailbox_size_reads_as_people_write_it(long bytes, string words) =>
        Assert.Equal(words, ExchangeOnlineMapping.SizeWords(bytes));

    [Fact]
    public async Task Litigation_hold_archive_and_mailbox_forwarding_arrive_on_the_mailbox_when_the_connection_asks()
    {
        var shell = ShellFor(mailboxes: MailboxFactsOutput);
        var (objects, complete) = await RunAskingAsync(WithSignInDomain(), shell, "mailbox");

        Assert.True(complete);
        Assert.Equal(5, objects.Count);
        var run = Assert.Single(shell.Runs);
        using (var input = JsonDocument.Parse(run.Input))
        {
            Assert.Equal("mailboxes", input.RootElement.GetProperty("operation").GetString());
            Assert.Equal("example.onmicrosoft.com", input.RootElement.GetProperty("organization").GetString());
        }

        var john = One(objects, $"mailbox/{JohnId}");
        Assert.Equal(true, john.Attributes["mailboxFactsRead"]);
        Assert.Equal(true, john.Attributes["litigationHoldEnabled"]);
        Assert.Equal("2026-03-04T15:30:00Z", john.Attributes["litigationHoldDate"]);
        Assert.Equal("Mary Jones", john.Attributes["litigationHoldOwner"]);
        Assert.Equal("Unlimited", john.Attributes["litigationHoldDuration"]);
        Assert.Equal("Active", john.Attributes["archiveStatus"]);
        Assert.Equal(true, john.Attributes["hasArchive"]);
        Assert.Equal("In-Place Archive -John Smith", john.Attributes["archiveName"]);
        Assert.Equal(true, john.Attributes["autoExpandingArchiveEnabled"]);
        // What PowerShell says about forwarding wins over the record's own copy, and is judged inside or outside.
        Assert.Equal("john.elsewhere@example.net", john.Attributes["forwardingSmtpAddress"]);
        Assert.Equal(true, john.Attributes["deliverToMailboxAndForward"]);
        Assert.Contains("john.elsewhere@example.net", (List<string>)john.Attributes["forwardsOutsideTo"]!);

        var mary = One(objects, $"mailbox/{MaryId}");
        Assert.Equal(true, mary.Attributes["mailboxFactsRead"]);
        Assert.Equal(false, mary.Attributes["litigationHoldEnabled"]);
        Assert.Equal("None", mary.Attributes["archiveStatus"]);
        Assert.Equal(false, mary.Attributes["hasArchive"]);
        // No hold, so nothing is said about who placed one or for how long.
        Assert.False(mary.Attributes.ContainsKey("litigationHoldDuration"));
        Assert.False(mary.Attributes.ContainsKey("litigationHoldOwner"));
        Assert.False(mary.Attributes.ContainsKey("forwardingSmtpAddress"));

        // Forwarding to another recipient of the organisation.
        Assert.Equal("Mary Jones", One(objects, $"mailbox/{SalesId}").Attributes["forwardingAddress"]);

        // A mailbox PowerShell did not answer for says so and claims nothing.
        var room = One(objects, $"mailbox/{RoomId}");
        Assert.Equal(false, room.Attributes["mailboxFactsRead"]);
        Assert.False(room.Attributes.ContainsKey("litigationHoldEnabled"));
        Assert.False(room.Attributes.ContainsKey("hasArchive"));
    }

    [Theory]
    [InlineData("{\"ok\":false,\"error\":\"UnAuthorized\"}")]
    [InlineData("nothing useful")]
    public async Task When_Exchange_PowerShell_cannot_answer_mailboxes_still_arrive_complete_and_say_the_facts_were_not_read(string stdout)
    {
        var (objects, complete) = await RunAskingAsync(WithSignInDomain(), ShellFor(mailboxes: stdout), "mailbox");

        Assert.Equal(5, objects.Count);
        Assert.True(complete);   // every mailbox was seen; only some facts about them were not
        Assert.All(objects, o =>
        {
            Assert.Equal(false, o.Attributes["mailboxFactsRead"]);
            Assert.False(o.Attributes.ContainsKey("hasArchive"));
        });
        // The recording's own copy of a hold flag (John's) is still passed on.
        Assert.Equal(false, One(objects, $"mailbox/{JohnId}").Attributes["litigationHoldEnabled"]);
    }

    [Fact]
    public async Task A_connection_that_did_not_ask_gets_no_word_about_those_facts_and_starts_nothing()
    {
        var shell = ShellFor(mailboxes: MailboxFactsOutput, lists: ListOwnersOutput);
        var mailboxes = Source(WithSignInDomain(), shell: shell, readAccess: false);
        var seen = new List<ConnectorObject>();
        await foreach (var o in mailboxes.ReadAsync("mailbox", new SyncProjectScope(), CancellationToken.None)) seen.Add(o);
        await foreach (var o in mailboxes.ReadAsync("distributionlist", new SyncProjectScope(), CancellationToken.None)) seen.Add(o);

        Assert.Empty(shell.Runs);
        Assert.All(seen, o =>
        {
            Assert.False(o.Attributes.ContainsKey("mailboxFactsRead"));
            Assert.False(o.Attributes.ContainsKey("ownersRead"));
            Assert.False(o.Attributes.ContainsKey("ownerCount"));
        });
    }

    [Fact]
    public async Task Distribution_list_owners_arrive_linked_when_the_connection_asks_and_are_asked_for_once()
    {
        var shell = ShellFor(lists: ListOwnersOutput);
        var (objects, complete) = await RunAskingAsync(WithSignInDomain(), shell, "distributionlist");

        Assert.True(complete);
        Assert.Equal(2, objects.Count);
        var run = Assert.Single(shell.Runs);
        using (var input = JsonDocument.Parse(run.Input))
            Assert.Equal("lists", input.RootElement.GetProperty("operation").GetString());

        var allStaff = One(objects, $"distributionlist/{AllStaffId}");
        Assert.Equal(true, allStaff.Attributes["ownersRead"]);
        Assert.Equal(2, allStaff.Attributes["ownerCount"]);
        // Only the owner Exchange could place is linked; both are named.
        Assert.Equal(new[] { MaryId }, (List<string>)allStaff.Attributes["ownerIds"]!);
        Assert.Equal(new[] { "Mary Jones", "Old Admin" }, (List<string>)allStaff.Attributes["ownerNames"]!);
        Assert.Equal(3, allStaff.Attributes["memberCount"]);   // members are unchanged by the owner read

        var finance = One(objects, $"distributionlist/{FinanceId}");
        Assert.Equal(true, finance.Attributes["ownersRead"]);
        Assert.Equal(0, finance.Attributes["ownerCount"]);
        Assert.False(finance.Attributes.ContainsKey("ownerIds"));
    }

    [Fact]
    public async Task When_owners_cannot_be_read_lists_still_arrive_complete_and_say_so()
    {
        var (objects, complete) = await RunAskingAsync(WithSignInDomain(), ShellFor(lists: "{\"ok\":false,\"error\":\"UnAuthorized\"}"), "distributionlist");

        Assert.Equal(2, objects.Count);
        Assert.True(complete);
        Assert.All(objects, o =>
        {
            Assert.Equal(false, o.Attributes["ownersRead"]);
            Assert.False(o.Attributes.ContainsKey("ownerCount"));
        });
    }

    [Fact]
    public async Task With_no_distribution_list_to_ask_about_Exchange_PowerShell_is_not_started()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain") ? Json(AcceptedDomainsWithSignInDomain)
                : sent.Uri.AbsolutePath.EndsWith("/v1.0/groups") ? Json("{\"value\":[]}") : null
        };
        var shell = ShellFor(lists: ListOwnersOutput);
        var (objects, complete) = await RunAskingAsync(exchange, shell, "distributionlist");

        Assert.Empty(objects);
        Assert.True(complete);
        Assert.Empty(shell.Runs);
    }

    [Theory]
    [InlineData("mailbox")]
    [InlineData("distributionlist")]
    [InlineData("mailboxpermission")]
    public async Task Every_attribute_a_record_carries_when_the_connection_asks_has_a_template_row(string objectClass)
    {
        var known = AttributeTemplateCatalog.Get(ExchangeOnlineAdapter.Type, objectClass)!.Select(e => e.SourceAttribute).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (objects, _) = await RunAskingAsync(WithSignInDomain(), ShellFor(MailboxFactsOutput, ListOwnersOutput, AccessOutput), objectClass);

        Assert.NotEmpty(objects);
        var carried = objects.SelectMany(o => o.Attributes.Keys).Where(k => k is not ("objectGuid" or "objectClass")).Distinct(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Array.Empty<string>(), carried.Where(k => !known.Contains(k)).ToArray());
    }

    [Fact]
    public void The_script_fits_on_a_command_line()
    {
        // The host passes the script as one encoded argument. Windows allows a process 32,767 characters of command
        // line; the script as it stands takes about 12,400. Past the limit the process would not start at all.
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(ExchangeOnlineShellScript.Text));
        Assert.InRange(encoded.Length, 1, 24000);
    }

    [Fact]
    public void Only_the_three_reads_the_script_knows_can_be_asked_for()
    {
        var creds = new ExchangeOnlineCredentials(Tenant, ClientId, new string('A', 40), true);
        foreach (var operation in new[] { "access", "mailboxes", "lists" })
        {
            using var input = JsonDocument.Parse(ExchangeOnlineShellReads.BuildInput(operation, creds, "example.onmicrosoft.com"));
            Assert.Equal(operation, input.RootElement.GetProperty("operation").GetString());
            Assert.Contains($"'{operation}' {{", ExchangeOnlineShellScript.Text);
        }
        Assert.Throws<ArgumentException>(() => ExchangeOnlineShellReads.BuildInput("Set-Mailbox", creds, "example.onmicrosoft.com"));
        Assert.Contains("default { throw 'unknown operation' }", ExchangeOnlineShellScript.Text);
    }

    // ─── distribution list ────────────────────────────────────────────────

    [Fact]
    public async Task Distribution_lists_arrive_with_their_kind_and_every_page_of_members_and_a_Microsoft_365_group_is_left_out()
    {
        var exchange = new RecordedExchange();
        var (objects, complete) = await RunAsync(exchange, "distributionlist");

        Assert.True(complete);
        Assert.Equal(2, objects.Count);
        Assert.DoesNotContain(objects, o => o.SourceId.Contains(ProjectTeamId));

        var allStaff = One(objects, $"distributionlist/{AllStaffId}");
        Assert.Equal("distributionlist", allStaff.ObjectClass);
        Assert.Equal(AllStaffId, allStaff.Attributes["entraObjectId"]);
        Assert.Equal("DistributionList", allStaff.Attributes["listKind"]);
        Assert.Equal("all.staff@example.com", allStaff.Attributes["mail"]);
        Assert.Equal(true, allStaff.Attributes["membersRead"]);
        Assert.Equal(3, allStaff.Attributes["memberCount"]);
        Assert.Equal(new[] { JohnId, MaryId, SalesId }, (List<string>)allStaff.Attributes["memberEntraObjectIds"]!);

        var finance = One(objects, $"distributionlist/{FinanceId}");
        Assert.Equal("MailEnabledSecurityGroup", finance.Attributes["listKind"]);
        Assert.Equal(new[] { MaryId }, (List<string>)finance.Attributes["memberEntraObjectIds"]!);

        // The list of mail-enabled groups is one of Graph's advanced queries; it is asked the way Graph requires.
        var listRequest = Assert.Single(exchange.Requests, r => r.Uri.AbsolutePath.EndsWith("/v1.0/groups"));
        Assert.Equal("eventual", listRequest.Consistency);
        // No members were asked for the group that is not reported.
        Assert.DoesNotContain(exchange.Requests, r => r.Uri.AbsolutePath.Contains(ProjectTeamId));
    }

    [Fact]
    public async Task When_members_may_not_be_read_lists_still_arrive_and_claim_no_count()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/members")
                ? Json("{\"error\":{\"code\":\"Authorization_RequestDenied\"}}", HttpStatusCode.Forbidden)
                : null
        };
        var (objects, _) = await RunAsync(exchange, "distributionlist");

        Assert.Equal(2, objects.Count);
        Assert.All(objects, o =>
        {
            Assert.Equal(false, o.Attributes["membersRead"]);
            Assert.False(o.Attributes.ContainsKey("memberCount"));
        });
        Assert.Single(exchange.Requests, r => r.Uri.AbsolutePath.EndsWith("/members"));
    }

    // ─── mail contact, accepted domain ────────────────────────────────────

    [Fact]
    public async Task Mail_contacts_arrive_with_their_address_and_who_they_are()
    {
        var (objects, complete) = await RunAsync(new RecordedExchange(), "mailcontact");

        Assert.True(complete);
        var contact = Assert.Single(objects);
        Assert.Equal($"mailcontact/{ContactId}", contact.SourceId);
        Assert.Equal("mailcontact", contact.ObjectClass);
        Assert.Equal("Robert Brown (Supplier)", contact.Attributes["displayName"]);
        Assert.Equal("robert.brown@example.org", contact.Attributes["mail"]);
        Assert.Equal("SMTP:robert.brown@example.org", contact.Attributes["proxyAddresses"]);
        Assert.Equal("A Supplier", contact.Attributes["companyName"]);
        Assert.Equal("Account Manager", contact.Attributes["jobTitle"]);
        Assert.False(contact.Attributes.ContainsKey("entraObjectId"));   // a contact is nobody's account
    }

    [Fact]
    public async Task Accepted_domains_arrive_from_a_bare_list_answer()
    {
        var (objects, complete) = await RunAsync(new RecordedExchange(), "accepteddomain");

        Assert.True(complete);
        Assert.Equal(2, objects.Count);
        var main = One(objects, "accepteddomain/example.com");
        Assert.Equal("Authoritative", main.Attributes["domainType"]);
        Assert.Equal(true, main.Attributes["isDefault"]);
        Assert.Equal("InternalRelay", One(objects, "accepteddomain/mail.example.com").Attributes["domainType"]);
    }

    // ─── the template knows every attribute a record carries ──────────────

    [Theory]
    [InlineData("mailbox")]
    [InlineData("mailboxpermission")]
    [InlineData("distributionlist")]
    [InlineData("mailcontact")]
    [InlineData("accepteddomain")]
    public async Task Every_attribute_a_record_carries_has_a_template_row(string objectClass)
    {
        var template = AttributeTemplateCatalog.Get(ExchangeOnlineAdapter.Type, objectClass);
        Assert.NotNull(template);
        var known = template!.Select(e => e.SourceAttribute).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var (objects, _) = await RunAsync(new RecordedExchange(), objectClass);
        Assert.NotEmpty(objects);
        var carried = objects.SelectMany(o => o.Attributes.Keys)
            .Where(k => k is not ("objectGuid" or "objectClass")).Distinct(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Array.Empty<string>(), carried.Where(k => !known.Contains(k)).ToArray());
        Assert.Contains("id", known);
    }

    [Fact]
    public void The_generator_asks_only_for_classes_the_source_reads()
    {
        var generator = new SyncProjectGenerator(null!);
        foreach (var mode in Enum.GetValues<GenerationMode>())
        {
            var classes = generator.GetObjectClasses(ExchangeOnlineAdapter.Type, mode);
            Assert.Equal(5, classes.Count);
            Assert.All(classes, c => Assert.True(ExchangeOnlineSource.IsSupportedClass(c), c));
        }

        var blueprint = Assert.Single(SyncProjectBlueprintCatalog.All, b => b.SourceSystemType == ExchangeOnlineAdapter.Type);
        Assert.All(blueprint.ExplicitClasses!, c => Assert.True(ExchangeOnlineSource.IsSupportedClass(c), c));
    }

    [Fact]
    public async Task A_class_the_source_does_not_read_is_refused_by_name()
    {
        var exchange = new RecordedExchange();
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => RunAsync(exchange, "user"));
        Assert.Contains("'user'", ex.Message);
        Assert.Empty(exchange.Requests);
    }

    // ─── read-only, and where the sign-in goes ────────────────────────────

    [Fact]
    public async Task Every_request_of_every_class_is_a_read()
    {
        var exchange = new RecordedExchange();
        foreach (var objectClass in ExchangeOnlineMapping.SupportedClasses)
            await RunAsync(exchange, objectClass);

        Assert.NotEmpty(exchange.Requests);
        foreach (var request in exchange.Requests)
        {
            Assert.Equal($"Bearer {Token}", request.Authorization);
            if (request.Uri.Host == "graph.microsoft.com")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Null(request.Body);
            }
            else
            {
                Assert.Equal("outlook.office365.com", request.Uri.Host);
                Assert.Equal(HttpMethod.Post, request.Method);   // the service takes every cmdlet, reads included, as a POST
                Assert.StartsWith("Get-", CmdletOf(request));
                Assert.StartsWith($"/adminapi/v2.0/{Tenant}/", request.Uri.AbsolutePath);
                Assert.Equal($"APP:SystemMailbox{{bb558c35-97f1-4cb9-8ff7-d53741dc928c}}@{Tenant}", request.Anchor);
            }
        }

        var cmdlets = exchange.Requests.Where(r => r.Body is not null).Select(CmdletOf).Distinct().OrderBy(c => c).ToArray();
        Assert.Equal(new[] { "Get-AcceptedDomain", "Get-Mailbox" }, cmdlets);
    }

    [Fact]
    public async Task The_next_page_is_asked_with_the_same_cmdlet_and_every_mailbox_is_asked_for()
    {
        var exchange = new RecordedExchange();
        await RunAsync(exchange, "mailboxpermission");

        var pages = exchange.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/Mailbox")).ToList();
        Assert.Equal(2, pages.Count);
        Assert.Equal("?page=2", pages[1].Uri.Query);
        Assert.Equal(pages[0].Body, pages[1].Body);
        using var body = JsonDocument.Parse(pages[0].Body!);
        Assert.Equal("Unlimited", body.RootElement.GetProperty("CmdletInput").GetProperty("Parameters").GetProperty("ResultSize").GetString());
    }

    [Fact]
    public async Task A_next_page_link_to_another_host_is_refused_and_the_sign_in_never_goes_there()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/v1.0/contacts")
                ? Json("{\"value\":[],\"@odata.nextLink\":\"https://graph.microsoft.com.example.net/v1.0/contacts?page=2\"}")
                : null
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(exchange, "mailcontact"));

        Assert.Contains("graph.microsoft.com.example.net", ex.Message);
        Assert.All(exchange.Requests, r => Assert.Equal("graph.microsoft.com", r.Uri.Host));
    }

    [Theory]
    [InlineData("https://graph.microsoft.com/v1.0/contacts", true, false)]
    [InlineData("https://outlook.office365.com/adminapi/v2.0/x/Mailbox", false, true)]
    [InlineData("http://graph.microsoft.com/v1.0/contacts", false, false)]
    [InlineData("https://evilgraph.microsoft.com/v1.0/contacts", false, false)]
    [InlineData("https://outlook.office365.com.example.org/adminapi", false, false)]
    public void The_sign_in_is_sent_only_to_the_two_services_over_https(string url, bool graph, bool exchangeHost)
    {
        Assert.Equal(graph, ExchangeOnlineSource.IsGraphHost(new Uri(url)));
        Assert.Equal(exchangeHost, ExchangeOnlineSource.IsExchangeHost(new Uri(url)));
    }

    // ─── refusals, throttling, completeness ───────────────────────────────

    [Fact]
    public async Task A_refused_mailbox_read_fails_with_what_to_grant_and_no_address_or_message_text()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/Mailbox")
                ? Json("{\"error\":{\"code\":\"Forbidden\",\"message\":\"The role assigned to application 2222 is not supported at https://outlook.office365.com/adminapi\"}}", HttpStatusCode.Forbidden)
                : null
        };

        var ex = await Assert.ThrowsAsync<ExchangeReadException>(() => RunAsync(exchange, "mailboxpermission"));

        Assert.Equal(
            "Exchange Online: mailboxes could not be read (403 Forbidden). The app registration needs the Exchange.AdminAPI.ManageAsApp application permission with admin consent, and membership of an Exchange role group that may view recipients and configuration.",
            ex.Message);
        Assert.DoesNotContain("https://", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Fact]
    public async Task A_failure_that_is_not_a_refusal_names_no_permission()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/v1.0/contacts") ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null
        };
        var ex = await Assert.ThrowsAsync<ExchangeReadException>(() => RunAsync(exchange, "mailcontact"));
        Assert.Equal("Exchange Online: mail contacts could not be read (500).", ex.Message);
    }

    [Fact]
    public async Task A_throttled_read_waits_as_long_as_it_is_told_and_then_finishes()
    {
        var throttledOnce = false;
        var exchange = new RecordedExchange();
        exchange.Override = sent =>
        {
            if (!sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain") || throttledOnce) return null;
            throttledOnce = true;
            return Throttled(7);
        };
        var waits = new List<TimeSpan>();

        var (objects, complete) = await RunAsync(exchange, "accepteddomain", waits: waits);

        Assert.Equal(2, objects.Count);
        Assert.True(complete);
        Assert.Equal(new[] { TimeSpan.FromSeconds(7) }, waits);
    }

    [Fact]
    public async Task A_service_that_never_stops_throttling_fails_the_read_after_five_retries()
    {
        var exchange = new RecordedExchange { Override = _ => Throttled(3600) };
        var waits = new List<TimeSpan>();

        await Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(exchange, "accepteddomain", waits: waits));

        Assert.Equal(5, waits.Count);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromSeconds(60), w));   // an hour asked, a minute waited
    }

    [Fact]
    public async Task A_read_cut_short_by_a_limit_is_not_a_complete_read()
    {
        var (objects, complete) = await RunAsync(new RecordedExchange(), "mailbox", maxObjects: 2);

        Assert.Equal(2, objects.Count);
        Assert.False(complete);
    }

    [Fact]
    public async Task A_read_that_fails_part_way_is_not_a_complete_read()
    {
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.Query == "?page=2" && sent.Uri.AbsolutePath.EndsWith("/Mailbox")
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : null
        };
        var source = Source(exchange);
        var result = await source.EnumerateAsync("mailbox", new SyncProjectScope(), null, CancellationToken.None);

        var seen = 0;
        await Assert.ThrowsAsync<ExchangeReadException>(async () =>
        {
            await foreach (var _ in result.Objects) seen++;
        });

        Assert.Equal(3, seen);
        Assert.False(result.WasCompleteRead());
    }

    [Fact]
    public async Task The_connection_test_reads_and_reports_each_service()
    {
        var ok = await Source(new RecordedExchange()).TestConnectionAsync(CancellationToken.None);
        Assert.True(ok.IsSuccessful, ok.Message);
        Assert.Contains("2 accepted domain(s)", ok.Message);

        var refusing = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/v1.0/contacts")
                ? Json("{\"error\":{\"code\":\"Authorization_RequestDenied\"}}", HttpStatusCode.Forbidden)
                : null
        };
        var refused = await Source(refusing).TestConnectionAsync(CancellationToken.None);
        Assert.False(refused.IsSuccessful);
        Assert.Contains("OrgContact.Read.All", refused.Message);
        Assert.All(refusing.Requests, r => Assert.True(r.Method == HttpMethod.Get || CmdletOf(r)!.StartsWith("Get-")));
    }

    // ─── nothing that looks like a secret is passed on ────────────────────

    [Fact]
    public async Task Nothing_under_a_name_that_suggests_a_secret_is_passed_on()
    {
        var (objects, _) = await RunAsync(new RecordedExchange(), "mailbox");

        Assert.DoesNotContain(objects.SelectMany(o => o.Attributes.Keys), SecretFieldNames.LooksSecret);
        Assert.DoesNotContain(objects.SelectMany(o => o.Attributes.Values).OfType<string>(), v => v.Contains("must-never-be-passed-on"));

        var attrs = new Dictionary<string, object?>();
        ExchangeOnlineMapping.Put(attrs, "clientSecret", "x");
        ExchangeOnlineMapping.Put(attrs, "recoveryKey", "x");
        ExchangeOnlineMapping.Put(attrs, "accessToken", "x");
        ExchangeOnlineMapping.Put(attrs, "alias", "kept");
        Assert.Equal(new[] { "alias" }, attrs.Keys);
    }

    // ─── the stored sign-in ───────────────────────────────────────────────

    [Fact]
    public void The_stored_sign_in_is_three_public_values_and_a_thumbprint_is_read_as_typed()
    {
        var creds = ExchangeOnlineCredentialReader.Parse(
            "{\"TenantId\":\" 11111111-1111-1111-1111-111111111111 \",\"ClientId\":\"22222222-2222-2222-2222-222222222222\","
            + "\"CertificateThumbprint\":\"\u200eab cd ef 01 23 45 67 89 ab cd ef 01 23 45 67 89 ab cd ef 01\"}");

        Assert.NotNull(creds);
        Assert.Equal(Tenant, creds!.TenantId);
        Assert.Equal("ABCDEF0123456789ABCDEF0123456789ABCDEF01", creds.CertificateThumbprint);
    }

    [Theory]
    [InlineData("{\"TenantId\":\"example.onmicrosoft.com/../x\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"ABCDEF0123456789ABCDEF0123456789ABCDEF01\"}")]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"not a thumbprint\"}")]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"c\",\"CertificateThumbprint\":\"ABCDEF\"}")]
    [InlineData("{\"TenantId\":\"11111111-1111-1111-1111-111111111111\",\"ClientId\":\"\",\"CertificateThumbprint\":\"ABCDEF0123456789ABCDEF0123456789ABCDEF01\"}")]
    [InlineData("not json")]
    [InlineData("")]
    public void An_incomplete_or_malformed_sign_in_is_no_sign_in(string stored) =>
        Assert.Null(ExchangeOnlineCredentialReader.Parse(stored));

    [Fact]
    public void The_connection_asks_for_no_secret()
    {
        var adapter = new ExchangeOnlineAdapter(null!, null!);
        var fields = Assert.Single(adapter.CredentialTypes).Fields;

        Assert.Equal(new[] { "TenantId", "ClientId", "CertificateThumbprint", "ReadMailboxAccess" }, fields.Select(f => f.Key));
        Assert.DoesNotContain(fields, f => f.IsSecret);
        Assert.True(fields.Single(f => f.Key == "ReadMailboxAccess").IsBoolean);
        Assert.False(fields.Single(f => f.Key == "ReadMailboxAccess").IsRequired);
        Assert.True(adapter.SupportsSource);
        Assert.False(adapter.SupportsSink);
        Assert.Null(adapter.CreateSink(Guid.NewGuid()));
    }

    // ─── the shared HTTPS call ────────────────────────────────────────────

    [Theory]
    [InlineData("{\"error\":{\"code\":\"ErrorAccessDenied\",\"message\":\"text with user@example.com\"}}", "ErrorAccessDenied")]
    [InlineData("{\"error\":\"invalid_client\",\"error_description\":\"long text\"}", "invalid_client")]
    [InlineData("{\"error\":{\"code\":\"Bad code <script> https://x\"}}", "Badcodescripthttpsx")]
    [InlineData("{\"message\":\"no code here\"}", null)]
    [InlineData("<html>gateway</html>", null)]
    [InlineData("", null)]
    public void Only_the_short_code_of_a_failed_answer_is_kept(string body, string? expected) =>
        Assert.Equal(expected, BearerJsonHttp.ErrorCodeOf(body));

    [Fact]
    public void The_wait_a_service_asks_for_is_kept_between_one_second_and_one_minute()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), BearerJsonHttp.RetryAfterOf(Throttled(86400)));
        Assert.Equal(TimeSpan.FromSeconds(12), BearerJsonHttp.RetryAfterOf(Throttled(12)));
        Assert.Equal(TimeSpan.FromSeconds(5), BearerJsonHttp.RetryAfterOf(new HttpResponseMessage((HttpStatusCode)429)));
    }
}
