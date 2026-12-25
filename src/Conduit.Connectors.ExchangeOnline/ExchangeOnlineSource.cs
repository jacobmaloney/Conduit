using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Conduit.Sync.Orchestration;
using Conduit.Sync.Security;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.ExchangeOnline;

/// <summary>
/// READ-ONLY reader of Exchange Online (EXCHANGE-ONLINE-READ-01). Two services, both plain HTTPS, nothing
/// installed on the job server:
///   - the Exchange Online Admin API: the mailbox list with each mailbox's type and send-on-behalf delegates,
///     and the organisation's accepted domains;
///   - Microsoft Graph: inbox rules that forward (per mailbox), mail-enabled groups with their members, and
///     mail contacts.
/// It sends nothing but reads: the only cmdlets named anywhere in this file are Get-Mailbox and
/// Get-AcceptedDomain, and every Graph call is a GET.
///
/// What Microsoft answers only through Exchange PowerShell (full access and send-as; litigation hold, archive and
/// mailbox-level forwarding; distribution list owners) is read through one fixed read-only script when the
/// connection asks for it (see <see cref="ExchangeOnlineShellReads"/>). Dynamic distribution lists are not read.
///
/// REMOVALS: a class reports a complete read only when every page arrived and nothing cut it short. Anything
/// less and the run removes nothing.
/// </summary>
public sealed class ExchangeOnlineSource : IConnectorSource
{
    internal const string GraphScope = "https://graph.microsoft.com/.default";
    internal const string ExchangeScope = "https://outlook.office365.com/.default";
    internal const string GraphHostName = "graph.microsoft.com";
    internal const string ExchangeHostName = "outlook.office365.com";
    private const string GraphBase = "https://graph.microsoft.com/v1.0/";

    // The organisation's system mailbox, the routing hint an app-only call must send. Microsoft documents this
    // identifier as the same in every organisation.
    private const string SystemMailbox = "bb558c35-97f1-4cb9-8ff7-d53741dc928c";

    internal const int MaxPages = 5000;

    private const string ExchangeNeeds =
        "The app registration needs the Exchange.AdminAPI.ManageAsApp application permission with admin consent, and membership of an Exchange role group that may view recipients and configuration.";
    private const string RulesNeeds = "The app registration needs the Microsoft Graph application permission MailboxSettings.Read.";
    private const string GroupsNeeds = "The app registration needs the Microsoft Graph application permission GroupMember.Read.All.";
    private const string ContactsNeeds = "The app registration needs the Microsoft Graph application permission OrgContact.Read.All.";

    private readonly Guid _tenantId;
    private readonly CredentialProtector? _protector;
    private readonly ILogger _logger;
    private readonly ExchangeOnlineCredentials? _fixedCredentials;
    private readonly IExchangeTokenSource? _fixedTokens;
    private readonly HttpMessageHandler? _handlerOverride;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delay;
    private readonly IExchangeOnlineShell? _shell;

    public ExchangeOnlineSource(Guid tenantId, CredentialProtector protector, ILogger<ExchangeOnlineSource> logger, IExchangeOnlineShell? shell = null)
    {
        _tenantId = tenantId;
        _protector = protector;
        _logger = logger;
        _shell = shell;
    }

    /// <summary>
    /// Test seam: the credentials, the token and the HTTP handler are handed in, so a test reads recorded answers
    /// and makes no network call, opens no certificate store and needs no organisation.
    /// </summary>
    internal ExchangeOnlineSource(
        ExchangeOnlineCredentials credentials,
        IExchangeTokenSource tokens,
        HttpMessageHandler handler,
        ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IExchangeOnlineShell? shell = null)
    {
        _fixedCredentials = credentials;
        _fixedTokens = tokens;
        _handlerOverride = handler;
        _logger = logger;
        _delay = delay;
        _shell = shell;
    }

    public static bool IsSupportedClass(string? objectClass) =>
        ExchangeOnlineMapping.SupportedClasses.Contains(objectClass?.Trim().ToLowerInvariant());

    public IAsyncEnumerable<ConnectorObject> ReadAsync(string objectClass, SyncProjectScope scope, CancellationToken cancellationToken) =>
        ReadCoreAsync(objectClass, scope, new ReadTracker(), cancellationToken);

