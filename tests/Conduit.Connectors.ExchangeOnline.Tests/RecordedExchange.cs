using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Conduit.Connectors.ExchangeOnline;

namespace Conduit.Connectors.ExchangeOnline.Tests;

/// <summary>
/// The test double: an organisation that exists only as recorded answers. It stands in for both services
/// (the Exchange Online Admin API and Microsoft Graph), records every request it was sent, and lets a test
/// change one answer. No network, no certificate, no organisation.
///
/// The people are ordinary made-up names under example.com.
/// </summary>
internal sealed class RecordedExchange : HttpMessageHandler
{
    public const string Tenant = "11111111-1111-1111-1111-111111111111";
    public const string Token = "recorded-sign-in";

    public const string JohnId = "aaaaaaaa-0000-0000-0000-000000000001";
    public const string MaryId = "aaaaaaaa-0000-0000-0000-000000000002";
    public const string SalesId = "aaaaaaaa-0000-0000-0000-000000000003";
    public const string RoomId = "aaaaaaaa-0000-0000-0000-000000000004";
    public const string VanId = "aaaaaaaa-0000-0000-0000-000000000005";
    public const string AllStaffId = "bbbbbbbb-0000-0000-0000-000000000001";
    public const string FinanceId = "bbbbbbbb-0000-0000-0000-000000000002";
    public const string ProjectTeamId = "bbbbbbbb-0000-0000-0000-000000000003";
    public const string ContactId = "cccccccc-0000-0000-0000-000000000001";

    public sealed record Sent(HttpMethod Method, Uri Uri, string? Body, string? Authorization, string? Anchor, string? Consistency);

    public List<Sent> Requests { get; } = new();

    /// <summary>A test's own answer for a request; return null to fall through to the recording.</summary>
    public Func<Sent, HttpResponseMessage?>? Override { get; set; }

    public const string ClientId = "22222222-2222-2222-2222-222222222222";

    public static ExchangeOnlineSource Source(RecordedExchange exchange, List<TimeSpan>? waits = null, RecordedShell? shell = null, bool readAccess = false) =>
        new(new ExchangeOnlineCredentials(Tenant, ClientId, new string('A', 40), readAccess),
            new FixedToken(), exchange, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            (wait, _) => { waits?.Add(wait); return Task.CompletedTask; }, shell);

    /// <summary>Exchange PowerShell as a recording: it keeps what it was asked to run and prints what a test gave it.</summary>
    public sealed class RecordedShell : IExchangeOnlineShell
    {
        private readonly Func<string, ExchangeShellRun> _answer;
        public RecordedShell(string stdout) : this(input => new ExchangeShellRun(true, null, false, AsTheScriptCounts(input, stdout), "")) { }

        /// <summary>
        /// EMPTY-PROOF-COUNTED-01: the access script reports how many mailboxes Exchange answered for. A recording made
        /// before it did is given that count as the script would: the mailboxes asked about, less those that failed.
        /// A recording that already says, or says nothing about failures, is left as it is.
        /// </summary>
        private static string AsTheScriptCounts(string input, string stdout)
        {
            var at = stdout.IndexOf("\"ok\":true,\"failed\":", StringComparison.Ordinal);
            if (at < 0 || stdout.Contains("\"answered\"", StringComparison.Ordinal)) return stdout;
            int asked;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(input);
                asked = doc.RootElement.TryGetProperty("mailboxes", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Array ? m.GetArrayLength() : -1;
            }
            catch (System.Text.Json.JsonException) { return stdout; }
            if (asked < 0) return stdout;
            var start = at + "\"ok\":true,\"failed\":".Length;
            var end = start;
            while (end < stdout.Length && char.IsDigit(stdout[end])) end++;
            var failed = int.Parse(stdout[start..end], System.Globalization.CultureInfo.InvariantCulture);
            return string.Concat(stdout[..end], ",\"answered\":", Math.Max(0, asked - failed).ToString(System.Globalization.CultureInfo.InvariantCulture), stdout[end..]);
        }
        public RecordedShell(Func<string, ExchangeShellRun> answer) => _answer = answer;

        public List<(string Input, TimeSpan Timeout)> Runs { get; } = new();

        public Task<ExchangeShellRun> RunReadAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Runs.Add((standardInput, timeout));
            return Task.FromResult(_answer(standardInput));
        }

        /// <summary>What was sent to the WRITE script, kept apart so a test can prove a read never reaches it.</summary>
        public List<(string Input, TimeSpan Timeout)> Writes { get; } = new();

