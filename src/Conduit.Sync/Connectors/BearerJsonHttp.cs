using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit.Sync.Connectors;

/// <summary>
/// One JSON call with a bearer token, for a source that reads a cloud service over plain HTTPS
/// (EXCHANGE-ONLINE-READ-01). The rules every such read needs are here once:
/// the token is attached only after the caller's host check passes (so a continuation link in a response can
/// never carry it elsewhere), a throttled or briefly unavailable service is asked again after the wait it names,
/// and that wait is clamped so a hostile or misconfigured server cannot stall a run.
///
/// The Azure Resource Graph source and the IdentityCenter sink each hold an older private copy of the retry
/// (recorded as merge candidates in the use-case register's duplicate decisions); new readers use this one.
/// </summary>
public static class BearerJsonHttp
{
    public const int MaxThrottleRetries = 5;
    public static readonly TimeSpan MinRetryAfter = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>What a call came back with. <see cref="Body"/> is set only for a success with a JSON body.</summary>
    public sealed class Response : IDisposable
    {
        public HttpStatusCode Status { get; init; }
        public JsonDocument? Body { get; init; }
        /// <summary>The service's short error code from a failed call's body, when it gave one. Never the body itself.</summary>
        public string? ErrorCode { get; init; }
        public bool IsSuccess => (int)Status >= 200 && (int)Status < 300;
        public void Dispose() => Body?.Dispose();
    }

    /// <summary>
    /// Sends one request and returns its outcome. A 429 or 503 is retried up to <see cref="MaxThrottleRetries"/>
    /// times; every other status is returned for the caller to judge. Throws before sending when
    /// <paramref name="hostAllowed"/> refuses the address.
    /// </summary>
    public static async Task<Response> SendAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        string token,
        string? jsonBody,
        Func<Uri, bool> hostAllowed,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken,
        Action<int, TimeSpan>? onThrottled = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !hostAllowed(uri))
            throw new InvalidOperationException(
                $"Refusing to send the sign-in token to '{(uri is null ? "an address that is not absolute" : uri.Host)}'.");

        delay ??= Task.Delay;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var request = new HttpRequestMessage(method, uri);
            if (jsonBody is not null)
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (headers is not null)
                foreach (var (name, value) in headers)
                    request.Headers.TryAddWithoutValidation(name, value);

            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode is (HttpStatusCode)429 or HttpStatusCode.ServiceUnavailable)
            {
                if (attempt >= MaxThrottleRetries)
                    throw new HttpRequestException(
                        $"{uri.Host} answered {(int)response.StatusCode} after {MaxThrottleRetries} retries.");
                var wait = RetryAfterOf(response);
                onThrottled?.Invoke(attempt + 1, wait);
                await delay(wait, cancellationToken);
                continue;
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new Response { Status = response.StatusCode, ErrorCode = ErrorCodeOf(text) };

            return new Response
            {
                Status = response.StatusCode,
                Body = string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 })
            };
        }
    }

    /// <summary>The wait a throttled answer names (seconds or a date), clamped to 1 to 60 seconds; 5 seconds when it names none.</summary>
    public static TimeSpan RetryAfterOf(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan asked;
        if (header?.Delta is { } delta && delta > TimeSpan.Zero) asked = delta;
        else if (header?.Date is { } date && date - DateTimeOffset.UtcNow > TimeSpan.Zero) asked = date - DateTimeOffset.UtcNow;
        else return DefaultRetryAfter;

        if (asked > MaxRetryAfter) return MaxRetryAfter;
        if (asked < MinRetryAfter) return MinRetryAfter;
        return asked;
    }

    /// <summary>
    /// The short code of an error body shaped {"error":{"code":"..."}} or {"error":"..."}; null for anything else.
    /// Only the code is kept (letters, digits, dot, underscore, dash; 80 characters), so no message text, address
    /// or identifier from a failed call reaches a log.
    /// </summary>
    public static string? ErrorCodeOf(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("error", out var error)) return null;
            var code = error.ValueKind switch
            {
                JsonValueKind.String => error.GetString(),
                JsonValueKind.Object when error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String => c.GetString(),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(code)) return null;
            var kept = new StringBuilder();
            foreach (var ch in code)
            {
                if (kept.Length >= 80) break;
                if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-') kept.Append(ch);
            }
            return kept.Length == 0 ? null : kept.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True for an https address on exactly <paramref name="host"/>; a look-alike or a sub-domain is refused.</summary>
    public static bool IsHttpsHost(Uri uri, string host) =>
        uri is not null && uri.IsAbsoluteUri
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The one rule for an attribute name that suggests a secret (a key, a secret, a password, a credential, a
/// token, a certificate file, script text). A reader drops such a value before it is stored. The Entra
/// connector's Graph collection reader holds the same rule privately (a merge candidate); new readers use this.
/// </summary>
public static class SecretFieldNames
{
    public static bool LooksSecret(string name) =>
        name.EndsWith("key", StringComparison.OrdinalIgnoreCase)
        || name.Contains("pfx", StringComparison.OrdinalIgnoreCase)
        || name.Contains("scriptcontent", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
        || name.Contains("privatekey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase);
}
