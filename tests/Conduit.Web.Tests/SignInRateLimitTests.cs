using System.Runtime.CompilerServices;
using Conduit.Web.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SIGN-IN-LIMIT-SCOPE-01 (2027-01-01): opening the job server's pages one after another answered the eleventh with
/// {"error":"rate_limited"}. The sign-in bucket (ten a minute for an address) is carried by every Razor page, and the
/// page all Blazor addresses fall back to is one. That page is not counted against sign-in; sign-in and sign-out are.
/// </summary>
public class SignInRateLimitTests
{
    [Theory]
    [InlineData("/_Host", true)]
    [InlineData("/_host", true)]
    [InlineData("/Login", false)]
    [InlineData("/Logout", false)]
    [InlineData("/Error", false)]
    [InlineData(null, false)]      // a controller (the SSO challenge) has no page: it stays in the bucket
    public void Only_the_page_that_hosts_the_application_is_left_out_of_the_sign_in_bucket(string? page, bool left)
        => Assert.Equal(left, SignInRateLimit.IsHostPage(page));

    [Theory]
    [InlineData("GET", "text/html,application/xhtml+xml", true)]
    [InlineData("GET", "application/json", false)]
    [InlineData("POST", "text/html", false)]
    [InlineData("GET", "", false)]
    public void A_refused_browser_is_answered_with_a_page_and_a_program_with_json(string method, string accept, bool page)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Headers.Accept = accept;
        Assert.Equal(page, SignInRateLimit.WantsAPage(context.Request));
    }

    [Fact]
    public void The_refusal_page_says_what_happened_and_what_to_do()
    {
        Assert.Contains("Too many requests", SignInRateLimit.TooManyRequestsPage);
        Assert.Contains("load this page again", SignInRateLimit.TooManyRequestsPage);
        Assert.DoesNotContain("style=", SignInRateLimit.TooManyRequestsPage);
        Assert.DoesNotContain("<script", SignInRateLimit.TooManyRequestsPage);
    }

    [Fact]
    public void The_sign_in_bucket_asks_before_it_counts_and_sign_in_stays_in_it()
    {
        var program = File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "../..", "src/Conduit.Web/Program.cs")));
        var policy = program[program.IndexOf("opts.AddPolicy(\"auth\"", StringComparison.Ordinal)..program.IndexOf("opts.AddPolicy(\"scim\"", StringComparison.Ordinal)];
        Assert.Contains("SignInRateLimit.IsHostPage(httpContext)", policy);
        Assert.Contains("PermitLimit = 10", policy);                                   // the bucket itself is unchanged
        Assert.Contains("app.MapRazorPages().RequireRateLimiting(\"auth\");", program); // sign-in and sign-out still carry it
    }

    private static string ThisFile([CallerFilePath] string file = "") => file;
}
