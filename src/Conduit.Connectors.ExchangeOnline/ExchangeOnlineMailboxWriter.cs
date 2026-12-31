using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>One change to one mailbox, as the write script takes it. Built only by <see cref="ExchangeMailboxWrite"/>'s own makers.</summary>
public sealed record ExchangeMailboxWrite
{
    public const string Read = "read";
    public const string SetAddresses = "setAddresses";
    public const string SetHidden = "setHidden";
    public const string SetForwarding = "setForwarding";
    public const string ClearForwarding = "clearForwarding";
    /// <summary>MAILBOX-TO-SHARED-01: a person's own mailbox becomes a shared mailbox, which keeps its mail without a licence.</summary>
    public const string ConvertToShared = "convertToShared";
    /// <summary>AUTO-REPLY-01: the mailbox answers every message with a fixed reply, as for somebody who has left.</summary>
    public const string SetAutoReply = "setAutoReply";
    /// <summary>AUTO-REPLY-OFF-01: the mailbox stops answering with its automatic reply. The words of the reply are kept by Exchange.</summary>
    public const string ClearAutoReply = "clearAutoReply";
    public const string GrantFullAccess = "grantFullAccess";
    public const string RemoveFullAccess = "removeFullAccess";
    public const string GrantSendAs = "grantSendAs";
    public const string RemoveSendAs = "removeSendAs";
    public const string GrantSendOnBehalf = "grantSendOnBehalf";
    public const string RemoveSendOnBehalf = "removeSendOnBehalf";

    public static readonly IReadOnlyList<string> Operations = new[]
    {
        Read, SetAddresses, SetHidden, SetForwarding, ClearForwarding, ConvertToShared, SetAutoReply, ClearAutoReply,
        GrantFullAccess, RemoveFullAccess, GrantSendAs, RemoveSendAs, GrantSendOnBehalf, RemoveSendOnBehalf
    };

    public string Operation { get; private init; } = Read;
    /// <summary>The mailbox, by the Microsoft Entra object id of its user. Never a name or an address.</summary>
    public string MailboxId { get; private init; } = string.Empty;
    public IReadOnlyList<string>? Addresses { get; private init; }
    /// <summary>The list the new one was worked out from. The script writes only while the mailbox still has exactly this list.</summary>
    public IReadOnlyList<string>? ExpectedAddresses { get; private init; }
    public bool? Hidden { get; private init; }
    public string? ForwardTo { get; private init; }
    /// <summary>Whose mailbox <see cref="ForwardTo"/> must be an address of, by Microsoft Entra object id. Null when the command does not say.</summary>
    public string? ForwardToId { get; private init; }
    public bool? KeepCopy { get; private init; }
    /// <summary>The automatic reply to people inside the organisation, as plain text.</summary>
    public string? InternalReply { get; private init; }
    /// <summary>The automatic reply to everybody else, as plain text.</summary>
    public string? ExternalReply { get; private init; }
    /// <summary>The other account, by its Microsoft Entra object id.</summary>
    public string? TrusteeId { get; private init; }

    public static ExchangeMailboxWrite ReadOf(string mailboxId) => new() { Operation = Read, MailboxId = mailboxId };
    public static ExchangeMailboxWrite AddressesOf(string mailboxId, IReadOnlyList<string> wholeList, IReadOnlyList<string> expectedBefore) => new() { Operation = SetAddresses, MailboxId = mailboxId, Addresses = wholeList, ExpectedAddresses = expectedBefore };
    public static ExchangeMailboxWrite HiddenOf(string mailboxId, bool hidden) => new() { Operation = SetHidden, MailboxId = mailboxId, Hidden = hidden };
    public static ExchangeMailboxWrite ForwardingOf(string mailboxId, string forwardTo, bool keepCopy, string? forwardToId = null) => new() { Operation = SetForwarding, MailboxId = mailboxId, ForwardTo = forwardTo, KeepCopy = keepCopy, ForwardToId = forwardToId };
    public static ExchangeMailboxWrite NoForwardingOf(string mailboxId) => new() { Operation = ClearForwarding, MailboxId = mailboxId };
    public static ExchangeMailboxWrite SharedOf(string mailboxId) => new() { Operation = ConvertToShared, MailboxId = mailboxId };
    public static ExchangeMailboxWrite NoAutoReplyOf(string mailboxId) => new() { Operation = ClearAutoReply, MailboxId = mailboxId };
    public static ExchangeMailboxWrite AutoReplyOf(string mailboxId, string internalReply, string externalReply) => new() { Operation = SetAutoReply, MailboxId = mailboxId, InternalReply = internalReply, ExternalReply = externalReply };

