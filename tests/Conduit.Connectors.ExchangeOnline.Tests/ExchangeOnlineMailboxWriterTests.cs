using System.Text.Json;
using System.Text.RegularExpressions;
using Conduit.Connectors.ExchangeOnline;
using Xunit;
using static Conduit.Connectors.ExchangeOnline.Tests.RecordedExchange;

namespace Conduit.Connectors.ExchangeOnline.Tests;

/// <summary>
/// EXCHANGE-ONLINE-WRITE-01. The write script and the class that feeds it, proven against recorded PowerShell
/// output: no organisation is changed by any test here.
/// </summary>
public class ExchangeOnlineMailboxWriterTests
{
    private static readonly ExchangeOnlineCredentials Creds = new(Tenant, ClientId, new string('A', 40));

    private const string After =
        "{\"ok\":true,\"addresses\":[\"SMTP:mary.jones@example.com\",\"smtp:m.jones@example.com\"],\"primary\":\"mary.jones@example.com\","
        + "\"hidden\":false,\"forwardingSmtp\":\"smtp:mary.elsewhere@example.com\",\"forwardingAddress\":\"\",\"keepCopy\":true}";

    private static (ExchangeOnlineMailboxWriter Writer, RecordedShell Shell) Writer(string stdout = After, string? organization = "example.onmicrosoft.com") =>
        Writer(new RecordedShell(stdout), organization);

    private static (ExchangeOnlineMailboxWriter Writer, RecordedShell Shell) Writer(RecordedShell shell, string? organization = "example.onmicrosoft.com") =>
        (ExchangeOnlineMailboxWriter.ForTest(shell, Creds, organization, organization is null ? "no organisation" : null), shell);

    // ─── the script ───────────────────────────────────────────────────────

