using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>
/// Runs one of the connector's TWO fixed scripts in Windows PowerShell and hands back what it printed: the read
/// script (<see cref="ExchangeOnlineShellScript.Text"/>) or the write script
/// (<see cref="ExchangeOnlineWriteScript.Text"/>). The host supplies it (Conduit's one shared PowerShell runner); a
/// test supplies recorded output. There is deliberately no script parameter: an implementation passes each
/// constant itself, so nothing that travels through this interface can ever become script, and a read can never
/// reach the script that changes things.
/// </summary>
public interface IExchangeOnlineShell
{
    Task<ExchangeShellRun> RunReadAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Runs the write script. Only <see cref="ExchangeOnlineMailboxWriter"/> calls this.</summary>
    Task<ExchangeShellRun> RunWriteAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed record ExchangeShellRun(bool Started, string? StartError, bool TimedOut, string StdOut, string StdErr);

/// <summary>One grant the script found: which kind, on which mailbox (its Entra object id), held by whom (as Exchange names them).</summary>
internal sealed record AccessGrant(string Kind, string MailboxId, string Trustee);

/// <summary>What a run came to: the grants, or the reason there are none; and how many mailboxes could not be asked.</summary>
/// <param name="MailboxesAnswered">EMPTY-PROOF-COUNTED-01: how many mailboxes Exchange answered for, as the script
/// counted them; null when the script did not say.</param>
internal sealed record AccessRead(IReadOnlyList<AccessGrant>? Grants, string? Failure, int MailboxesFailed, int? MailboxesAnswered = null);

/// <summary>
/// What only Exchange PowerShell says about one mailbox: litigation hold, the archive, and forwarding set on the
/// mailbox itself. A null member was not answered; it is never turned into "no".
/// MAILBOX-HYGIENE-01: also its size, item count and the last time its user did anything in it (Exchange's mailbox
/// statistics), and the sizes at which Exchange warns and stops it sending. <paramref name="StatisticsRead"/> says
/// whether the statistics were answered for this mailbox.
/// </summary>
internal sealed record MailboxFacts(
    bool? LitigationHoldEnabled, string? LitigationHoldDate, string? LitigationHoldOwner, string? LitigationHoldDuration,
    string? ArchiveStatus, string? ArchiveName, bool? AutoExpandingArchiveEnabled,
    string? ForwardingSmtpAddress, string? ForwardingAddress, bool? DeliverToMailboxAndForward,
    bool? StatisticsRead = null, long? SizeBytes = null, long? ItemCount = null, string? LastUserActionTime = null,
    long? SendQuotaBytes = null, long? WarningQuotaBytes = null);

/// <summary>An owner of a distribution list. The Entra object id is there when Exchange could say which recipient the owner is.</summary>
internal sealed record ListOwner(string? EntraObjectId, string Name, string? Address);

/// <summary>The rows of one run, or why there are none.</summary>
internal sealed record ShellRows(IReadOnlyList<JsonElement>? Rows, string? Failure, int Failed, int? Answered = null);

/// <summary>
/// The facts Microsoft offers only through Exchange Online PowerShell (EXCHANGE-ONLINE-READ-01): full access and
/// send-as; litigation hold, archive and mailbox-level forwarding; distribution list owners. These reads leave
/// plain HTTPS: one fixed, READ-ONLY script in Windows PowerShell with the ExchangeOnlineManagement module, signed
/// in as the same app registration with the same certificate. The script does one of three reads, named by the
/// <c>operation</c> in its input.
///
/// What keeps it read-only, in order: the session is opened with only four cmdlets loaded, all readers
/// (<c>-CommandName Get-MailboxPermission,Get-RecipientPermission,Get-DistributionGroup,Get-Recipient</c>), beside
/// the module's own Get-EXOMailbox; the script names no cmdlet that changes anything (pinned by a test); and the
/// app holds only view-only Exchange roles.
/// The module's own Get-EXO... readers must NOT be named in <c>-CommandName</c>: the first real trial did that and
/// Exchange answered "Module could not be correctly formed". They are available without being named.
///
/// Everything that varies (operation, application id, organisation, thumbprint, the mailbox ids) travels on
/// standard input as JSON and reaches the cmdlets only as parameter values. Nothing is ever parsed as script.
/// </summary>
internal static class ExchangeOnlineShellReads
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    public const string AccessOperation = "access";
    public const string MailboxesOperation = "mailboxes";
    public const string ListsOperation = "lists";

