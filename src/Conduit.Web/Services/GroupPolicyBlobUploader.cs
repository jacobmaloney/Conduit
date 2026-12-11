using System.Text.Json;

namespace Conduit.Web.Services;

/// <summary>
/// UC041 (record and list versions): hands the bytes of a policy's files to IdentityCenter, one request per file, on
/// the channel and key the command was claimed with. IdentityCenter limits each agent key's requests per minute, and
/// the same allowance carries the heartbeat, the claim and the command's completion, so the hand-overs are PACED
/// well under it: a first burst goes at once, after that one per <see cref="RefillInterval"/>. An answer of "slow
/// down" (HTTP 429) is waited out and the same file sent again, for as long as the server asks (bounded) and up to
/// <see cref="MaxSlowDownRetries"/> times; only then is the file reported as not kept. Neither bytes nor key are logged.
/// </summary>
public sealed class GroupPolicyBlobUploader
{
    /// <summary>How many hand-overs may go without waiting.</summary>
    public const int Burst = 20;
    /// <summary>After the burst, one hand-over per this long: 60 a minute, against IdentityCenter's 100 a minute for an agent key.</summary>
    public static readonly TimeSpan RefillInterval = TimeSpan.FromSeconds(1);
    /// <summary>How often one file is sent again after "slow down" before it is given up.</summary>
    public const int MaxSlowDownRetries = 4;
    /// <summary>The longest one wait after "slow down", whatever the server asked for.</summary>
    public static readonly TimeSpan MaxSlowDownWait = TimeSpan.FromSeconds(65);
    /// <summary>The first wait after "slow down" when the server names none; doubled each time.</summary>
    public static readonly TimeSpan FirstSlowDownWait = TimeSpan.FromSeconds(5);

    public const string UnreachableText = "IdentityCenter could not be reached to keep this file's bytes.";
    public const string TooBusyText = "IdentityCenter was too busy to take this file's bytes: it asked the job server to slow down each time they were sent. Record the policy again in a few minutes.";

    private readonly HttpClient _client;
    private readonly string _blobsUrl;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTime> _utcNow;
    private double _tokens = Burst;
    private DateTime _refilledAt;
    private string? _unreachable;

    /// <param name="delay">Waits; a test hands in its own clock. Defaults to <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    /// <param name="utcNow">The clock the pacing reads; defaults to the system's.</param>
    public GroupPolicyBlobUploader(HttpClient client, string baseUrl, Guid commandId, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTime>? utcNow = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _blobsUrl = string.Concat(baseUrl, "/api/agent/commands/", commandId.ToString(), "/blobs/");
        _delay = delay ?? Task.Delay;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _refilledAt = _utcNow();
    }

    /// <summary>Null when IdentityCenter took the bytes; otherwise the reason in words, for the list of files.</summary>
    public async Task<string?> UploadAsync(string sha256, byte[] bytes, CancellationToken ct)
    {
        // Once IdentityCenter cannot be reached at all, the remaining files are not each waited on in turn.
        if (_unreachable is not null) return _unreachable;

        var wait = FirstSlowDownWait;
        for (var attempt = 0; ; attempt++)
        {
            await PaceAsync(ct).ConfigureAwait(false);
            var (status, reason, retryAfter) = await PutAsync(string.Concat(_blobsUrl, sha256), bytes, ct).ConfigureAwait(false);
            if (status is >= 200 and < 300) return null;
            if (status == 0) return _unreachable = UnreachableText;
            if (status != 429)
                return string.IsNullOrEmpty(reason)
                    ? $"IdentityCenter did not take this file's bytes (HTTP {status})."
                    : $"IdentityCenter did not take this file's bytes (HTTP {status}: {reason}).";
            if (attempt >= MaxSlowDownRetries) return TooBusyText;

            // "Slow down": wait as long as the server asks (bounded), else a growing wait of our own; then the same file again.
            var pause = retryAfter is { } asked && asked > TimeSpan.Zero ? asked : wait;
            if (pause > MaxSlowDownWait) pause = MaxSlowDownWait;
            wait = wait + wait > MaxSlowDownWait ? MaxSlowDownWait : wait + wait;
            await _delay(pause, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Takes one token, waiting for the next refill when the burst is used up.</summary>
    private async Task PaceAsync(CancellationToken ct)
    {
        Refill();
        if (_tokens < 1)
        {
            await _delay(TimeSpan.FromSeconds((1 - _tokens) * RefillInterval.TotalSeconds), ct).ConfigureAwait(false);
            Refill();
            if (_tokens < 1) _tokens = 1;   // the wait was served, whatever the clock says
        }
        _tokens -= 1;
    }

    private void Refill()
    {
        var now = _utcNow();
        var earned = (now - _refilledAt).TotalSeconds / RefillInterval.TotalSeconds;
        if (earned <= 0) return;
        _tokens = Math.Min(Burst, _tokens + earned);
        _refilledAt = now;
    }

    private async Task<(int Status, string Reason, TimeSpan? RetryAfter)> PutAsync(string url, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var resp = await _client.PutAsync(url, content, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ((int)resp.StatusCode, Clip(ErrorOf(body)), RetryAfterOf(resp));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (0, string.Empty, null);
        }
    }

    /// <summary>How long the server asked to wait, from its Retry-After (seconds, or a date); null when it names none.</summary>
    public static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header is null) return null;
        if (header.Delta is { } delta) return delta;
        if (header.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    /// <summary>The server's reason out of an { "error": "..." } answer; the answer as it came when it is not one.</summary>
    public static string ErrorOf(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return error.GetString() ?? string.Empty;
        }
        catch (JsonException) { /* not JSON: shown as it came */ }
        return body;
    }

    private static string Clip(string text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Length <= 300 ? text.Trim() : string.Concat(text[..300].Trim(), "…");
}