    public Task<SyncEnumerationResult> EnumerateAsync(
        string objectClass, SyncProjectScope scope, SyncCursor? cursor, CancellationToken cancellationToken)
    {
        // No changes-only read exists for these facts, so every run is a full read and no cursor is kept.
        var tracker = new ReadTracker();
        return Task.FromResult(new SyncEnumerationResult
        {
            Objects = ReadCoreAsync(objectClass, scope, tracker, cancellationToken),
            ResolveNewCursor = () => null,
            IsIncremental = false,
            WasCompleteRead = () => tracker.Complete,
            // Access hangs off mailboxes. No access rows means nobody has been given any ONLY when Exchange
            // PowerShell was really asked, about at least one mailbox, and answered for every one of them. With
            // that read switched off, or with no mailbox to ask about, an empty read proves nothing: the rows of
            // an earlier run with it on would be reported gone while Exchange still holds them (review, 2026-12-25).
            EmptyIsTheAnswer = () => tracker.Complete && tracker.MailboxesAnsweredForAccess > 0,
            // Send on behalf comes with the mailboxes on every run. Full access and send-as come only from Exchange
            // PowerShell: a run that did not get its answer for every mailbox speaks for send on behalf alone.
            SpeaksFor = id => !string.Equals(objectClass?.Trim(), ExchangeOnlineMapping.MailboxPermissionClass, StringComparison.OrdinalIgnoreCase)
                              || tracker.MailboxesAnsweredForAccess > 0
                              || ExchangeOnlineMapping.IsSendOnBehalfId(id)
        });
    }

    /// <summary>Reached the end with nothing cut short: the only state in which a run may remove what it did not see.</summary>
    internal sealed class ReadTracker
    {
        public bool Ended { get; set; }
        public bool CutShort { get; set; }
        public bool Complete => Ended && !CutShort;
        /// <summary>The mailboxes Exchange PowerShell was asked about for full access and send-as, set only once it has answered for every one of them.</summary>
        public int MailboxesAnsweredForAccess { get; set; }
    }

    private async IAsyncEnumerable<ConnectorObject> ReadCoreAsync(
        string objectClass, SyncProjectScope scope, ReadTracker tracker, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var wanted = objectClass?.Trim().ToLowerInvariant();
        if (!IsSupportedClass(wanted))
            throw new NotSupportedException(
                $"Exchange Online does not read the class '{objectClass}'. It reads: {string.Join(", ", ExchangeOnlineMapping.SupportedClasses)}.");

        using var session = await OpenAsync(cancellationToken);
        var objects = wanted switch
        {
            ExchangeOnlineMapping.MailboxClass => ReadMailboxesAsync(session, tracker, cancellationToken),
            ExchangeOnlineMapping.MailboxPermissionClass => ReadPermissionsAsync(session, tracker, cancellationToken),
            ExchangeOnlineMapping.DistributionListClass => ReadDistributionListsAsync(session, tracker, cancellationToken),
            ExchangeOnlineMapping.MailContactClass => ReadContactsAsync(session, tracker, cancellationToken),
            _ => ReadAcceptedDomainsAsync(session, tracker, cancellationToken)
        };

        var emitted = 0;
        await foreach (var obj in objects.WithCancellation(cancellationToken))
        {
            if (scope.MaxObjects.HasValue && emitted >= scope.MaxObjects.Value)
            {
                tracker.CutShort = true;
                yield break;
            }
            emitted++;
            yield return obj;
        }
        tracker.Ended = true;
    }