    /// <summary>The longest automatic reply this job server sets, in characters of plain text.</summary>
    public const int MaxReplyLength = 2000;

    /// <summary>
    /// A reply as Exchange stores it. Exchange reads a reply as HTML, so what a person typed is encoded and its line
    /// breaks kept: text never becomes markup. Throws <see cref="ArgumentException"/> with a sentence when it is not a reply.
    /// </summary>
    public static string ReplyAsHtml(string? text, string which)
    {
        var said = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (said.Length == 0) throw new ArgumentException(string.Concat("The automatic reply ", which, " is empty."));
        if (said.Length > MaxReplyLength) throw new ArgumentException(string.Concat("The automatic reply ", which, " is longer than ", MaxReplyLength, " characters."));
        if (said.Any(c => char.IsControl(c) && c != '\n' && c != '\t')) throw new ArgumentException(string.Concat("The automatic reply ", which, " holds a character that is not text."));
        return System.Net.WebUtility.HtmlEncode(said).Replace("\n", "<br>");
    }
    public static ExchangeMailboxWrite AccessOf(string operation, string mailboxId, string trusteeId) => new() { Operation = operation, MailboxId = mailboxId, TrusteeId = trusteeId };
}

/// <summary>
/// What a change came to. On success, the mailbox as Exchange reported it AFTER the change; when the change was made
/// but that last read failed, <see cref="AfterKnown"/> is false and the mailbox facts are empty: the change is still
/// a success, and nothing may be recorded from the empty facts.
/// <see cref="Failure"/> is a fixed sentence that may be shown to a person. <see cref="Detail"/> is what Exchange
/// itself said: it can name other recipients, so it goes to this job server's log and nowhere else.
/// </summary>
public sealed record ExchangeMailboxWriteResult(
    bool Ok,
    string? Failure,
    IReadOnlyList<string> Addresses,
    string? PrimaryAddress,
    bool? Hidden,
    string? ForwardingSmtpAddress,
    string? ForwardingAddress,
    bool? KeepCopy,
    bool AfterKnown = true,
    string? Detail = null)
{
    public static ExchangeMailboxWriteResult Failed(string why, string? detail = null) => new(false, why, Array.Empty<string>(), null, null, null, null, null, false, detail);
    public static ExchangeMailboxWriteResult MadeButNotReadBack(string? detail) => new(true, null, Array.Empty<string>(), null, null, null, null, null, false, detail);
}

/// <summary>What the writer signs in with, and the organisation's own domains (mail is forwarded only inside them).</summary>
internal sealed record ExchangeShellContext(ExchangeOnlineCredentials? Credentials, string? Organization, IReadOnlyList<string> AcceptedDomains, string? Failure);