        public Task<ExchangeShellRun> RunWriteAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Writes.Add((standardInput, timeout));
            return Task.FromResult(_answer(standardInput));
        }
    }

    /// <summary>The accepted domains with the organisation's own sign-in domain among them, as a real organisation has.</summary>
    public const string AcceptedDomainsWithSignInDomain = """
        [
          { "DomainName": "example.com", "DomainType": "Authoritative", "Default": true },
          { "DomainName": "example.mail.onmicrosoft.com", "DomainType": "Authoritative", "Default": false },
          { "DomainName": "example.onmicrosoft.com", "DomainType": "Authoritative", "Default": false }
        ]
        """;

    private sealed class FixedToken : IExchangeTokenSource
    {
        public Task<string> GetTokenAsync(string scope, CancellationToken cancellationToken) => Task.FromResult(Token);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var sent = new Sent(
            request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-AnchorMailbox", out var a) ? a.Single() : null,
            request.Headers.TryGetValues("ConsistencyLevel", out var c) ? c.Single() : null);
        Requests.Add(sent);
        return Override?.Invoke(sent) ?? Recorded(sent);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Throttled(int seconds)
    {
        var response = new HttpResponseMessage((HttpStatusCode)429);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    public static string? CmdletOf(Sent sent)
    {
        if (sent.Body is null) return null;
        using var doc = JsonDocument.Parse(sent.Body);
        return doc.RootElement.GetProperty("CmdletInput").GetProperty("CmdletName").GetString();
    }

    private static HttpResponseMessage Recorded(Sent sent)
    {
        var uri = sent.Uri;
        var path = uri.AbsolutePath;
        var query = Uri.UnescapeDataString(uri.Query);

        if (uri.Host == "outlook.office365.com")
        {
            if (path.EndsWith("/AcceptedDomain")) return Json(AcceptedDomains);
            if (path.EndsWith("/Mailbox"))
                return Json(query.Contains("page=2") ? MailboxesPageTwo : MailboxesPageOne);
            return Json("{\"error\":{\"code\":\"UnsupportedEndpoint\"}}", HttpStatusCode.BadRequest);
        }

        if (uri.Host == "graph.microsoft.com")
        {
            if (path.EndsWith("/mailFolders/inbox/messageRules"))
            {
                if (path.Contains(JohnId)) return Json(JohnsRules);
                if (path.Contains(RoomId)) return Json("{\"error\":{\"code\":\"MailboxNotEnabledForRESTAPI\"}}", HttpStatusCode.NotFound);
                return Json("{\"value\":[]}");
            }
            if (path.EndsWith("/members"))
            {
                if (path.Contains(AllStaffId))
                    return Json(query.Contains("page=2")
                        ? $"{{\"value\":[{{\"id\":\"{SalesId}\"}}]}}"
                        : $"{{\"value\":[{{\"id\":\"{JohnId}\"}},{{\"id\":\"{MaryId}\"}}],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/groups/{AllStaffId}/members?page=2\"}}");
                return Json($"{{\"value\":[{{\"id\":\"{MaryId}\"}}]}}");
            }
            if (path.EndsWith("/v1.0/groups")) return Json(Groups);
            if (path.EndsWith("/v1.0/contacts")) return Json(Contacts);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    // ─── the recording ────────────────────────────────────────────────────

    public const string AcceptedDomains = """
        [
          { "DomainName": "example.com", "DomainType": "Authoritative", "Default": true, "Name": "example.com" },
          { "DomainName": "mail.example.com", "DomainType": "InternalRelay", "Default": false, "Name": "mail.example.com" }
        ]
        """;

    public static readonly string MailboxesPageOne = $$"""
        {
          "value": [
            {
              "Identity": "John Smith", "Id": "John Smith", "Name": "John Smith", "DisplayName": "John Smith",
              "UserPrincipalName": "john.smith@example.com", "Alias": "john.smith",
              "ExternalDirectoryObjectId": "{{JohnId}}",
              "RecipientType": "UserMailbox", "RecipientTypeDetails": "UserMailbox",
              "EmailAddresses": [ "SMTP:john.smith@example.com", "smtp:jsmith@mail.example.com" ],
              "PrimarySmtpAddress": "john.smith@example.com", "MaxSendSize": "35 MB (36,700,160 bytes)",
              "GrantSendOnBehalfTo": [],
              "ForwardingSmtpAddress": "smtp:john.personal@example.org", "DeliverToMailboxAndForward": true,
              "LitigationHoldEnabled": false, "ArchiveStatus": "None",
              "SharingPolicyKey": "must-never-be-passed-on"
            },
            {
              "Identity": "Mary Jones", "Name": "Mary Jones", "DisplayName": "Mary Jones",
              "UserPrincipalName": "mary.jones@example.com", "Alias": "mary.jones",
              "ExternalDirectoryObjectId": "{{MaryId}}",
              "RecipientType": "UserMailbox", "RecipientTypeDetails": "UserMailbox",
              "EmailAddresses": [ "SMTP:mary.jones@example.com" ],
              "PrimarySmtpAddress": "mary.jones@example.com",
              "GrantSendOnBehalfTo": []
            },
            {
              "Identity": "Sales", "Name": "Sales", "DisplayName": "Sales",
              "UserPrincipalName": "sales@example.com", "Alias": "sales",
              "ExternalDirectoryObjectId": "{{SalesId}}",
              "RecipientType": "UserMailbox", "RecipientTypeDetails": "SharedMailbox",
              "EmailAddresses": [ "SMTP:sales@example.com" ],
              "PrimarySmtpAddress": "sales@example.com",
              "GrantSendOnBehalfTo": [ "mary.jones@example.com", "former.agency@example.org" ]
            }
          ],
          "@odata.nextLink": "https://outlook.office365.com/adminapi/v2.0/{{Tenant}}/Mailbox?page=2"
        }
        """;

    public static readonly string MailboxesPageTwo = $$"""
        {
          "value": [
            {
              "Identity": "Board Room", "Name": "Board Room", "DisplayName": "Board Room",
              "UserPrincipalName": "board.room@example.com", "Alias": "board.room",
              "ExternalDirectoryObjectId": "{{RoomId}}",
              "RecipientType": "UserMailbox", "RecipientTypeDetails": "RoomMailbox",
              "EmailAddresses": [ "SMTP:board.room@example.com" ],
              "PrimarySmtpAddress": "board.room@example.com",
              "GrantSendOnBehalfTo": [ "jsmith@mail.example.com" ]
            },
            {
              "Identity": "Pool Van", "Name": "Pool Van", "DisplayName": "Pool Van",
              "UserPrincipalName": "pool.van@example.com", "Alias": "pool.van",
              "ExternalDirectoryObjectId": "{{VanId}}",
              "RecipientType": "UserMailbox", "RecipientTypeDetails": "EquipmentMailbox",
              "EmailAddresses": [ "SMTP:pool.van@example.com" ],
              "PrimarySmtpAddress": "pool.van@example.com",
              "GrantSendOnBehalfTo": []
            },
            {
              "Identity": "DiscoverySearchMailbox{D919BA05-46A6-415f-80AD-7E09334BB852}",
              "Name": "DiscoverySearchMailbox{D919BA05-46A6-415f-80AD-7E09334BB852}",
              "DisplayName": "Discovery Search Mailbox", "Alias": "DiscoverySearchMailbox{D919BA05-46A6-415f-80AD-7E09334BB852}",
              "UserPrincipalName": "DiscoverySearchMailbox{D919BA05-46A6-415f-80AD-7E09334BB852}@example.com",
              "ExternalDirectoryObjectId": "",
              "RecipientType": "UserMailbox", "RecipientTypeDetails": "DiscoveryMailbox",
              "EmailAddresses": [ "SMTP:DiscoverySearchMailbox{D919BA05-46A6-415f-80AD-7E09334BB852}@example.com" ],
              "PrimarySmtpAddress": "DiscoverySearchMailbox{D919BA05-46A6-415f-80AD-7E09334BB852}@example.com",
              "GrantSendOnBehalfTo": [ "mary.jones@example.com" ]
            }
          ]
        }
        """;

    public const string JohnsRules = """
        {
          "value": [
            {
              "id": "r1", "displayName": "Copy to my other address", "isEnabled": true,
              "actions": { "forwardTo": [ { "emailAddress": { "name": "John", "address": "john.personal@example.org" } } ] }
            },
            {
              "id": "r2", "displayName": "To my assistant", "isEnabled": true,
              "actions": { "redirectTo": [ { "emailAddress": { "name": "Mary Jones", "address": "mary.jones@example.com" } } ] }
            },
            {
              "id": "r3", "displayName": "Old forward, switched off", "isEnabled": false,
              "actions": { "forwardTo": [ { "emailAddress": { "address": "someone@example.net" } } ] }
            },
            {
              "id": "r4", "displayName": "Newsletters to a folder", "isEnabled": true,
              "actions": { "moveToFolder": "AAMkAGI2" }
            }
          ]
        }
        """;

    public static readonly string Groups = $$"""
        {
          "value": [
            {
              "id": "{{AllStaffId}}", "displayName": "All Staff", "mail": "all.staff@example.com", "mailNickname": "all.staff",
              "proxyAddresses": [ "SMTP:all.staff@example.com" ], "description": "Everyone",
              "groupTypes": [], "mailEnabled": true, "securityEnabled": false, "onPremisesSyncEnabled": null
            },
            {
              "id": "{{FinanceId}}", "displayName": "Finance Approvers", "mail": "finance.approvers@example.com",
              "mailNickname": "finance.approvers", "proxyAddresses": [ "SMTP:finance.approvers@example.com" ],
              "groupTypes": [], "mailEnabled": true, "securityEnabled": true
            },
            {
              "id": "{{ProjectTeamId}}", "displayName": "Project Team", "mail": "project.team@example.com",
              "mailNickname": "project.team", "groupTypes": [ "Unified" ], "mailEnabled": true, "securityEnabled": false
            }
          ]
        }
        """;

    public static readonly string Contacts = $$"""
        {
          "value": [
            {
              "id": "{{ContactId}}", "displayName": "Robert Brown (Supplier)", "mail": "robert.brown@example.org",
              "mailNickname": "robert.brown", "proxyAddresses": [ "SMTP:robert.brown@example.org" ],
              "givenName": "Robert", "surname": "Brown", "companyName": "A Supplier", "department": "Accounts",
              "jobTitle": "Account Manager", "onPremisesSyncEnabled": null
            }
          ]
        }
        """;
}
