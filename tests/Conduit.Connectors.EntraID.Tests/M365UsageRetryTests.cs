using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Connectors.EntraID;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>M365-USAGE-RETRY-01: a briefly unavailable usage report service is asked again and does not fail the step.</summary>
public class M365UsageRetryTests
{
    private static Func<CancellationToken, Task<HttpResponseMessage>> Answers(Queue<HttpResponseMessage> answers, List<int> sent) =>
        _ => { sent.Add(sent.Count + 1); return Task.FromResult(answers.Dequeue()); };

    [Fact]
    public async Task A_bad_gateway_then_a_good_answer_is_one_retry_with_a_five_second_wait()
    {
        var sent = new List<int>(); var waits = new List<TimeSpan>(); var told = new List<(int, int)>();
        var answers = new Queue<HttpResponseMessage>(new[] { new HttpResponseMessage(HttpStatusCode.BadGateway), new HttpResponseMessage(HttpStatusCode.OK) });

        using var result = await M365UsageReportSource.GetWithRetryAsync(Answers(answers, sent), CancellationToken.None,
            onRetry: (attempt, status, _) => { told.Add((attempt, status)); return Task.CompletedTask; },
            delay: (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(2, sent.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5) }, waits);
        Assert.Equal(new[] { (1, 502) }, told);
    }

    [Fact]
    public async Task It_gives_up_after_five_retries_and_returns_the_last_answer_for_the_caller_to_fail_on()
    {
        var sent = new List<int>(); var waits = new List<TimeSpan>();
        var answers = new Queue<HttpResponseMessage>();
        for (var i = 0; i < 10; i++) answers.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        using var result = await M365UsageReportSource.GetWithRetryAsync(Answers(answers, sent), CancellationToken.None,
            delay: (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Equal(M365UsageReportSource.MaxTransientRetries + 1, sent.Count);
        Assert.Equal(new[] { 5d, 10d, 15d, 20d, 25d }, waits.ConvertAll(w => w.TotalSeconds));
        Assert.Throws<HttpRequestException>(() => result.EnsureSuccessStatusCode());
    }

    [Fact]
    public async Task The_wait_the_service_names_is_used_and_clamped_to_a_minute()
    {
        var waits = new List<TimeSpan>(); var sent = new List<int>();
        var throttled = new HttpResponseMessage((HttpStatusCode)429);
        throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1));
        var answers = new Queue<HttpResponseMessage>(new[] { throttled, new HttpResponseMessage(HttpStatusCode.OK) });

        using var result = await M365UsageReportSource.GetWithRetryAsync(Answers(answers, sent), CancellationToken.None,
            delay: (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        Assert.Equal(new[] { TimeSpan.FromSeconds(60) }, waits);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.OK)]
    public async Task An_answer_about_the_request_itself_is_never_asked_again(HttpStatusCode status)
    {
        var sent = new List<int>();
        var answers = new Queue<HttpResponseMessage>(new[] { new HttpResponseMessage(status) });

        using var result = await M365UsageReportSource.GetWithRetryAsync(Answers(answers, sent), CancellationToken.None,
            delay: (_, _) => throw new InvalidOperationException("no wait is expected"));

        Assert.Equal(status, result.StatusCode);
        Assert.Single(sent);
        Assert.False(M365UsageReportSource.IsTransient(status));
    }

    [Fact]
    public async Task A_cancelled_run_stops_asking()
    {
        using var cancel = new CancellationTokenSource();
        var answers = new Queue<HttpResponseMessage>(new[] { new HttpResponseMessage(HttpStatusCode.GatewayTimeout), new HttpResponseMessage(HttpStatusCode.OK) });
        var sent = new List<int>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => M365UsageReportSource.GetWithRetryAsync(Answers(answers, sent), cancel.Token,
            delay: (_, _) => { cancel.Cancel(); return Task.CompletedTask; }));
        Assert.Single(sent);
    }
}