/// <summary>
/// Changes to an Exchange Online mailbox (EXCHANGE-ONLINE-WRITE-01): its e-mail addresses, whether it shows in
/// address lists, forwarding set on the mailbox, and who may use it. One fixed script
/// (<see cref="ExchangeOnlineWriteScript.Text"/>), SEPARATE from the read script, which stays read-only.
///
/// The job server's switch, the allow-list and the check of whose mailbox it is are the caller's (the agent
/// command executor). What this class guarantees, whoever calls it:
///   the shape of what reaches the script: a mailbox and a holder only by Entra object id, addresses only in list
///   form, nothing parsed as script;
///   mail is forwarded only to an address in one of the organisation's own accepted domains;
///   an address list is written only while the mailbox still has the list the new one was worked out from;
///   what Exchange itself said never leaves this job server: the caller gets a fixed sentence.
///
/// The script refuses, whatever it was asked: a mailbox synced from on-premises, a mailbox the service keeps for
/// its own work, a mailbox whose Entra object id is not the one named, and a holder that is not an enabled user
/// mailbox of this organisation with the Entra object id named. A forward that says whose address it goes to is held
/// to the same: an enabled user mailbox with that id, and the address is one of its own, read just before the write.
/// </summary>
public sealed class ExchangeOnlineMailboxWriter
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // Every entry reaches a cmdlet as one string of a list, never as script, so an X500 entry's spaces and an
    // apostrophe in a name are allowed. Control characters are not.
    private static readonly Regex AddressEntry = new(@"\A[A-Za-z0-9]{2,12}:[^\x00-\x1f\x7f]{1,1024}\z", RegexOptions.Compiled);
    private static readonly Regex ForwardAddress = new(@"^[A-Za-z0-9._%+'-]{1,64}@[A-Za-z0-9-]{1,63}(\.[A-Za-z0-9-]{1,63})+$", RegexOptions.Compiled);

    private readonly IExchangeOnlineShell _shell;
    private readonly Func<CancellationToken, Task<ExchangeShellContext>> _context;

    private ExchangeOnlineMailboxWriter(IExchangeOnlineShell shell, Func<CancellationToken, Task<ExchangeShellContext>> context)
    {
        _shell = shell;
        _context = context;
    }

    /// <summary>A writer for one Exchange Online connection of this job server, signing in as that connection does.</summary>
    public static ExchangeOnlineMailboxWriter Create(Guid tenantId, CredentialProtector protector, IExchangeOnlineShell shell, ILogger<ExchangeOnlineSource> logger)
    {
        var source = new ExchangeOnlineSource(tenantId, protector, logger, shell);
        return new ExchangeOnlineMailboxWriter(shell, source.ResolveShellContextAsync);
    }

    /// <summary>Test seam: fixed sign-in values and organisation, so no credential store or network is touched.</summary>
    internal static ExchangeOnlineMailboxWriter ForTest(IExchangeOnlineShell shell, ExchangeOnlineCredentials credentials, string? organization, string? failure = null, IReadOnlyList<string>? acceptedDomains = null) =>
        new(shell, _ => Task.FromResult(new ExchangeShellContext(credentials, organization, acceptedDomains ?? new[] { "example.com", "example.onmicrosoft.com" }, failure)));

    /// <summary>True when the address's domain is one of the organisation's own accepted domains.</summary>
    internal static bool IsInside(string address, IReadOnlyList<string> acceptedDomains)
    {
        var at = address.LastIndexOf('@');
        return at > 0 && acceptedDomains.Any(d => string.Equals(d?.Trim(), address[(at + 1)..], StringComparison.OrdinalIgnoreCase));
    }

    public const string ForwardOutsideRefused =
        "Mail is forwarded only to an address in one of this organisation's own domains from here. A forward to an outside address is set in Exchange.";

    public async Task<ExchangeMailboxWriteResult> RunAsync(ExchangeMailboxWrite request, CancellationToken cancellationToken)
    {
        var context = await _context(cancellationToken);
        var (credentials, organization) = (context.Credentials, context.Organization);
        if (credentials is null || organization is null)
            return ExchangeMailboxWriteResult.Failed(context.Failure ?? "This connection has no complete sign-in.");

        string input;
        try
        {
            input = BuildInput(request, credentials, organization);
        }
        catch (ArgumentException ex)
        {
            return ExchangeMailboxWriteResult.Failed(ex.Message);
        }

        // Shaped as an address by now. It must also be inside: a forward out of the organisation is not set from here.
        if (request.Operation == ExchangeMailboxWrite.SetForwarding && !IsInside(request.ForwardTo!.Trim(), context.AcceptedDomains))
            return ExchangeMailboxWriteResult.Failed(ForwardOutsideRefused);

        var run = await _shell.RunWriteAsync(input, Timeout, cancellationToken);
        if (!run.Started) return ExchangeMailboxWriteResult.Failed("Windows PowerShell could not be started on this job server.");
        if (run.TimedOut) return ExchangeMailboxWriteResult.Failed($"Exchange PowerShell did not finish within {Timeout.TotalMinutes:0} minutes. The change may or may not have been made; read the mailbox again.");
        return Parse(run.StdOut, request.Operation);
    }

    /// <summary>The JSON the write script reads. Throws <see cref="ArgumentException"/> with a sentence for anything not shaped as it must be.</summary>
    internal static string BuildInput(ExchangeMailboxWrite request, ExchangeOnlineCredentials credentials, string organization)
    {
        if (!ExchangeMailboxWrite.Operations.Contains(request.Operation)) throw new ArgumentException("That is not a change this job server makes to a mailbox.");
        if (!Guid.TryParse(request.MailboxId, out var mailbox)) throw new ArgumentException("The mailbox is not named by its Microsoft Entra object id.");

        var input = new Dictionary<string, object?>
        {
            ["operation"] = request.Operation,
            ["appId"] = credentials.ClientId,
            ["organization"] = organization,
            ["thumbprint"] = credentials.CertificateThumbprint,
            ["mailbox"] = mailbox.ToString("D")
        };

        switch (request.Operation)
        {
            case ExchangeMailboxWrite.SetAddresses:
                var list = request.Addresses?.Select(a => a?.Trim() ?? string.Empty).ToList() ?? new List<string>();
                if (list.Count == 0) throw new ArgumentException("A mailbox cannot be left with no address.");
                if (list.Count > 400) throw new ArgumentException("The address list is too long.");
                if (list.Any(a => !AddressEntry.IsMatch(a))) throw new ArgumentException("An entry of the address list is not an address.");
                if (list.Count(a => a.StartsWith("SMTP:", StringComparison.Ordinal)) != 1) throw new ArgumentException("The address list must name exactly one primary address.");
                var expected = request.ExpectedAddresses?.Select(a => a ?? string.Empty).ToList() ?? new List<string>();
                if (expected.Count(a => a.StartsWith("SMTP:", StringComparison.Ordinal)) != 1) throw new ArgumentException("The mailbox's address list as it is now names no single primary address, so it is not rewritten from here.");
                input["addresses"] = list;
                input["expected"] = expected;
                break;
            case ExchangeMailboxWrite.SetHidden:
                input["hidden"] = request.Hidden ?? throw new ArgumentException("Hidden or shown was not said.");
                break;
            case ExchangeMailboxWrite.SetForwarding:
                var to = request.ForwardTo?.Trim() ?? string.Empty;
                if (!ForwardAddress.IsMatch(to)) throw new ArgumentException("The forwarding address is not an e-mail address (name@domain).");
                input["forwardTo"] = to;
                input["keepCopy"] = request.KeepCopy ?? true;
                if (request.ForwardToId is not null)
                {
                    if (!Guid.TryParse(request.ForwardToId, out var target)) throw new ArgumentException("The account mail is forwarded to is not named by its Microsoft Entra object id.");
                    if (target == mailbox) throw new ArgumentException("A mailbox is not forwarded to itself.");
                    input["forwardToId"] = target.ToString("D");
                }
                break;
            case ExchangeMailboxWrite.SetAutoReply:
                input["internalReply"] = ExchangeMailboxWrite.ReplyAsHtml(request.InternalReply, "inside the organisation");
                input["externalReply"] = ExchangeMailboxWrite.ReplyAsHtml(request.ExternalReply, "outside the organisation");
                break;
            case ExchangeMailboxWrite.GrantFullAccess or ExchangeMailboxWrite.RemoveFullAccess
                or ExchangeMailboxWrite.GrantSendAs or ExchangeMailboxWrite.RemoveSendAs
                or ExchangeMailboxWrite.GrantSendOnBehalf or ExchangeMailboxWrite.RemoveSendOnBehalf:
                if (!Guid.TryParse(request.TrusteeId, out var trustee)) throw new ArgumentException("The other account is not named by its Microsoft Entra object id.");
                if (trustee == mailbox) throw new ArgumentException("A mailbox is not given access to itself.");
                input["trustee"] = trustee.ToString("D");
                break;
        }
        return JsonSerializer.Serialize(input);
    }

    /// <summary>The last JSON line the script printed, as the mailbox after the change; anything else is a failure in words.</summary>
    internal static ExchangeMailboxWriteResult Parse(string? stdout, string? operation = null)
    {
        var line = (stdout ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        if (line is null) return ExchangeMailboxWriteResult.Failed("Exchange PowerShell returned no result. The change may or may not have been made; read the mailbox again.");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!(root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True))
            {
                var said = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                // The change went through and only the read after it failed: a success with nothing to record.
                return Flag(root, "changed") == true
                    ? ExchangeMailboxWriteResult.MadeButNotReadBack(said)
                    : ExchangeMailboxWriteResult.Failed(WithWhatIsKnown(Explain(said), Flag(root, "begun"), operation), said);
            }

            var addresses = ExchangeOnlineMapping.Strings(root, "addresses");
            return new ExchangeMailboxWriteResult(
                true, null, addresses,
                ExchangeOnlineMapping.Str(root, "primary"),
                Flag(root, "hidden"),
                ExchangeOnlineMapping.SmtpOf(ExchangeOnlineMapping.Str(root, "forwardingSmtp")),
                ExchangeOnlineMapping.Str(root, "forwardingAddress"),
                Flag(root, "keepCopy"));
        }
        catch (JsonException)
        {
            return ExchangeMailboxWriteResult.Failed("Exchange PowerShell returned a result that could not be read. The change may or may not have been made; read the mailbox again.");
        }
    }

    private static bool? Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null : null;

    /// <summary>Added to why, when the script failed before it ran the command that changes the mailbox. IdentityCenter reads these words.</summary>
    public const string NothingSent = "Nothing was sent to change the mailbox.";
    /// <summary>Added to why, when it failed from that command on: the error of a change that was made can arrive the same way.</summary>
    public const string MayHaveBeenMade = "The change may or may not have been made; read the mailbox again.";
    private const string FailedBefore = "Something failed before the change. This job server's log has what it said.";

    /// <summary>
    /// The sentence with what is known of the change itself. The script sets a flag right before the one command that
    /// changes the mailbox, so this does not have to be guessed from an error's words. Null: the script did not say.
    /// </summary>
    internal static string WithWhatIsKnown(string why, bool? begun, string? operation) => begun switch
    {
        false => why == NotSaid ? string.Concat(FailedBefore, " ", NothingSent)
            : why.Contains("Nothing was ", StringComparison.Ordinal) ? why : string.Concat(why, " ", NothingSent),
        true => RefusedForCertain(why, operation) ? why : string.Concat(why, " ", MayHaveBeenMade),
        _ => why
    };

    /// <summary>What Exchange checks before it writes: the app's role, and, for an address list, whose each address is and its domain.</summary>
    private static bool RefusedForCertain(string why, string? operation) => why == Explain("write scope")
        || (operation == ExchangeMailboxWrite.SetAddresses && (why == Explain("is already in use") || why == Explain("accepted domain")));

    public const string NotSaid = "Exchange refused or failed the change. This job server's log has what it said.";

    /// <summary>What the id of every access record of this mailbox starts with (full access, send as, send on behalf).</summary>
    public static string SyncedAccessIdPrefixOf(string mailboxObjectId) =>
        ExchangeOnlineMapping.SourceIdFor(ExchangeOnlineMapping.MailboxPermissionClass, mailboxObjectId.Trim().ToLowerInvariant()) + "/";

    /// <summary>The id the sync gives this mailbox's own record, so a caller can name that record without knowing how ids are built.</summary>
    public static string SyncedRecordIdOf(string mailboxObjectId) =>
        ExchangeOnlineMapping.SourceIdFor(ExchangeOnlineMapping.MailboxClass, mailboxObjectId.Trim().ToLowerInvariant());

    /// <summary>
    /// A fixed sentence for every failure. What Exchange said is matched, never repeated: its own words can name
    /// another recipient (who holds an address) or something inside the organisation.
    /// </summary>
    internal static string Explain(string? error)
    {
        var said = (error ?? string.Empty).Trim();
        switch (said)
        {
            case "directory-synced": return "This mailbox is synced from an on-premises directory. Change it there; Exchange Online would refuse the change or lose it at the next sync.";
            case "system-mailbox": return "This is a mailbox the service keeps for its own work. It is not changed from here.";
            case "not-a-user-mailbox": return "Only a person's own user mailbox is converted to a shared mailbox, not a room, an equipment mailbox or a group.";
            case "mailbox": return "The mailbox is not named by its Microsoft Entra object id.";
            case "trustee": return "The other account is not named by its Microsoft Entra object id.";
            case "not-that-mailbox": return "Exchange found a different mailbox under that id than the one named. Nothing was changed.";
            case "holder-not-found": return "The other account has no mailbox in this organisation. Access is given only to a person with a user mailbox here.";
            case "not-that-holder": return "Exchange found a different account under that id than the one named. Nothing was changed.";
            case "holder-not-a-user-mailbox": return "Access is given only to a person's own user mailbox, not to a shared mailbox, a room or a group.";
            case "holder-disabled": return "The other account is switched off. Access is not given to a switched-off account.";
            case "target": return "The account mail is forwarded to is not named by its Microsoft Entra object id.";
            case "target-not-found": return "The account mail is forwarded to has no mailbox in this organisation. Nothing was changed.";
            case "not-that-target": return "Exchange found a different account under that id than the one mail is forwarded to. Nothing was changed.";
            case "target-not-a-user-mailbox": return "Mail is forwarded only to a person's own user mailbox, not to a shared mailbox, a room or a group.";
            case "target-disabled": return "The account mail is forwarded to is switched off. Mail is not forwarded to a switched-off account.";
            case "target-address": return "The forwarding address is not an address of the account mail is forwarded to. Nothing was changed.";
            case "list-changed": return "The mailbox's addresses changed in Exchange while this change was being made. Nothing was written; try again.";
            case "unknown operation": return "That is not a change this job server makes to a mailbox.";
        }
        bool Has(string part) => said.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (Has("already being used") || Has("is already in use") || Has("proxy address") && Has("already"))
            return "That address is already in use in this organisation.";
        if (Has("accepted domain"))
            return "That address's domain is not one of this organisation's accepted domains.";
        if (Has("couldn't be found") || Has("could not be found") || Has("wasn't found"))
            return "Exchange did not find that mailbox or account.";
        if (Has("write scope") || Has("is not recognized as the name of a cmdlet") || Has("isn't within your current"))
            return "The app's Exchange role does not allow this change. It needs a role group that may change recipients (Recipient Management).";
        // The sign-in, the module and the certificate fail the same way they do for reading; anything else stays here.
        var shared = ExchangeOnlineShellReads.Explain(said);
        return shared.StartsWith("Exchange PowerShell failed: ", StringComparison.Ordinal) ? NotSaid : shared;
    }
}

