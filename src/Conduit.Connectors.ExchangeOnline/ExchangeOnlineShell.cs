using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>
/// Runs the connector's ONE fixed script (<see cref="ExchangeOnlineAccessScript.Text"/>) in Windows PowerShell and
/// hands back what it printed. The host supplies it (Conduit's one shared PowerShell runner); a test supplies
/// recorded output. There is deliberately no script parameter: an implementation passes the constant itself, so
/// nothing that travels through this interface can ever become script.
/// </summary>
public interface IExchangeOnlineShell
{
    Task<ExchangeShellRun> RunAccessReadAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed record ExchangeShellRun(bool Started, string? StartError, bool TimedOut, string StdOut, string StdErr);

/// <summary>One grant the script found: which kind, on which mailbox (its Entra object id), held by whom (as Exchange names them).</summary>
internal sealed record AccessGrant(string Kind, string MailboxId, string Trustee);

/// <summary>What a run came to: the grants, or the reason there are none; and how many mailboxes could not be asked.</summary>
internal sealed record AccessRead(IReadOnlyList<AccessGrant>? Grants, string? Failure, int MailboxesFailed);

/// <summary>
/// Full access and send-as (EXCHANGE-ONLINE-READ-01, the PowerShell slice). Microsoft offers these two only through
/// Exchange Online PowerShell, so this one read leaves plain HTTPS: a fixed, READ-ONLY script in Windows PowerShell
/// with the ExchangeOnlineManagement module, signed in as the same app registration with the same certificate.
///
/// What keeps it read-only, in order: the session is opened with only two cmdlets loaded, both readers
/// (<c>-CommandName Get-MailboxPermission,Get-RecipientPermission</c>); the script names no cmdlet that
/// changes anything (pinned by a test); and the app holds only view-only Exchange roles.
/// The two are the cmdlets the service supplies. The module's own Get-EXO... readers cannot be named in
/// <c>-CommandName</c>: the first real trial did that and Exchange answered "Module could not be correctly formed".
///
/// Everything that varies (application id, organisation, thumbprint, the mailbox ids) travels on standard input
/// as JSON and reaches the cmdlets only as parameter values. Nothing is ever parsed as script.
/// </summary>
internal static class ExchangeOnlineAccessShell
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    private const string SelfTrustee = @"NT AUTHORITY\SELF";

    /// <summary>The script, a constant of the product. A test pins that it only reads.</summary>
    public const string Script = ExchangeOnlineAccessScript.Text;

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
    public static string BuildInput(ExchangeOnlineCredentials credentials, string organization, IEnumerable<string> mailboxIds)
    {
        if (!OrganizationShape.IsMatch(organization)) throw new ArgumentException("Not a domain name.", nameof(organization));
        var ids = mailboxIds.Where(id => Guid.TryParse(id, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["appId"] = credentials.ClientId,
            ["organization"] = organization,
            ["thumbprint"] = credentials.CertificateThumbprint,
            ["mailboxes"] = ids
        });
    }

    public static async Task<AccessRead> ReadAsync(
        IExchangeOnlineShell shell, ExchangeOnlineCredentials credentials, string organization, IEnumerable<string> mailboxIds,
        CancellationToken cancellationToken)
    {
        var run = await shell.RunAccessReadAsync(BuildInput(credentials, organization, mailboxIds), Timeout, cancellationToken);
        if (!run.Started) return Failed("Windows PowerShell could not be started on this job server.");
        if (run.TimedOut) return Failed($"Exchange PowerShell did not finish within {Timeout.TotalMinutes:0} minutes.");
        return Parse(run.StdOut);
    }

    /// <summary>The last JSON line the script printed. Anything else is a failure, worded without echoing what was printed.</summary>
    public static AccessRead Parse(string stdout)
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

            var grants = new List<AccessGrant>();
            if (root.TryGetProperty("rows", out var rows))
            {
                // Windows PowerShell writes a list of one as the one object.
                var items = rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray().ToList()
                    : rows.ValueKind == JsonValueKind.Object ? new List<JsonElement> { rows } : new List<JsonElement>();
                foreach (var item in items)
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
            }
            var failed = root.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var n) ? n : 0;
            return new AccessRead(grants, null, failed);
        }
        catch (JsonException)
        {
            return Failed("Exchange PowerShell returned a result that could not be read (too long, or cut short).");
        }
    }

    private static AccessRead Failed(string why) => new(null, why, 0);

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
public static class ExchangeOnlineAccessScript
{
    public const string Text = @"

$ErrorActionPreference = 'Stop'
$connected = $false
try {
    $in = [Console]::In.ReadToEnd() | ConvertFrom-Json
    $thumbprint = [string]$in.thumbprint
    if ($thumbprint -notmatch '^[0-9A-F]{40}$') { throw 'thumbprint' }
    $cert = Get-Item -LiteralPath ('Cert:\LocalMachine\My\' + $thumbprint) -ErrorAction SilentlyContinue
    if (-not $cert) { $cert = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $thumbprint) -ErrorAction SilentlyContinue }
    if (-not $cert) { throw 'certificate-not-found' }
    Import-Module ExchangeOnlineManagement
    Connect-ExchangeOnline -AppId ([string]$in.appId) -Organization ([string]$in.organization) -Certificate $cert -ShowBanner:$false -CommandName Get-MailboxPermission,Get-RecipientPermission
    $connected = $true
    $rows = New-Object System.Collections.Generic.List[object]
    $failed = 0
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
        }
        catch { $failed++ }
    }
    Disconnect-ExchangeOnline -Confirm:$false
    $connected = $false
    [pscustomobject]@{ ok = $true; failed = $failed; rows = $rows.ToArray() } | ConvertTo-Json -Compress -Depth 4
}
catch {
    $said = [string]$_.Exception.Message
    if ($connected) { try { Disconnect-ExchangeOnline -Confirm:$false } catch { } }
    [pscustomobject]@{ ok = $false; error = $said } | ConvertTo-Json -Compress
}
";
}