    [Fact]
    public void The_write_script_loads_seven_cmdlets_and_names_no_other_that_changes_anything()
    {
        var script = ExchangeOnlineWriteScript.Text;
        Assert.NotNull(typeof(ExchangeOnlineWriteScript).GetField(nameof(ExchangeOnlineWriteScript.Text))!.GetRawConstantValue());
        Assert.Contains("-CommandName Get-Mailbox,Set-Mailbox,Set-MailboxAutoReplyConfiguration,Add-MailboxPermission,Remove-MailboxPermission,Add-RecipientPermission,Remove-RecipientPermission", script);

        var cmdlets = Regex.Matches(script, @"\b([A-Z][A-Za-z]+)-([A-Z][A-Za-z]+)\b").Select(m => m.Value).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            "Add-MailboxPermission", "Add-RecipientPermission", "Connect-ExchangeOnline", "ConvertFrom-Json", "ConvertTo-Json",
            "Disconnect-ExchangeOnline", "Get-Item", "Get-Mailbox", "Import-Module", "New-Object", "Out-Null",
            "Remove-MailboxPermission", "Remove-RecipientPermission", "Set-Mailbox", "Set-MailboxAutoReplyConfiguration"
        }, cmdlets);

        // Nothing removes a mailbox, a user or a licence, and nothing is evaluated as script.
        foreach (var never in new[] { "Remove-Mailbox ", "Disable-Mailbox", "New-Mailbox", "Set-User", "Set-CASMailbox", "Invoke-Expression", "iex ", "$args", "$env:" })
            Assert.DoesNotContain(never, script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[Console]::In.ReadToEnd() | ConvertFrom-Json", script);
        Assert.Contains("default { throw 'unknown operation' }", script);
        // Nothing but a literal follows a call operator, and no script block is built from text.
        foreach (var never in new[] { "& $", ". $", ".Invoke(", "[scriptblock]", "Add-Type", "-EncodedCommand", "Start-Process" })
            Assert.DoesNotContain(never, script, StringComparison.OrdinalIgnoreCase);
        // Every cmdlet, whatever its capitals, is one of the list above.
        Assert.DoesNotContain(Regex.Matches(script, @"(?<![\w$.'])[a-z]+-[a-z]+(?=\s)", RegexOptions.IgnoreCase).Select(m => m.Value),
            c => !cmdlets.Contains(c, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_write_script_checks_the_mailbox_and_the_holder_before_any_change_and_answers_with_the_mailbox_afterwards()
    {
        var script = ExchangeOnlineWriteScript.Text.Replace("\r\n", "\n");
        int At(string text)
        {
            var at = script.IndexOf(text, StringComparison.Ordinal);
            Assert.True(at > 0, "missing: " + text);
            Assert.Equal(at, script.LastIndexOf(text, StringComparison.Ordinal));
            return at;
        }

        var order = new[]
        {
            At("if ($mailbox -notmatch $guid) { throw 'mailbox' }"),
            At("if ($access -and ($trustee -notmatch $guid)) { throw 'trustee' }"),
            At("$before = Get-Mailbox -Identity $mailbox"),
            // The id Exchange holds for the mailbox it found must be the one named: -Identity also takes other ids.
            At("if ([string]$before.ExternalDirectoryObjectId -ne $mailbox) { throw 'not-that-mailbox' }"),
            At("if ($before.IsDirSynced) { throw 'directory-synced' }"),
            At("{ throw 'system-mailbox' }"),
            At("$holder = Get-Mailbox -Identity $trustee -ErrorAction SilentlyContinue"),
            At("if (-not $holder) { throw 'holder-not-found' }"),
            At("if ([string]$holder.ExternalDirectoryObjectId -ne $trustee) { throw 'not-that-holder' }"),
            At("if ([string]$holder.RecipientTypeDetails -ne 'UserMailbox') { throw 'holder-not-a-user-mailbox' }"),
            At("if ($holder.AccountDisabled) { throw 'holder-disabled' }"),
            // A forward that says whose address it goes to: that account's own mailbox is read and held to the same.
            At("$target = Get-Mailbox -Identity $forwardToId -ErrorAction SilentlyContinue"),
            At("if (-not $target) { throw 'target-not-found' }"),
            At("if ([string]$target.ExternalDirectoryObjectId -ne $forwardToId) { throw 'not-that-target' }"),
            At("if ([string]$target.RecipientTypeDetails -ne 'UserMailbox') { throw 'target-not-a-user-mailbox' }"),
            At("if ($target.AccountDisabled) { throw 'target-disabled' }"),
            At("if (-not ($own -contains ('smtp:' + [string]$in.forwardTo))) { throw 'target-address' }"),
            At("switch ($operation)"),
            At("if ($operation -ne 'read') { $changed = $true }"),
            At("$after = Get-Mailbox -Identity $mailbox"),
            At("[pscustomobject]@{ ok = $false; begun = $begun; changed = $changed; error = [string]$_.Exception.Message }"),
            At("finally {"),
        };
        Assert.Equal(order.OrderBy(i => i), order);

        // The id patterns match the whole value: no trailing line.
        Assert.Contains(@"$guid = '\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z'", script);
        // Signing out cannot change the answer: it happens once, after it, and its failure is swallowed.
        Assert.Single(Regex.Matches(script, "Disconnect-ExchangeOnline"));
        Assert.True(script.IndexOf("Disconnect-ExchangeOnline", StringComparison.Ordinal) > order[^1]);
        // Each of the thirteen commands that change something is run right after the flag that says so, and the flag is set nowhere else.
        Assert.Equal(13, Regex.Matches(script, @"\$begun = \$true(; |\n\s+)(Set-Mailbox|Set-MailboxAutoReplyConfiguration|Add-MailboxPermission|Remove-MailboxPermission|Add-RecipientPermission|Remove-RecipientPermission) -Identity \$mailbox ").Count);
        Assert.Equal(13, Regex.Matches(script, @"\$begun = \$true").Count);
        Assert.Equal(13, Regex.Matches(script, @"(Set-Mailbox|Set-MailboxAutoReplyConfiguration|Add-MailboxPermission|Remove-MailboxPermission|Add-RecipientPermission|Remove-RecipientPermission) -Identity").Count);
        // Thirteen changes and the sign-out.
        Assert.Equal(14, Regex.Matches(script, @"-Confirm:\$false").Count);
    }

    [Fact]
    public void The_write_script_writes_an_address_list_only_while_the_mailbox_still_has_the_list_it_was_worked_out_from()
    {
        var script = ExchangeOnlineWriteScript.Text.Replace("\r\n", "\n");
        var compare = script.IndexOf("if ($now.Count -ne $expected.Count) { throw 'list-changed' }", StringComparison.Ordinal);
        var each = script.IndexOf("foreach ($a in $expected) { if (-not ($now -ccontains $a)) { throw 'list-changed' } }", StringComparison.Ordinal);
        var write = script.IndexOf("Set-Mailbox -Identity $mailbox -EmailAddresses $list.ToArray() -Confirm:$false", StringComparison.Ordinal);

        Assert.True(compare > 0 && compare < each && each < write);
        Assert.Contains("foreach ($a in @($before.EmailAddresses)) { $now.Add([string]$a) }", script);
    }

    [Fact]
    public void Both_scripts_fit_on_a_command_line_and_the_read_script_still_cannot_change_anything()
    {
        Assert.InRange(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(ExchangeOnlineWriteScript.Text)).Length, 1, 24000);
        foreach (var verb in new[] { "Set-", "Add-", "Remove-", "New-", "Enable-", "Disable-" })
            Assert.DoesNotContain(verb, ExchangeOnlineShellScript.Text.Replace("New-Object", ""));
    }

    // ─── what reaches the script ──────────────────────────────────────────

    [Fact]
    public async Task A_change_goes_to_the_write_script_only_and_the_answer_is_the_mailbox_afterwards()
    {
        var (writer, shell) = Writer();

        var result = await writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Empty(shell.Runs);   // the read script was not used
        var write = Assert.Single(shell.Writes);
        Assert.Equal(TimeSpan.FromMinutes(5), write.Timeout);
        using var input = JsonDocument.Parse(write.Input);
        Assert.Equal("setHidden", input.RootElement.GetProperty("operation").GetString());
        Assert.Equal(MaryId, input.RootElement.GetProperty("mailbox").GetString());
        Assert.True(input.RootElement.GetProperty("hidden").GetBoolean());
        Assert.Equal("example.onmicrosoft.com", input.RootElement.GetProperty("organization").GetString());
        Assert.Equal(ClientId, input.RootElement.GetProperty("appId").GetString());

        Assert.Equal(new[] { "SMTP:mary.jones@example.com", "smtp:m.jones@example.com" }, result.Addresses);
        Assert.Equal("mary.jones@example.com", result.PrimaryAddress);
        Assert.Equal(false, result.Hidden);
        Assert.Equal("mary.elsewhere@example.com", result.ForwardingSmtpAddress);
        Assert.Null(result.ForwardingAddress);
        Assert.Equal(true, result.KeepCopy);
    }

    [Fact]
    public async Task Reading_for_the_sync_never_reaches_the_write_script()
    {
        var shell = new RecordedShell("{\"ok\":true,\"failed\":0,\"rows\":[]}");
        var exchange = new RecordedExchange
        {
            Override = sent => sent.Uri.AbsolutePath.EndsWith("/AcceptedDomain") ? Json(AcceptedDomainsWithSignInDomain) : null
        };
        var source = Source(exchange, shell: shell, readAccess: true);
        foreach (var objectClass in ExchangeOnlineMapping.SupportedClasses)
            await foreach (var _ in source.ReadAsync(objectClass, new Conduit.Core.SyncModels.SyncProjectScope(), CancellationToken.None)) { }

        Assert.NotEmpty(shell.Runs);
        Assert.Empty(shell.Writes);
    }

    [Fact]
    public void Each_kind_of_change_carries_exactly_what_it_needs()
    {
        JsonElement Input(ExchangeMailboxWrite w)
        {
            using var doc = JsonDocument.Parse(ExchangeOnlineMailboxWriter.BuildInput(w, Creds, "example.onmicrosoft.com"));
            return doc.RootElement.Clone();
        }

        var before = new[] { "SMTP:mary.jones@example.com", "SIP:mary.jones@example.com", "X500:/o=Example Org/ou=Exchange Administrative Group/cn=Recipients/cn=Mary O'Brien" };
        var addresses = Input(ExchangeMailboxWrite.AddressesOf(MaryId, before.Append("smtp:m.jones@example.com").ToArray(), before));
        // An X500 entry's spaces and an apostrophe travel as they are: each entry is one string of a list.
        Assert.Equal(4, addresses.GetProperty("addresses").GetArrayLength());
        Assert.Equal(before, addresses.GetProperty("expected").EnumerateArray().Select(e => e.GetString()));

        var forward = Input(ExchangeMailboxWrite.ForwardingOf(MaryId, " mary.elsewhere@example.com ", keepCopy: false));
        Assert.Equal("mary.elsewhere@example.com", forward.GetProperty("forwardTo").GetString());
        Assert.False(forward.GetProperty("keepCopy").GetBoolean());
        // Without whose address it is, nothing is said about it; with it, the id travels in one form.
        Assert.False(forward.TryGetProperty("forwardToId", out _));
        Assert.Equal(SalesId, Input(ExchangeMailboxWrite.ForwardingOf(MaryId, "sales@example.com", true, SalesId.ToUpperInvariant())).GetProperty("forwardToId").GetString());

        Assert.Equal("clearForwarding", Input(ExchangeMailboxWrite.NoForwardingOf(MaryId)).GetProperty("operation").GetString());

        var access = Input(ExchangeMailboxWrite.AccessOf(ExchangeMailboxWrite.GrantSendAs, SalesId, MaryId));
        Assert.Equal("grantSendAs", access.GetProperty("operation").GetString());
        Assert.Equal(SalesId, access.GetProperty("mailbox").GetString());
        Assert.Equal(MaryId, access.GetProperty("trustee").GetString());
    }

    public static TheoryData<ExchangeMailboxWrite, string> Malformed => new()
    {
        { ExchangeMailboxWrite.HiddenOf("mary.jones@example.com", true), "not named by its Microsoft Entra object id" },
        { ExchangeMailboxWrite.HiddenOf("x'; Remove-Mailbox y", true), "not named by its Microsoft Entra object id" },
        { ExchangeMailboxWrite.AddressesOf(MaryId, Array.Empty<string>(), new[] { "SMTP:a@example.com" }), "no address" },
        { ExchangeMailboxWrite.AddressesOf(MaryId, new[] { "smtp:m.jones@example.com" }, new[] { "SMTP:a@example.com" }), "exactly one primary" },
        { ExchangeMailboxWrite.AddressesOf(MaryId, new[] { "SMTP:a@example.com", "SMTP:b@example.com" }, new[] { "SMTP:a@example.com" }), "exactly one primary" },
        { ExchangeMailboxWrite.AddressesOf(MaryId, new[] { "SMTP:a@example.com", "b@example.com" }, new[] { "SMTP:a@example.com" }), "not an address" },
        { ExchangeMailboxWrite.AddressesOf(MaryId, new[] { "SMTP:a@example.com", "smtp:b@example.com\nSet-Mailbox x" }, new[] { "SMTP:a@example.com" }), "not an address" },
        // The list it was worked out from must itself have one primary: an empty or broken read is never built on.
        { ExchangeMailboxWrite.AddressesOf(MaryId, new[] { "SMTP:a@example.com" }, Array.Empty<string>()), "names no single primary address" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "mary.elsewhere@example.net", true), "only to an address in one of this organisation's own domains" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "mary@example.com.example.net", true), "only to an address in one of this organisation's own domains" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "not an address", true), "forwarding address is not an e-mail address" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "a@example.com;b@example.com", true), "forwarding address is not an e-mail address" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "sales@example.com", true, "sales@example.com"), "account mail is forwarded to is not named" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "sales@example.com", true, ""), "account mail is forwarded to is not named" },
        { ExchangeMailboxWrite.ForwardingOf(MaryId, "sales@example.com", true, MaryId), "not forwarded to itself" },
        { ExchangeMailboxWrite.AccessOf(ExchangeMailboxWrite.GrantFullAccess, SalesId, "mary.jones@example.com"), "other account is not named" },
        { ExchangeMailboxWrite.AccessOf(ExchangeMailboxWrite.GrantFullAccess, SalesId, SalesId), "not given access to itself" },
        { ExchangeMailboxWrite.AccessOf("Remove-Mailbox", SalesId, MaryId), "not a change this job server makes" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task A_request_that_is_not_shaped_as_it_must_be_never_starts_PowerShell(ExchangeMailboxWrite request, string expected)
    {
        var (writer, shell) = Writer();

        var result = await writer.RunAsync(request, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains(expected, result.Failure);
        Assert.Empty(shell.Writes);
        Assert.Empty(shell.Runs);
    }

    [Fact]
    public async Task Without_a_sign_in_or_the_organisations_name_nothing_is_started()
    {
        var (writer, shell) = Writer(After, organization: null);
        var result = await writer.RunAsync(ExchangeMailboxWrite.ReadOf(MaryId), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("no organisation", result.Failure);
        Assert.Empty(shell.Writes);
    }

    /// <summary>
    /// MAILBOX-TO-SHARED-01: only a person's own mailbox is converted, a mailbox that is already shared is left as it
    /// is without a write, and the conversion is the one Set-Mailbox the script has for it.
    /// </summary>
    [Fact]
    public void Converting_to_shared_writes_only_for_a_user_mailbox_and_never_twice()
    {
        var script = ExchangeOnlineWriteScript.Text.Replace("\r\n", "\n");
        var onlyUser = script.IndexOf("if (($operation -eq 'convertToShared') -and (@('UserMailbox','SharedMailbox') -notcontains [string]$before.RecipientTypeDetails)) { throw 'not-a-user-mailbox' }", StringComparison.Ordinal);
        var choose = script.IndexOf("switch ($operation)", StringComparison.Ordinal);
        var write = script.IndexOf("'convertToShared' { if ([string]$before.RecipientTypeDetails -ne 'SharedMailbox') { $begun = $true; Set-Mailbox -Identity $mailbox -Type Shared -Confirm:$false } }", StringComparison.Ordinal);
        Assert.True(0 < onlyUser && onlyUser < choose && choose < write, "the check must stand before any change, the write inside the switch");
        Assert.Single(Regex.Matches(script, "-Type Shared"));
        Assert.Contains(ExchangeMailboxWrite.ConvertToShared, ExchangeMailboxWrite.Operations);
        Assert.Equal(ExchangeMailboxWrite.ConvertToShared, ExchangeMailboxWrite.SharedOf(MaryId).Operation);
    }

    /// <summary>
    /// AUTO-REPLY-01: an automatic reply is set by one command, only for the cmdlet the session was opened for, and what a
    /// person typed reaches Exchange as text: Exchange reads a reply as HTML, so it is encoded and its line breaks kept.
    /// </summary>
    [Fact]
    public void An_automatic_reply_is_one_write_and_typed_text_never_becomes_markup()
    {
        var script = ExchangeOnlineWriteScript.Text.Replace("\r\n", "\n");
        Assert.Contains("'setAutoReply' { $begun = $true; Set-MailboxAutoReplyConfiguration -Identity $mailbox -AutoReplyState Enabled -InternalMessage ([string]$in.internalReply) -ExternalMessage ([string]$in.externalReply) -ExternalAudience All -Confirm:$false }", script);
        // AUTO-REPLY-OFF-01: and switched off by one more, which sends no words at all.
        Assert.Contains("'clearAutoReply' { $begun = $true; Set-MailboxAutoReplyConfiguration -Identity $mailbox -AutoReplyState Disabled -Confirm:$false }", script);
        Assert.Equal(2, Regex.Matches(script, "Set-MailboxAutoReplyConfiguration -Identity").Count);
        Assert.Equal(ExchangeMailboxWrite.ClearAutoReply, ExchangeMailboxWrite.NoAutoReplyOf(MaryId).Operation);
        Assert.DoesNotContain("internalReply", ExchangeOnlineMailboxWriter.BuildInput(ExchangeMailboxWrite.NoAutoReplyOf(MaryId), Creds, "example.onmicrosoft.com"));
        Assert.Contains("-CommandName Get-Mailbox,Set-Mailbox,Set-MailboxAutoReplyConfiguration,", script);
        Assert.Contains(ExchangeMailboxWrite.SetAutoReply, ExchangeMailboxWrite.Operations);

        Assert.Equal("Mary Jones has left.<br>Write to &lt;office@example.com&gt; &amp; we will answer.",
            ExchangeMailboxWrite.ReplyAsHtml("  Mary Jones has left.\r\nWrite to <office@example.com> & we will answer.  ", "inside the organisation"));
        Assert.Equal("The automatic reply inside the organisation is empty.", Assert.Throws<ArgumentException>(() => ExchangeMailboxWrite.ReplyAsHtml(" \n ", "inside the organisation")).Message);
        Assert.Equal("The automatic reply outside the organisation is longer than 2000 characters.",
            Assert.Throws<ArgumentException>(() => ExchangeMailboxWrite.ReplyAsHtml(new string('a', 2001), "outside the organisation")).Message);
        Assert.Equal("The automatic reply inside the organisation holds a character that is not text.",
            Assert.Throws<ArgumentException>(() => ExchangeMailboxWrite.ReplyAsHtml("gone\u0007", "inside the organisation")).Message);
        var asked = ExchangeMailboxWrite.AutoReplyOf(MaryId, "Gone.", "Gone too.");
        Assert.Equal((ExchangeMailboxWrite.SetAutoReply, "Gone.", "Gone too."), (asked.Operation, asked.InternalReply, asked.ExternalReply));
    }

    // ─── what comes back ──────────────────────────────────────────────────

    [Theory]
    [InlineData("directory-synced", "synced from an on-premises directory")]
    [InlineData("system-mailbox", "keeps for its own work")]
    [InlineData("not-a-user-mailbox", "Only a person's own user mailbox is converted")]
    [InlineData("not-that-mailbox", "a different mailbox under that id")]
    [InlineData("holder-not-found", "has no mailbox in this organisation")]
    [InlineData("not-that-holder", "a different account under that id")]
    [InlineData("holder-not-a-user-mailbox", "not to a shared mailbox, a room or a group")]
    [InlineData("holder-disabled", "switched off")]
    [InlineData("target-not-found", "has no mailbox in this organisation")]
    [InlineData("not-that-target", "a different account under that id")]
    [InlineData("target-not-a-user-mailbox", "not to a shared mailbox, a room or a group")]
    [InlineData("target-disabled", "switched off")]
    [InlineData("target-address", "The forwarding address is not an address of the account mail is forwarded to. Nothing was changed.")]
    [InlineData("list-changed", "changed in Exchange while this change was being made")]
    [InlineData("UnAuthorized", "Exchange.ManageAsApp")]
    [InlineData("The term 'Set-Mailbox' is not recognized as the name of a cmdlet", "Recipient Management")]
    public async Task A_change_that_was_not_made_says_why_in_this_job_servers_own_words(string error, string expected)
    {
        var (writer, _) = Writer(JsonSerializer.Serialize(new { ok = false, changed = false, error }));
        var result = await writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains(expected, result.Failure);
        Assert.Empty(result.Addresses);
    }

    [Theory]
    [InlineData("The proxy address \"SMTP:m.jones@example.com\" is already being used by the proxy addresses or LegacyExchangeDN of \"Harold Finch\". Please choose another proxy address.", "That address is already in use in this organisation.")]
    [InlineData("The operation couldn't be performed because object 'Harold Finch' couldn't be found on 'server-17.internal.example.com'.", "Exchange did not find that mailbox or account.")]
    [InlineData("You can't use the domain because it's not an accepted domain for your organization.", "That address's domain is not one of this organisation's accepted domains.")]
    [InlineData("Something nobody has seen before, naming Harold Finch and server-17.", ExchangeOnlineMailboxWriter.NotSaid)]
    public async Task What_Exchange_itself_said_never_leaves_this_job_server(string exchangeSaid, string expected)
    {
        var (writer, _) = Writer(JsonSerializer.Serialize(new { ok = false, changed = false, error = exchangeSaid }));
        var result = await writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);

        Assert.False(result.Ok);
        // The sentence a person may be shown is fixed, whole: no name and no server from Exchange's own words.
        Assert.Equal(expected, result.Failure);
        Assert.DoesNotContain("Harold", result.Failure);
        Assert.DoesNotContain("server-17", result.Failure);
        // What it said is kept for this job server's log.
        Assert.Equal(exchangeSaid, result.Detail);
    }

    /// <summary>
    /// The same error before the change and from it on. A job server that does not say which answers as it always did;
    /// one that knows says so, whatever words the error has.
    /// </summary>
    [Theory]
    [InlineData("UnAuthorized", "Exchange PowerShell refused the sign-in.", false)]
    [InlineData("The request failed, id 4031-77.", "Exchange PowerShell refused the sign-in.", false)]
    [InlineData("The specified module 'ExchangeOnlineManagement' was not loaded because no valid module file was found.", "The ExchangeOnlineManagement PowerShell module is not installed", false)]
    [InlineData("Keyset does not exist", "Exchange PowerShell cannot use this certificate's key.", false)]
    [InlineData("", "Exchange PowerShell failed without saying why.", false)]
    [InlineData("The object couldn't be found on 'server-17'.", "Exchange did not find that mailbox or account.", false)]
    [InlineData("The connection was closed.", null, false)]
    [InlineData("The file is already in use.", "That address is already in use in this organisation.", false)]
    [InlineData("It is outside your write scope.", "The app's Exchange role does not allow this change.", true)]
    public async Task What_is_known_of_the_change_is_said_by_whether_it_was_begun(string error, string? why, bool refusedForCertain)
    {
        async Task<string> SaidAsync(string json) => (await Writer(json).Writer.RunAsync(ExchangeMailboxWrite.AccessOf(ExchangeMailboxWrite.GrantFullAccess, SalesId, MaryId), CancellationToken.None)).Failure!;

        var before = await SaidAsync(JsonSerializer.Serialize(new { ok = false, begun = false, changed = false, error }));
        Assert.StartsWith(why ?? "Something failed before the change.", before);
        Assert.EndsWith(ExchangeOnlineMailboxWriter.NothingSent, before);
        Assert.DoesNotContain("may or may not", before);

        var after = await SaidAsync(JsonSerializer.Serialize(new { ok = false, begun = true, changed = false, error }));
        Assert.StartsWith(why ?? ExchangeOnlineMailboxWriter.NotSaid, after);
        Assert.Equal(!refusedForCertain, after.EndsWith(ExchangeOnlineMailboxWriter.MayHaveBeenMade, StringComparison.Ordinal));
        Assert.DoesNotContain("Nothing was", after);

        // Without the flag: the words of before, whole.
        Assert.Equal(ExchangeOnlineMailboxWriter.Explain(error), await SaidAsync(JsonSerializer.Serialize(new { ok = false, changed = false, error })));
    }

    [Fact]
    public async Task An_address_Exchange_refuses_is_refused_for_certain_and_a_check_of_the_script_says_it_once()
    {
        var (writer, _) = Writer("{\"ok\":false,\"begun\":true,\"changed\":false,\"error\":\"The proxy address is already being used.\"}");
        var list = new[] { "SMTP:mary.jones@example.com" };
        Assert.Equal("That address is already in use in this organisation.", (await writer.RunAsync(ExchangeMailboxWrite.AddressesOf(MaryId, list, list), CancellationToken.None)).Failure);

        (writer, _) = Writer("{\"ok\":false,\"begun\":true,\"changed\":false,\"error\":\"It is not an accepted domain.\"}");
        Assert.Equal("That address's domain is not one of this organisation's accepted domains.", (await writer.RunAsync(ExchangeMailboxWrite.AddressesOf(MaryId, list, list), CancellationToken.None)).Failure);

        (writer, _) = Writer("{\"ok\":false,\"begun\":false,\"changed\":false,\"error\":\"not-that-holder\"}");
        Assert.Equal("Exchange found a different account under that id than the one named. Nothing was changed.", (await writer.RunAsync(ExchangeMailboxWrite.NoForwardingOf(MaryId), CancellationToken.None)).Failure);
    }

    [Fact]
    public async Task A_change_that_was_made_but_could_not_be_read_back_is_a_success_with_nothing_to_record()
    {
        var (writer, _) = Writer("{\"ok\":false,\"changed\":true,\"error\":\"The read after the change timed out.\"}");
        var result = await writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.False(result.AfterKnown);
        Assert.Null(result.Failure);
        Assert.Empty(result.Addresses);
        Assert.Null(result.Hidden);
    }

    [Theory]
    [InlineData("nothing useful")]
    [InlineData("")]
    [InlineData("{\"ok\":tru")]
    public async Task An_answer_that_cannot_be_read_says_the_change_is_uncertain(string stdout)
    {
        var (writer, _) = Writer(stdout);
        var result = await writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("may or may not have been made", result.Failure);
    }

    [Fact]
    public async Task Mail_is_forwarded_only_inside_the_organisations_own_domains()
    {
        var (writer, shell) = Writer();

        var outside = await writer.RunAsync(ExchangeMailboxWrite.ForwardingOf(MaryId, "mary.elsewhere@example.net", true), CancellationToken.None);
        Assert.False(outside.Ok);
        Assert.Equal(ExchangeOnlineMailboxWriter.ForwardOutsideRefused, outside.Failure);
        Assert.Empty(shell.Writes);

        var inside = await writer.RunAsync(ExchangeMailboxWrite.ForwardingOf(MaryId, "Mary.Elsewhere@EXAMPLE.com", true), CancellationToken.None);
        Assert.True(inside.Ok);
        Assert.Single(shell.Writes);

        Assert.False(ExchangeOnlineMailboxWriter.IsInside("mary@example.com", Array.Empty<string>()));
        Assert.False(ExchangeOnlineMailboxWriter.IsInside("mary@sub.example.com", new[] { "example.com" }));
        Assert.False(ExchangeOnlineMailboxWriter.IsInside("mary@notexample.com", new[] { "example.com" }));
    }

    /// <summary>
    /// The write script itself, run by Windows PowerShell with every Exchange command replaced by a stand-in: what it
    /// refuses about the account a forward goes to, and that a refused forward sets nothing. Exchange is not reached.
    /// </summary>
    [Theory]
    [InlineData("the address is another account's", "Paul.Reed@example.com", "UserMailbox", false, SalesId, "target-address")]
    [InlineData("the address only contains theirs", "xsales@example.com", "UserMailbox", false, SalesId, "target-address")]
    [InlineData("their SIP address is not a mail address", "sip.sales@example.com", "UserMailbox", false, SalesId, "target-address")]
    [InlineData("a shared mailbox", "sales@example.com", "SharedMailbox", false, SalesId, "target-not-a-user-mailbox")]
    [InlineData("switched off", "sales@example.com", "UserMailbox", true, SalesId, "target-disabled")]
    [InlineData("another account under that id", "sales@example.com", "UserMailbox", false, "99999999-0000-0000-0000-000000000009", "not-that-target")]
    [InlineData("no mailbox", "sales@example.com", null, false, SalesId, "target-not-found")]
    [InlineData("their primary address", "Sales@Example.com", "UserMailbox", false, SalesId, null)]
    [InlineData("another address of theirs", "sales.team@example.com", "UserMailbox", false, SalesId, null)]
    public async Task The_script_forwards_only_to_an_address_the_named_account_has_now(string why, string forwardTo, string? type, bool off, string foundId, string? refused)
    {
        var target = type is null ? "$null" : $"[pscustomobject]@{{ ExternalDirectoryObjectId = '{foundId}'; RecipientTypeDetails = '{type}'; AccountDisabled = ${off.ToString().ToLowerInvariant()}; EmailAddresses = @('SMTP:sales@example.com', 'smtp:sales.team@example.com', 'SIP:sip.sales@example.com') }}";
        var (answer, set) = await RunWithStandInsAsync(target, ExchangeMailboxWrite.ForwardingOf(MaryId, forwardTo, true, SalesId));

        Assert.True(refused == (answer.TryGetProperty("error", out var error) ? error.GetString() : null), why + ": " + answer);
        Assert.Equal(refused is null, answer.GetProperty("ok").GetBoolean());
        if (refused is not null) Assert.False(answer.GetProperty("begun").GetBoolean());
        Assert.Equal(refused is null ? new[] { "SET " + forwardTo } : Array.Empty<string>(), set);
    }

    [Fact]
    public async Task Without_whose_address_it_is_the_script_forwards_as_it_did()
    {
        var (answer, set) = await RunWithStandInsAsync("$null", ExchangeMailboxWrite.ForwardingOf(MaryId, "anybody@example.com", true));
        Assert.True(answer.GetProperty("ok").GetBoolean(), answer.ToString());
        Assert.Equal(new[] { "SET anybody@example.com" }, set);
    }

    /// <summary>The script itself: where it fails decides what it says of the change, with the same error each time.</summary>
    [Theory]
    [InlineData("function Import-Module { [CmdletBinding()] param($Name) throw 'the call failed' }", false)]
    [InlineData("function Connect-ExchangeOnline { throw 'the call failed' }", false)]
    [InlineData("function Get-Mailbox { throw 'the call failed' }", false)]
    [InlineData("function Set-Mailbox { throw 'the call failed' }", true)]
    public async Task The_script_says_whether_it_had_begun_the_change(string failing, bool begun)
    {
        var (answer, _) = await RunWithStandInsAsync("$null", ExchangeMailboxWrite.ForwardingOf(MaryId, "anybody@example.com", true), failing);
        Assert.Equal("the call failed", answer.GetProperty("error").GetString());
        Assert.Equal((false, begun, false), (answer.GetProperty("ok").GetBoolean(), answer.GetProperty("begun").GetBoolean(), answer.GetProperty("changed").GetBoolean()));
    }

    private static async Task<(JsonElement Answer, string[] Set)> RunWithStandInsAsync(string target, ExchangeMailboxWrite request, string failing = "")
    {
        // A function is found before a command of the same name, so nothing of Exchange or the certificate store is reached.
        var standIns = $$"""
            function Get-Item { [CmdletBinding()] param($LiteralPath) 'a certificate' }
            function Import-Module { [CmdletBinding()] param($Name) }
            function Connect-ExchangeOnline { [CmdletBinding()] param($AppId, $Organization, $Certificate, [switch]$ShowBanner, $CommandName) }
            function Disconnect-ExchangeOnline { [CmdletBinding()] param([switch]$Confirm) }
            function Get-Mailbox { [CmdletBinding()] param($Identity)
                if ($Identity -eq '{{SalesId}}') { return {{target}} }
                [pscustomobject]@{ ExternalDirectoryObjectId = $Identity; IsDirSynced = $false; RecipientTypeDetails = 'UserMailbox'; EmailAddresses = @('SMTP:mary.jones@example.com'); PrimarySmtpAddress = 'mary.jones@example.com' } }
            function Set-Mailbox { [CmdletBinding()] param($Identity, $ForwardingSmtpAddress, $ForwardingAddress, $DeliverToMailboxAndForward, [switch]$Confirm) [Console]::Error.WriteLine('SET ' + $ForwardingSmtpAddress) }

            """;
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(standIns + failing + "\n" + ExchangeOnlineWriteScript.Text)) })
            start.ArgumentList.Add(argument);
        using var run = System.Diagnostics.Process.Start(start)!;
        var output = run.StandardOutput.ReadToEndAsync();
        var errors = run.StandardError.ReadToEndAsync();
        await run.StandardInput.WriteAsync(ExchangeOnlineMailboxWriter.BuildInput(request, Creds, "example.onmicrosoft.com"));
        run.StandardInput.Close();
        await run.WaitForExitAsync();
        var line = (await output).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        Assert.True(line is not null, await errors);
        using var doc = JsonDocument.Parse(line!);
        return (doc.RootElement.Clone(), (await errors).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("SET ", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task A_run_that_times_out_or_cannot_start_is_a_failure_that_says_the_change_is_uncertain()
    {
        var timedOut = Writer(new RecordedShell(_ => new ExchangeShellRun(true, null, true, "", "")));
        var notStarted = Writer(new RecordedShell(_ => new ExchangeShellRun(false, "no such file", false, "", "")));

        var late = await timedOut.Writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);
        var never = await notStarted.Writer.RunAsync(ExchangeMailboxWrite.HiddenOf(MaryId, true), CancellationToken.None);

        Assert.False(late.Ok);
        Assert.Contains("may or may not have been made", late.Failure);
        Assert.False(never.Ok);
        Assert.Contains("could not be started", never.Failure);
    }

    [Fact]
    public void The_runner_seam_has_one_method_for_each_script_and_no_way_to_be_handed_one()
    {
        var methods = typeof(IExchangeOnlineShell).GetMethods();
        Assert.Equal(new[] { "RunReadAsync", "RunWriteAsync" }, methods.Select(m => m.Name).OrderBy(n => n));
        Assert.DoesNotContain(methods.SelectMany(m => m.GetParameters()), p => p.Name!.Contains("script", StringComparison.OrdinalIgnoreCase));
    }
}