/// <summary>
/// The write script, as a compile-time constant; the host passes it to its PowerShell runner by name.
/// The session loads the six cmdlets it uses and nothing else. Every value arrives on standard input as JSON and
/// reaches a cmdlet only as a parameter value. It reads the mailbox before the change (to refuse a synced or a
/// system mailbox) and again after it (the answer).
/// </summary>
public static class ExchangeOnlineWriteScript
{
    public const string Text = @"
$ErrorActionPreference = 'Stop'
$connected = $false
$begun = $false
$changed = $false
try {
    $in = [Console]::In.ReadToEnd() | ConvertFrom-Json
    $operation = [string]$in.operation
    $mailbox = [string]$in.mailbox
    $trustee = [string]$in.trustee
    $guid = '\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z'
    if ($mailbox -notmatch $guid) { throw 'mailbox' }
    $access = @('grantFullAccess','removeFullAccess','grantSendAs','removeSendAs','grantSendOnBehalf','removeSendOnBehalf') -contains $operation
    $grant = @('grantFullAccess','grantSendAs','grantSendOnBehalf') -contains $operation
    if ($access -and ($trustee -notmatch $guid)) { throw 'trustee' }
    $thumbprint = [string]$in.thumbprint
    if ($thumbprint -notmatch '\A[0-9A-F]{40}\z') { throw 'thumbprint' }
    $cert = Get-Item -LiteralPath ('Cert:\LocalMachine\My\' + $thumbprint) -ErrorAction SilentlyContinue
    if (-not $cert) { $cert = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $thumbprint) -ErrorAction SilentlyContinue }
    if (-not $cert) { throw 'certificate-not-found' }
    Import-Module ExchangeOnlineManagement
    Connect-ExchangeOnline -AppId ([string]$in.appId) -Organization ([string]$in.organization) -Certificate $cert -ShowBanner:$false -CommandName Get-Mailbox,Set-Mailbox,Set-MailboxAutoReplyConfiguration,Add-MailboxPermission,Remove-MailboxPermission,Add-RecipientPermission,Remove-RecipientPermission
    $connected = $true
    $before = Get-Mailbox -Identity $mailbox
    if ([string]$before.ExternalDirectoryObjectId -ne $mailbox) { throw 'not-that-mailbox' }
    if ($before.IsDirSynced) { throw 'directory-synced' }
    if (@('DiscoveryMailbox','ArbitrationMailbox','AuditLogMailbox','AuxAuditLogMailbox','MonitoringMailbox','SupervisoryReviewPolicyMailbox','PublicFolderMailbox','SchedulingMailbox') -contains [string]$before.RecipientTypeDetails) { throw 'system-mailbox' }
    if (($operation -eq 'convertToShared') -and (@('UserMailbox','SharedMailbox') -notcontains [string]$before.RecipientTypeDetails)) { throw 'not-a-user-mailbox' }
    if ($grant) {
        $holder = Get-Mailbox -Identity $trustee -ErrorAction SilentlyContinue
        if (-not $holder) { throw 'holder-not-found' }
        if ([string]$holder.ExternalDirectoryObjectId -ne $trustee) { throw 'not-that-holder' }
        if ([string]$holder.RecipientTypeDetails -ne 'UserMailbox') { throw 'holder-not-a-user-mailbox' }
        if ($holder.AccountDisabled) { throw 'holder-disabled' }
    }
    $forwardToId = [string]$in.forwardToId
    if (($operation -eq 'setForwarding') -and $forwardToId) {
        if ($forwardToId -notmatch $guid) { throw 'target' }
        $target = Get-Mailbox -Identity $forwardToId -ErrorAction SilentlyContinue
        if (-not $target) { throw 'target-not-found' }
        if ([string]$target.ExternalDirectoryObjectId -ne $forwardToId) { throw 'not-that-target' }
        if ([string]$target.RecipientTypeDetails -ne 'UserMailbox') { throw 'target-not-a-user-mailbox' }
        if ($target.AccountDisabled) { throw 'target-disabled' }
        $own = New-Object System.Collections.Generic.List[string]
        foreach ($a in @($target.EmailAddresses)) { $own.Add([string]$a) }
        if (-not ($own -contains ('smtp:' + [string]$in.forwardTo))) { throw 'target-address' }
    }
    switch ($operation) {
        'read' { }
        'setAddresses' {
            $now = New-Object System.Collections.Generic.List[string]
            foreach ($a in @($before.EmailAddresses)) { $now.Add([string]$a) }
            $expected = New-Object System.Collections.Generic.List[string]
            foreach ($a in @($in.expected)) { $expected.Add([string]$a) }
            if ($now.Count -ne $expected.Count) { throw 'list-changed' }
            foreach ($a in $expected) { if (-not ($now -ccontains $a)) { throw 'list-changed' } }
            $list = New-Object System.Collections.Generic.List[string]
            foreach ($a in @($in.addresses)) { $list.Add([string]$a) }
            $begun = $true
            Set-Mailbox -Identity $mailbox -EmailAddresses $list.ToArray() -Confirm:$false
        }
        'setHidden' { $begun = $true; Set-Mailbox -Identity $mailbox -HiddenFromAddressListsEnabled ([bool]$in.hidden) -Confirm:$false }
        'setForwarding' { $begun = $true; Set-Mailbox -Identity $mailbox -ForwardingSmtpAddress ([string]$in.forwardTo) -ForwardingAddress $null -DeliverToMailboxAndForward ([bool]$in.keepCopy) -Confirm:$false }
        'clearForwarding' { $begun = $true; Set-Mailbox -Identity $mailbox -ForwardingSmtpAddress $null -ForwardingAddress $null -DeliverToMailboxAndForward $false -Confirm:$false }
        'convertToShared' { if ([string]$before.RecipientTypeDetails -ne 'SharedMailbox') { $begun = $true; Set-Mailbox -Identity $mailbox -Type Shared -Confirm:$false } }
        'setAutoReply' { $begun = $true; Set-MailboxAutoReplyConfiguration -Identity $mailbox -AutoReplyState Enabled -InternalMessage ([string]$in.internalReply) -ExternalMessage ([string]$in.externalReply) -ExternalAudience All -Confirm:$false }
        'clearAutoReply' { $begun = $true; Set-MailboxAutoReplyConfiguration -Identity $mailbox -AutoReplyState Disabled -Confirm:$false }
        'grantFullAccess' { $begun = $true; Add-MailboxPermission -Identity $mailbox -User $trustee -AccessRights FullAccess -InheritanceType All -Confirm:$false | Out-Null }
        'removeFullAccess' { $begun = $true; Remove-MailboxPermission -Identity $mailbox -User $trustee -AccessRights FullAccess -InheritanceType All -Confirm:$false }
        'grantSendAs' { $begun = $true; Add-RecipientPermission -Identity $mailbox -Trustee $trustee -AccessRights SendAs -Confirm:$false | Out-Null }
        'removeSendAs' { $begun = $true; Remove-RecipientPermission -Identity $mailbox -Trustee $trustee -AccessRights SendAs -Confirm:$false }
        'grantSendOnBehalf' { $begun = $true; Set-Mailbox -Identity $mailbox -GrantSendOnBehalfTo @{ add = $trustee } -Confirm:$false }
        'removeSendOnBehalf' { $begun = $true; Set-Mailbox -Identity $mailbox -GrantSendOnBehalfTo @{ remove = $trustee } -Confirm:$false }
        default { throw 'unknown operation' }
    }
    if ($operation -ne 'read') { $changed = $true }
    $after = Get-Mailbox -Identity $mailbox
    $addresses = New-Object System.Collections.Generic.List[string]
    foreach ($a in @($after.EmailAddresses)) { $addresses.Add([string]$a) }
    [pscustomobject]@{
        ok = $true
        addresses = $addresses.ToArray()
        primary = [string]$after.PrimarySmtpAddress
        hidden = [bool]$after.HiddenFromAddressListsEnabled
        forwardingSmtp = [string]$after.ForwardingSmtpAddress
        forwardingAddress = [string]$after.ForwardingAddress
        keepCopy = [bool]$after.DeliverToMailboxAndForward
    } | ConvertTo-Json -Compress -Depth 4
}
catch {
    [pscustomobject]@{ ok = $false; begun = $begun; changed = $changed; error = [string]$_.Exception.Message } | ConvertTo-Json -Compress
}
finally {
    if ($connected) { try { Disconnect-ExchangeOnline -Confirm:$false } catch { } }
}
";
}