    // ─── the classes ──────────────────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadMailboxesAsync(
        Session session, ReadTracker tracker, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The organisation's own domains decide what "forwards outside" means. Without them the mailboxes are
        // still read; the records just do not claim inside or outside.
        HashSet<string>? acceptedDomains = null;
        try
        {
            acceptedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var domain in AcceptedDomainRowsAsync(session, new ReadTracker(), cancellationToken))
                if (ExchangeOnlineMapping.DomainNameOf(domain) is { } name) acceptedDomains.Add(name);
            if (acceptedDomains.Count == 0) acceptedDomains = null;
        }
        catch (ExchangeReadException ex)
        {
            acceptedDomains = null;
            await WarnAsync($"{ex.Message} Mailboxes are read without saying whether a forward goes outside the organisation.");
        }

        // Litigation hold, archive and mailbox-level forwarding: only Exchange PowerShell answers these. If that
        // read cannot happen the mailboxes still arrive, each saying the facts were not read.
        var factsAsked = session.Credentials.ReadMailboxAccess;
        IReadOnlyDictionary<string, MailboxFacts>? facts = null;
        if (factsAsked)
        {
            const string without = " Mailboxes are read without litigation hold, archive and mailbox-level forwarding.";
            var organization = await ShellOrganizationAsync(session, acceptedDomains, without, cancellationToken);
            if (organization is not null)
            {
                var (read, failure) = await ExchangeOnlineShellReads.ReadMailboxFactsAsync(_shell!, session.Credentials, organization, cancellationToken);
                if (read is null) await WarnAsync("Exchange Online: " + failure + without);
                facts = read;
            }
        }

        var rulesRefused = false;
        var rulesSkipped = 0;
        await foreach (var mailbox in MailboxRowsAsync(session, tracker, cancellationToken))
        {
            if (ExchangeOnlineMapping.IsSystemMailbox(mailbox)) continue;

            ForwardingRules? rules = null;
            var self = ExchangeOnlineMapping.MailboxRefOf(mailbox);
            if (!rulesRefused && self?.EntraObjectId is { } entraId)
            {
                var (rows, status, code) = await TryGraphListAsync(
                    session, $"{GraphBase}users/{entraId}/mailFolders/inbox/messageRules", advanced: false, new ReadTracker(), cancellationToken);
                if (rows is not null)
                {
                    rules = ExchangeOnlineMapping.ForwardingRulesOf(rows);
                }
                else if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    rulesRefused = true;
                    await WarnAsync(Refusal("inbox rules", status, code, RulesNeeds) + " Mailboxes are read without their forwarding rules.");
                }
                else
                {
                    // No mailbox behind this account that the service will open (a 404 for most), or a passing fault.
                    rulesSkipped++;
                }
            }

            MailboxFacts? own = null;
            if (self?.EntraObjectId is { } key) facts?.TryGetValue(key, out own);
            if (ExchangeOnlineMapping.Mailbox(mailbox, rules, acceptedDomains, factsAsked, own) is { } obj) yield return obj;
        }

        if (rulesSkipped > 0)
            await WarnAsync($"Exchange Online: the inbox rules of {rulesSkipped} mailbox(es) could not be opened; those records say the rules were not read.");
    }

    private async IAsyncEnumerable<ConnectorObject> ReadPermissionsAsync(
        Session session, ReadTracker tracker, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A delegate is named by address; linking it to its account needs every mailbox first.
        var mailboxes = new List<JsonElement>();
        await foreach (var mailbox in MailboxRowsAsync(session, tracker, cancellationToken))
            mailboxes.Add(mailbox);

        var index = ExchangeOnlineMapping.TrusteeIndex(mailboxes);
        foreach (var mailbox in mailboxes)
            foreach (var permission in ExchangeOnlineMapping.SendOnBehalfPermissions(mailbox, index))
                yield return permission;

        if (!session.Credentials.ReadMailboxAccess) yield break;

        // Full access and send-as: only Exchange PowerShell answers these. Whatever stops that read, the
        // send-on-behalf rows above have already gone out, and the class is marked cut short so the rows of an
        // earlier complete read are never removed on the strength of a read that did not happen.
        var grants = await ReadAccessGrantsAsync(session, mailboxes, tracker, cancellationToken);
        if (grants is null) yield break;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grant in grants)
        {
            if (!index.TryGetValue(grant.MailboxId, out var mailbox)) continue;
            index.TryGetValue(grant.Trustee, out var trustee);
            var row = ExchangeOnlineMapping.Permission(grant.Kind, mailbox, grant.Trustee, trustee);
            if (seen.Add(row.SourceId)) yield return row;
        }
    }

    /// <summary>
    /// The organisation name Exchange PowerShell signs in to, or null with the reason already in the run log
    /// (no runner in this host, the accepted domains unreadable, or no sign-in domain among them).
    /// </summary>
    private async Task<string?> ShellOrganizationAsync(Session session, IEnumerable<string>? knownDomains, string without, CancellationToken cancellationToken)
    {
        if (_shell is null)
        {
            await WarnAsync("Exchange Online: this host cannot run Exchange PowerShell." + without);
            return null;
        }

        var domains = knownDomains?.ToList();
        if (domains is null)
        {
            try
            {
                domains = new List<string>();
                await foreach (var domain in AcceptedDomainRowsAsync(session, new ReadTracker(), cancellationToken))
                    if (ExchangeOnlineMapping.DomainNameOf(domain) is { } name) domains.Add(name);
            }
            catch (ExchangeReadException ex)
            {
                await WarnAsync(ex.Message + without);
                return null;
            }
        }

        var organization = ExchangeOnlineShellReads.OrganizationOf(domains);
        if (organization is null)
            await WarnAsync("Exchange Online: the organisation's own sign-in domain was not among its accepted domains." + without);
        return organization;
    }

    /// <summary>
    /// For the write path (<see cref="ExchangeOnlineMailboxWriter"/>): this connection's sign-in values and the
    /// organisation name Exchange PowerShell needs, or the reason there are none. No warning is logged to a run
    /// log here; the caller words the refusal.
    /// </summary>
    internal async Task<ExchangeShellContext> ResolveShellContextAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var session = await OpenAsync(cancellationToken);
            var domains = new List<string>();
            await foreach (var domain in AcceptedDomainRowsAsync(session, new ReadTracker(), cancellationToken))
                if (ExchangeOnlineMapping.DomainNameOf(domain) is { } name) domains.Add(name);
            var organization = ExchangeOnlineShellReads.OrganizationOf(domains);
            return new ExchangeShellContext(session.Credentials, organization, domains,
                organization is null ? "The organisation's own sign-in domain was not among its accepted domains." : null);
        }
        catch (ExchangeReadException ex)
        {
            // This connector's own sentence (sign-in refused, read refused): safe to show.
            return new ExchangeShellContext(null, null, Array.Empty<string>(), ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "The Exchange Online connection could not be opened for a change.");
            return new ExchangeShellContext(null, null, Array.Empty<string>(), "This connection has no complete sign-in.");
        }
    }

    private async Task<IReadOnlyList<AccessGrant>?> ReadAccessGrantsAsync(
        Session session, List<JsonElement> mailboxes, ReadTracker tracker, CancellationToken cancellationToken)
    {
        const string without = " Full access and send-as were not read; send on behalf was.";
        var organization = await ShellOrganizationAsync(session, null, without, cancellationToken);
        if (organization is null)
        {
            tracker.CutShort = true;
            return null;
        }

        var ids = mailboxes.Where(m => !ExchangeOnlineMapping.IsSystemMailbox(m))
            .Select(m => ExchangeOnlineMapping.MailboxRefOf(m)?.EntraObjectId).Where(id => id is not null).Select(id => id!).ToList();
        if (ids.Count == 0) return Array.Empty<AccessGrant>();

        var read = await ExchangeOnlineShellReads.ReadAsync(_shell!, session.Credentials, organization, ids, cancellationToken);
        if (read.Grants is null)
        {
            tracker.CutShort = true;
            await WarnAsync("Exchange Online: " + read.Failure + without);
            return null;
        }
        if (read.MailboxesFailed > 0)
        {
            tracker.CutShort = true;
            await WarnAsync($"Exchange Online: full access and send-as could not be read for {read.MailboxesFailed} of {ids.Count} mailbox(es); nothing is removed on this run.");
        }
        else if (read.MailboxesAnswered != ids.Count)
        {
            // EMPTY-PROOF-COUNTED-01 (security review 2026-12-25): the proof that an empty answer is complete is the
            // script's own count of mailboxes Exchange answered for, not the number this side asked about.
            tracker.CutShort = true;
            await WarnAsync(read.MailboxesAnswered is { } answered
                ? $"Exchange Online: Exchange PowerShell answered for full access and send-as on {answered} of {ids.Count} mailbox(es); nothing is removed on this run."
                : "Exchange Online: Exchange PowerShell did not say how many mailboxes it answered for full access and send-as; nothing is removed on this run.");
        }
        else
        {
            tracker.MailboxesAnsweredForAccess = ids.Count;
        }
        return read.Grants;
    }

    private async IAsyncEnumerable<ConnectorObject> ReadDistributionListsAsync(
        Session session, ReadTracker tracker, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const string url = GraphBase + "groups?$filter=mailEnabled eq true&$count=true&$top=999"
            + "&$select=id,displayName,mail,mailNickname,proxyAddresses,description,groupTypes,mailEnabled,securityEnabled,onPremisesSyncEnabled";

        // Owners: only Exchange PowerShell answers them. Asked once, and only when there is a list to ask about.
        var ownersAsked = session.Credentials.ReadMailboxAccess;
        var ownersTried = false;
        IReadOnlyDictionary<string, IReadOnlyList<ListOwner>>? owners = null;

        var membersRefused = false;
        await foreach (var group in GraphListAsync(session, url, advanced: true, "distribution lists", GroupsNeeds, tracker, cancellationToken))
        {
            if (ExchangeOnlineMapping.ListKindOf(group) is null) continue;
            var id = ExchangeOnlineMapping.Str(group, "id");
            if (!Guid.TryParse(id, out var groupId)) continue;

            if (ownersAsked && !ownersTried)
            {
                ownersTried = true;
                const string without = " Distribution lists are read without their owners.";
                var organization = await ShellOrganizationAsync(session, null, without, cancellationToken);
                if (organization is not null)
                {
                    var (read, failure) = await ExchangeOnlineShellReads.ReadListOwnersAsync(_shell!, session.Credentials, organization, cancellationToken);
                    if (read is null) await WarnAsync("Exchange Online: " + failure + without);
                    owners = read;
                }
            }

            List<string>? memberIds = null;
            if (!membersRefused)
            {
                var (rows, status, code) = await TryGraphListAsync(
                    session, $"{GraphBase}groups/{groupId:D}/members?$select=id&$top=999", advanced: false, new ReadTracker(), cancellationToken);
                if (rows is not null)
                {
                    memberIds = rows.Select(r => ExchangeOnlineMapping.Str(r, "id")).Where(m => m is not null).Select(m => m!).ToList();
                }
                else if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    membersRefused = true;
                    await WarnAsync(Refusal("distribution list members", status, code, GroupsNeeds) + " Lists are read without their members.");
                }
            }

            IReadOnlyList<ListOwner>? own = null;
            owners?.TryGetValue(groupId.ToString("D"), out own);
            if (ExchangeOnlineMapping.DistributionList(group, memberIds, ownersAsked, own) is { } obj) yield return obj;
        }
    }

    private async IAsyncEnumerable<ConnectorObject> ReadContactsAsync(
        Session session, ReadTracker tracker, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const string url = GraphBase + "contacts?$top=999"
            + "&$select=id,displayName,mail,mailNickname,proxyAddresses,givenName,surname,companyName,department,jobTitle,onPremisesSyncEnabled";
        await foreach (var contact in GraphListAsync(session, url, advanced: false, "mail contacts", ContactsNeeds, tracker, cancellationToken))
            if (ExchangeOnlineMapping.MailContact(contact) is { } obj) yield return obj;
    }

    private async IAsyncEnumerable<ConnectorObject> ReadAcceptedDomainsAsync(
        Session session, ReadTracker tracker, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var domain in AcceptedDomainRowsAsync(session, tracker, cancellationToken))
            if (ExchangeOnlineMapping.AcceptedDomain(domain) is { } obj) yield return obj;
    }

    // ─── the two services ─────────────────────────────────────────────────

    private IAsyncEnumerable<JsonElement> MailboxRowsAsync(Session session, ReadTracker tracker, CancellationToken cancellationToken) =>
        ExchangeCmdletAsync(session, "Mailbox", "Get-Mailbox", unlimited: true, "mailboxes", tracker, cancellationToken);

    private IAsyncEnumerable<JsonElement> AcceptedDomainRowsAsync(Session session, ReadTracker tracker, CancellationToken cancellationToken) =>
        ExchangeCmdletAsync(session, "AcceptedDomain", "Get-AcceptedDomain", unlimited: false, "accepted domains", tracker, cancellationToken);

    /// <summary>
    /// One read through the Exchange Online Admin API, every page. Only a cmdlet whose name starts with "Get-" is
    /// ever sent: this reader has no way to ask for a change.
    /// </summary>
    private async IAsyncEnumerable<JsonElement> ExchangeCmdletAsync(
        Session session, string endpoint, string cmdlet, bool unlimited, string what, ReadTracker tracker,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!cmdlet.StartsWith("Get-", StringComparison.Ordinal))
            throw new InvalidOperationException($"Exchange Online is read-only here; '{cmdlet}' is not a read.");

        var body = BuildCmdletBody(cmdlet, unlimited);
        var headers = new Dictionary<string, string>
        {
            ["X-AnchorMailbox"] = $"APP:SystemMailbox{{{SystemMailbox}}}@{session.Credentials.TenantId}"
        };

        string? url = $"https://{ExchangeHostName}/adminapi/v2.0/{session.Credentials.TenantId}/{endpoint}";
        var pages = 0;
        while (url is not null)
        {
            if (pages++ >= MaxPages)
            {
                tracker.CutShort = true;
                yield break;
            }

            var token = await session.Tokens.GetTokenAsync(ExchangeScope, cancellationToken);
            List<JsonElement> rows;
            using (var response = await BearerJsonHttp.SendAsync(
                       session.Http, HttpMethod.Post, url, token, body, IsExchangeHost, headers, cancellationToken,
                       (attempt, wait) => LogThrottled(what, attempt, wait), _delay))
            {
                if (!response.IsSuccess)
                    throw new ExchangeReadException(Refusal(what, response.Status, response.ErrorCode, ExchangeNeeds));
                if (response.Body is null) yield break;
                rows = ExchangeOnlineMapping.RowsOf(response.Body.RootElement).Select(r => r.Clone()).ToList();
                url = ExchangeOnlineMapping.NextLinkOf(response.Body.RootElement);
            }

            foreach (var row in rows)
                if (row.ValueKind == JsonValueKind.Object) yield return row;
        }
    }

    internal static string BuildCmdletBody(string cmdlet, bool unlimited)
    {
        var input = new Dictionary<string, object> { ["CmdletName"] = cmdlet };
        if (unlimited) input["Parameters"] = new Dictionary<string, object> { ["ResultSize"] = "Unlimited" };
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["CmdletInput"] = input });
    }

    /// <summary>A Graph list, every page; a refusal stops the class with the permission it needs named.</summary>
    private async IAsyncEnumerable<JsonElement> GraphListAsync(
        Session session, string url, bool advanced, string what, string needs, ReadTracker tracker,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? next = url;
        var pages = 0;
        while (next is not null)
        {
            if (pages++ >= MaxPages)
            {
                tracker.CutShort = true;
                yield break;
            }

            var (rows, following, status, code) = await GraphPageAsync(session, next, advanced, what, cancellationToken);
            if (rows is null) throw new ExchangeReadException(Refusal(what, status, code, needs));
            foreach (var row in rows) yield return row;
            next = following;
        }
    }

    /// <summary>A Graph list read whole, or null with the status that stopped it. For the per-mailbox and per-list reads, where one refusal must not end the class.</summary>
    private async Task<(List<JsonElement>? Rows, HttpStatusCode Status, string? Code)> TryGraphListAsync(
        Session session, string url, bool advanced, ReadTracker tracker, CancellationToken cancellationToken)
    {
        var all = new List<JsonElement>();
        string? next = url;
        var pages = 0;
        while (next is not null)
        {
            if (pages++ >= MaxPages)
            {
                tracker.CutShort = true;
                break;
            }
            var (rows, following, status, code) = await GraphPageAsync(session, next, advanced, "a list", cancellationToken);
            if (rows is null) return (null, status, code);
            all.AddRange(rows);
            next = following;
        }
        return (all, HttpStatusCode.OK, null);
    }

    private async Task<(List<JsonElement>? Rows, string? Next, HttpStatusCode Status, string? Code)> GraphPageAsync(
        Session session, string url, bool advanced, string what, CancellationToken cancellationToken)
    {
        // A filter on mail-enabled groups is one of Graph's "advanced" queries, which it answers only with this header.
        var headers = advanced ? new Dictionary<string, string> { ["ConsistencyLevel"] = "eventual" } : null;
        var token = await session.Tokens.GetTokenAsync(GraphScope, cancellationToken);
        using var response = await BearerJsonHttp.SendAsync(
            session.Http, HttpMethod.Get, url, token, null, IsGraphHost, headers, cancellationToken,
            (attempt, wait) => LogThrottled(what, attempt, wait), _delay);
        if (!response.IsSuccess) return (null, null, response.Status, response.ErrorCode);
        if (response.Body is null) return (new List<JsonElement>(), null, response.Status, null);
        var rows = ExchangeOnlineMapping.RowsOf(response.Body.RootElement)
            .Where(r => r.ValueKind == JsonValueKind.Object).Select(r => r.Clone()).ToList();
        return (rows, ExchangeOnlineMapping.NextLinkOf(response.Body.RootElement), response.Status, null);
    }

    internal static bool IsGraphHost(Uri uri) => BearerJsonHttp.IsHttpsHost(uri, GraphHostName);
    internal static bool IsExchangeHost(Uri uri) => BearerJsonHttp.IsHttpsHost(uri, ExchangeHostName);

    /// <summary>One sentence for a read the service refused: what, the status, the service's short code, and what to grant. Never an address or a body.</summary>
    internal static string Refusal(string what, HttpStatusCode status, string? code, string needs)
    {
        var detail = code is null ? ((int)status).ToString() : $"{(int)status} {code}";
        var said = $"Exchange Online: {what} could not be read ({detail}).";
        return status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? $"{said} {needs}" : said;
    }

    private void LogThrottled(string what, int attempt, TimeSpan wait) =>
        _logger.LogWarning("Exchange Online: the service asked to wait {Seconds}s before {What} (retry {Attempt}/{Max}).",
            wait.TotalSeconds, what, attempt, BearerJsonHttp.MaxThrottleRetries);

    private async Task WarnAsync(string message)
    {
        _logger.LogWarning("{Message}", message);
        await SourceRunLogContext.LogAsync("Warning", message);
    }

    // ─── connection test ──────────────────────────────────────────────────

    public async Task<ConnectorTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var session = await OpenAsync(cancellationToken);

            var problems = new List<string>();
            var answered = new List<string>();

            try
            {
                var domains = 0;
                await foreach (var _ in AcceptedDomainRowsAsync(session, new ReadTracker(), cancellationToken)) domains++;
                answered.Add($"Exchange Online answered ({domains} accepted domain(s))");
            }
            catch (ExchangeReadException ex)
            {
                problems.Add(ex.Message);
            }

            foreach (var (label, url, advanced, needs) in new[]
                     {
                         ("mail-enabled groups", GraphBase + "groups?$filter=mailEnabled eq true&$count=true&$top=1&$select=id", true, GroupsNeeds),
                         ("mail contacts", GraphBase + "contacts?$top=1&$select=id", false, ContactsNeeds)
                     })
            {
                var (rows, _, status, code) = await GraphPageAsync(session, url, advanced, label, cancellationToken);
                if (rows is null) problems.Add(Refusal(label, status, code, needs));
                else answered.Add($"Microsoft Graph answered for {label}");
            }

            return new ConnectorTestResult
            {
                IsSuccessful = problems.Count == 0,
                Message = problems.Count == 0
                    ? "Connected, read-only. " + string.Join("; ", answered) + ". Inbox rules are checked at the first run."
                    : string.Join(" ", problems)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ConnectorTestResult { IsSuccessful = false, Message = ex.Message };
        }
    }

    // ─── session ──────────────────────────────────────────────────────────

    private sealed class Session : IDisposable
    {
        public required ExchangeOnlineCredentials Credentials { get; init; }
        public required IExchangeTokenSource Tokens { get; init; }
        public required HttpClient Http { get; init; }
        public bool OwnsTokens { get; init; }

        public void Dispose()
        {
            Http.Dispose();
            if (OwnsTokens) (Tokens as IDisposable)?.Dispose();
        }
    }

    private async Task<Session> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fixedCredentials is not null)
            return new Session
            {
                Credentials = _fixedCredentials,
                Tokens = _fixedTokens!,
                Http = new HttpClient(_handlerOverride!, disposeHandler: false)
            };

        var credentials = await ExchangeOnlineCredentialReader.ReadAsync(_protector!, _tenantId)
            ?? throw new InvalidOperationException(
                "This connection has no complete sign-in: it needs the organisation's directory ID, the application ID and the certificate thumbprint.");
        return new Session
        {
            Credentials = credentials,
            Tokens = new CertificateTokenSource(credentials),
            Http = new HttpClient(),
            OwnsTokens = true
        };
    }
}

/// <summary>A read the service refused or failed, already worded for the run log (no address, no body, no token).</summary>
internal sealed class ExchangeReadException : Exception
{
    public ExchangeReadException(string message) : base(message) { }
}