    private const string SelfTrustee = @"NT AUTHORITY\SELF";

    /// <summary>The script, a constant of the product. A test pins that it only reads.</summary>
    public const string Script = ExchangeOnlineShellScript.Text;

    private static readonly Regex OrganizationShape = new(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The organisation's own sign-in domain, the name Exchange PowerShell asks for: the accepted domain that ends
    /// .onmicrosoft.com and is not the mail-routing one. Null when the organisation's domains do not show one.
    /// </summary>
    public static string? OrganizationOf(IEnumerable<string> acceptedDomains) =>
        acceptedDomains
            .Where(d => d.EndsWith(".onmicrosoft.com", StringComparison.OrdinalIgnoreCase)
                        && !d.EndsWith(".mail.onmicrosoft.com", StringComparison.OrdinalIgnoreCase)
                        && OrganizationShape.IsMatch(d))
            .OrderBy(d => d.Length).ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    /// <summary>The JSON the script reads. Every value is checked for shape first; mailbox ids that are not plain GUIDs are left out.</summary>
    public static string BuildInput(ExchangeOnlineCredentials credentials, string organization, IEnumerable<string> mailboxIds) =>
        BuildInput(AccessOperation, credentials, organization, mailboxIds);

    public static string BuildInput(string operation, ExchangeOnlineCredentials credentials, string organization, IEnumerable<string>? mailboxIds = null)
    {
        if (operation is not (AccessOperation or MailboxesOperation or ListsOperation)) throw new ArgumentException("Not a read this script does.", nameof(operation));
        if (!OrganizationShape.IsMatch(organization)) throw new ArgumentException("Not a domain name.", nameof(organization));
        var ids = (mailboxIds ?? Array.Empty<string>()).Where(id => Guid.TryParse(id, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["operation"] = operation,
            ["appId"] = credentials.ClientId,
            ["organization"] = organization,
            ["thumbprint"] = credentials.CertificateThumbprint,
            ["mailboxes"] = ids
        });
    }

    // ─── full access and send-as ──────────────────────────────────────────

    public static async Task<AccessRead> ReadAsync(
        IExchangeOnlineShell shell, ExchangeOnlineCredentials credentials, string organization, IEnumerable<string> mailboxIds,
        CancellationToken cancellationToken) =>
        ToAccess(await RunAsync(shell, BuildInput(AccessOperation, credentials, organization, mailboxIds), cancellationToken));

    /// <summary>The last JSON line the script printed, as grants. Anything else is a failure, worded without echoing what was printed.</summary>
    public static AccessRead Parse(string stdout) => ToAccess(ParseRows(stdout));

    private static AccessRead ToAccess(ShellRows read)
    {
        if (read.Rows is null) return new AccessRead(null, read.Failure, 0);
        var grants = new List<AccessGrant>();
        foreach (var item in read.Rows)
        {
            var kind = ExchangeOnlineMapping.Str(item, "k");
            var mailbox = ExchangeOnlineMapping.Str(item, "m");
            var trustee = ExchangeOnlineMapping.Str(item, "t");
            if (mailbox is null || trustee is null) continue;
            if (kind is not (ExchangeOnlineMapping.FullAccess or ExchangeOnlineMapping.SendAs)) continue;
            // Every mailbox grants these to itself; that is not somebody's access.
            if (string.Equals(trustee, SelfTrustee, StringComparison.OrdinalIgnoreCase)) continue;
            grants.Add(new AccessGrant(kind, mailbox, trustee));
        }
        return new AccessRead(grants, null, read.Failed, read.Answered);
    }

    // ─── litigation hold, archive, mailbox-level forwarding ───────────────

    /// <summary>Every mailbox's facts by its Entra object id, or the reason there are none.</summary>
    public static async Task<(IReadOnlyDictionary<string, MailboxFacts>? Facts, string? Failure)> ReadMailboxFactsAsync(
        IExchangeOnlineShell shell, ExchangeOnlineCredentials credentials, string organization, CancellationToken cancellationToken)
    {
        var read = await RunAsync(shell, BuildInput(MailboxesOperation, credentials, organization), cancellationToken);
        return read.Rows is null ? (null, read.Failure) : (MailboxFactsOf(read.Rows), null);
    }

    internal static Dictionary<string, MailboxFacts> MailboxFactsOf(IEnumerable<JsonElement> rows)
    {
        var facts = new Dictionary<string, MailboxFacts>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!Guid.TryParse(ExchangeOnlineMapping.Str(row, "m"), out var id)) continue;
            facts[id.ToString("D")] = new MailboxFacts(
                Flag(row, "lh"), ExchangeOnlineMapping.Str(row, "lhd"), ExchangeOnlineMapping.Str(row, "lho"), ExchangeOnlineMapping.Str(row, "lhu"),
                ExchangeOnlineMapping.Str(row, "ast"), ExchangeOnlineMapping.Str(row, "an"), Flag(row, "aex"),
                ExchangeOnlineMapping.SmtpOf(ExchangeOnlineMapping.Str(row, "fs")), ExchangeOnlineMapping.Str(row, "fa"), Flag(row, "df"),
                Flag(row, "st"), Whole(row, "sz"), Whole(row, "ic"), ExchangeOnlineMapping.Str(row, "lua"), Whole(row, "pq"), Whole(row, "wq"));
        }
        return facts;
    }

    // ─── distribution list owners ─────────────────────────────────────────

    /// <summary>Every distribution list's owners by the list's Entra object id, or the reason there are none.</summary>
    public static async Task<(IReadOnlyDictionary<string, IReadOnlyList<ListOwner>>? Owners, string? Failure)> ReadListOwnersAsync(
        IExchangeOnlineShell shell, ExchangeOnlineCredentials credentials, string organization, CancellationToken cancellationToken)
    {
        var read = await RunAsync(shell, BuildInput(ListsOperation, credentials, organization), cancellationToken);
        return read.Rows is null ? (null, read.Failure) : (ListOwnersOf(read.Rows), null);
    }

    internal static Dictionary<string, IReadOnlyList<ListOwner>> ListOwnersOf(IEnumerable<JsonElement> rows)
    {
        var lists = new Dictionary<string, IReadOnlyList<ListOwner>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!Guid.TryParse(ExchangeOnlineMapping.Str(row, "g"), out var id)) continue;
            var owners = new List<ListOwner>();
            if (ExchangeOnlineMapping.TryProp(row, "o", out var o))
            {
                var items = o.ValueKind == JsonValueKind.Array ? o.EnumerateArray().ToList()
                    : o.ValueKind == JsonValueKind.Object ? new List<JsonElement> { o } : new List<JsonElement>();
                foreach (var item in items)
                {
                    var name = ExchangeOnlineMapping.Str(item, "n");
                    var entraId = Guid.TryParse(ExchangeOnlineMapping.Str(item, "i"), out var owner) ? owner.ToString("D") : null;
                    if (name is null && entraId is null) continue;
                    owners.Add(new ListOwner(entraId, name ?? entraId!, ExchangeOnlineMapping.Str(item, "a")));
                }
            }
            lists[id.ToString("D")] = owners;
        }
        return lists;
    }

    // ─── the run and its output ───────────────────────────────────────────

    private static async Task<ShellRows> RunAsync(IExchangeOnlineShell shell, string input, CancellationToken cancellationToken)
    {
        var run = await shell.RunReadAsync(input, Timeout, cancellationToken);
        if (!run.Started) return Failed("Windows PowerShell could not be started on this job server.");
        if (run.TimedOut) return Failed($"Exchange PowerShell did not finish within {Timeout.TotalMinutes:0} minutes.");
        return ParseRows(run.StdOut);
    }

    /// <summary>The rows of the last JSON line the script printed. Anything else is a failure, worded without echoing what was printed.</summary>
    public static ShellRows ParseRows(string stdout)
    {
        var line = (stdout ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        if (line is null) return Failed("Exchange PowerShell returned no result.");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!(root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True))
                return Failed(Explain(root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null));

            var items = new List<JsonElement>();
            if (root.TryGetProperty("rows", out var rows))
            {
                // Windows PowerShell can write a list of one as the one object.
                if (rows.ValueKind == JsonValueKind.Array) items.AddRange(rows.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object).Select(r => r.Clone()));
                else if (rows.ValueKind == JsonValueKind.Object) items.Add(rows.Clone());
            }
            var failed = root.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var n) ? n : 0;
            int? answered = root.TryGetProperty("answered", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var m) ? m : null;
            return new ShellRows(items, null, failed, answered);
        }
        catch (JsonException)
        {
            return Failed("Exchange PowerShell returned a result that could not be read (too long, or cut short).");
        }
    }

    private static ShellRows Failed(string why) => new(null, why, 0);

    private static bool? Flag(JsonElement row, string name) =>
        ExchangeOnlineMapping.TryProp(row, name, out var v)
            ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null
            : null;

    /// <summary>A whole number the script wrote, or null when it wrote none (or something that is not one).</summary>
    private static long? Whole(JsonElement row, string name) =>
        ExchangeOnlineMapping.TryProp(row, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;

    /// <summary>The script's own failure, as a sentence an administrator can act on. The raw text is passed on only in a bounded form.</summary>
    internal static string Explain(string? error)
    {
        var said = (error ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (said.Length == 0) return "Exchange PowerShell failed without saying why.";
        if (said.Contains("ExchangeOnlineManagement", StringComparison.OrdinalIgnoreCase) && said.Contains("module", StringComparison.OrdinalIgnoreCase))
            return "The ExchangeOnlineManagement PowerShell module is not installed for Windows PowerShell on this job server.";
        if (said == "certificate-not-found")
            return "No certificate with that thumbprint is in this job server's Personal certificate store.";
        // What the module says when the sign-in worked but it was given no commands to load. Seen for certain when
        // a command it was asked for does not exist for this app; an app with no Exchange permission or role is
        // reported to end here too, which is why both are named.
        if (said.Contains("Module could not be correctly formed", StringComparison.OrdinalIgnoreCase))
            return "Exchange PowerShell signed in but was given no commands for this app. Check that the app registration has the Office 365 Exchange Online application permission Exchange.ManageAsApp with admin consent, and is in an Exchange role group that may view recipients.";
        if (said.Contains("UnAuthorized", StringComparison.OrdinalIgnoreCase) || said.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || said.Contains("401", StringComparison.Ordinal) || said.Contains("403", StringComparison.Ordinal)
            || said.Contains("Forbidden", StringComparison.OrdinalIgnoreCase) || said.Contains("AADSTS", StringComparison.Ordinal))
            return "Exchange PowerShell refused the sign-in. The app registration needs the Office 365 Exchange Online application permission Exchange.ManageAsApp with admin consent, and an Exchange role group that may view recipients."
                   + (ExtractCode(said) is { } code ? $" ({code})" : string.Empty);
        if (said.Contains("CNG", StringComparison.OrdinalIgnoreCase) || said.Contains("Keyset", StringComparison.OrdinalIgnoreCase)
            || said.Contains("provider type", StringComparison.OrdinalIgnoreCase))
            return "Exchange PowerShell cannot use this certificate's key. It needs a certificate made with the older key provider (key spec KeyExchange).";
        return "Exchange PowerShell failed: " + (said.Length > 240 ? said[..240] : said);
    }

    private static string? ExtractCode(string text)
    {
        var match = Regex.Match(text, @"AADSTS\d{5,7}");
        return match.Success ? match.Value : null;
    }
}

/// <summary>
/// The one script this connector ever runs, as a compile-time constant: nothing can be joined into it at run time.
/// Public so the host passes it to its PowerShell runner by name.
/// </summary>
public static class ExchangeOnlineShellScript
{
    public const string Text = @"
$ErrorActionPreference = 'Stop'
$connected = $false
try {
    $in = [Console]::In.ReadToEnd() | ConvertFrom-Json
    $operation = [string]$in.operation
    $thumbprint = [string]$in.thumbprint
    if ($thumbprint -notmatch '^[0-9A-F]{40}$') { throw 'thumbprint' }
    $cert = Get-Item -LiteralPath ('Cert:\LocalMachine\My\' + $thumbprint) -ErrorAction SilentlyContinue
    if (-not $cert) { $cert = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $thumbprint) -ErrorAction SilentlyContinue }
    if (-not $cert) { throw 'certificate-not-found' }
    Import-Module ExchangeOnlineManagement
    Connect-ExchangeOnline -AppId ([string]$in.appId) -Organization ([string]$in.organization) -Certificate $cert -ShowBanner:$false -CommandName Get-MailboxPermission,Get-RecipientPermission,Get-DistributionGroup,Get-Recipient
    $connected = $true
    $rows = New-Object System.Collections.Generic.List[object]
    $failed = 0
    $answered = 0
    switch ($operation) {
        'access' {
            foreach ($id in @($in.mailboxes)) {
                $mailbox = [string]$id
                try {
                    foreach ($p in @(Get-MailboxPermission -Identity $mailbox)) {
                        if (-not $p.Deny -and -not $p.IsInherited -and ((@($p.AccessRights) -join ',') -match 'FullAccess')) {
                            $rows.Add([pscustomobject]@{ k = 'FullAccess'; m = $mailbox; t = [string]$p.User })
                        }
                    }
                    foreach ($p in @(Get-RecipientPermission -Identity $mailbox)) {
                        if (([string]$p.AccessControlType -eq 'Allow') -and -not $p.IsInherited -and ((@($p.AccessRights) -join ',') -match 'SendAs')) {
                            $rows.Add([pscustomobject]@{ k = 'SendAs'; m = $mailbox; t = [string]$p.Trustee })
                        }
                    }
                    $answered++
                }
                catch { $failed++ }
            }
        }
        'mailboxes' {
            $wanted = 'ExternalDirectoryObjectId','ExchangeGuid','LitigationHoldEnabled','LitigationHoldDate','LitigationHoldOwner','LitigationHoldDuration','ArchiveStatus','ArchiveName','AutoExpandingArchiveEnabled','ForwardingSmtpAddress','ForwardingAddress','DeliverToMailboxAndForward','ProhibitSendQuota','IssueWarningQuota'
            foreach ($x in @(Get-EXOMailbox -ResultSize Unlimited -Properties $wanted)) {
                $id = [string]$x.ExternalDirectoryObjectId
                if (-not $id) { continue }
                $since = $null
                if ($x.LitigationHoldDate) { $since = ([datetime]$x.LitigationHoldDate).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') }
                $stats = $null
                try { $stats = Get-EXOMailboxStatistics -ExchangeGuid $x.ExchangeGuid -Properties LastUserActionTime } catch { $stats = $null }
                $size = $null; $items = $null; $used = $null
                if ($stats) {
                    if (([string]$stats.TotalItemSize) -match '\(([0-9,]+) bytes\)') { $size = [int64]($Matches[1] -replace ',', '') }
                    if ($null -ne $stats.ItemCount) { $items = [int64]$stats.ItemCount }
                    if ($stats.LastUserActionTime) { $used = ([datetime]$stats.LastUserActionTime).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') }
                }
                $send = $null; $warn = $null
                if (([string]$x.ProhibitSendQuota) -match '\(([0-9,]+) bytes\)') { $send = [int64]($Matches[1] -replace ',', '') }
                if (([string]$x.IssueWarningQuota) -match '\(([0-9,]+) bytes\)') { $warn = [int64]($Matches[1] -replace ',', '') }
                $rows.Add([pscustomobject]@{
                    m = $id
                    lh = [bool]$x.LitigationHoldEnabled; lhd = $since; lho = [string]$x.LitigationHoldOwner; lhu = [string]$x.LitigationHoldDuration
                    ast = [string]$x.ArchiveStatus; an = (@($x.ArchiveName) -join '; '); aex = [bool]$x.AutoExpandingArchiveEnabled
                    fs = [string]$x.ForwardingSmtpAddress; fa = [string]$x.ForwardingAddress; df = [bool]$x.DeliverToMailboxAndForward
                    st = [bool]($null -ne $stats); sz = $size; ic = $items; lua = $used; pq = $send; wq = $warn
                })
            }
        }
        'lists' {
            $known = @{}
            foreach ($g in @(Get-DistributionGroup -ResultSize Unlimited)) {
                $gid = [string]$g.ExternalDirectoryObjectId
                if (-not $gid) { continue }
                $owners = New-Object System.Collections.Generic.List[object]
                foreach ($o in @($g.ManagedBy)) {
                    $name = [string]$o
                    if (-not $name) { continue }
                    if (-not $known.ContainsKey($name)) {
                        try {
                            $r = Get-Recipient -Identity $name | Select-Object -First 1
                            $known[$name] = [pscustomobject]@{ i = [string]$r.ExternalDirectoryObjectId; n = [string]$r.DisplayName; a = [string]$r.PrimarySmtpAddress }
                        }
                        catch { $known[$name] = [pscustomobject]@{ i = ''; n = $name; a = '' } }
                    }
                    $owners.Add($known[$name])
                }
                $rows.Add([pscustomobject]@{ g = $gid; o = $owners.ToArray() })
            }
        }
        default { throw 'unknown operation' }
    }
    Disconnect-ExchangeOnline -Confirm:$false
    $connected = $false
    [pscustomobject]@{ ok = $true; failed = $failed; answered = $answered; rows = $rows.ToArray() } | ConvertTo-Json -Compress -Depth 6
}
catch {
    $said = [string]$_.Exception.Message
    if ($connected) { try { Disconnect-ExchangeOnline -Confirm:$false } catch { } }
    [pscustomobject]@{ ok = $false; error = $said } | ConvertTo-Json -Compress
}
";
}
