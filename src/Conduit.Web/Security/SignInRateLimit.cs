using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Conduit.Web.Security;

/// <summary>
/// SIGN-IN-LIMIT-SCOPE-01 (2027-01-01): which requests the sign-in bucket ("auth", ten a minute for an address) is
/// for, and what a refused request is told. The bucket is carried by every Razor page; the page every Blazor address
/// falls back to is one of them and signs nobody in, so it is not counted against sign-in.
/// </summary>
public static class SignInRateLimit
{
    /// <summary>The Razor page that hosts the Blazor application.</summary>
    public const string HostPage = "/_Host";

    /// <summary>True when the request resolved to the Blazor host page (and so is a page load, not a sign-in).</summary>
    public static bool IsHostPage(HttpContext context) =>
        IsHostPage(context.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>()?.ViewEnginePath);

    /// <summary>The same question for a Razor page's path; anything else (sign-in, sign-out, a controller) is not the host page.</summary>
    public static bool IsHostPage(string? viewEnginePath) =>
        string.Equals(viewEnginePath, HostPage, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a browser asked for a page: it is answered in words, a program in JSON.</summary>
    public static bool WantsAPage(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        && request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);

    /// <summary>What a person sees when a limit refuses a page. Plain HTML with no style or script of its own: the browser's own black on white.</summary>
    public const string TooManyRequestsPage =
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
        + "<title>Too many requests - Conduit</title></head>"
        + "<body>"
        + "<h1>Too many requests</h1>"
        + "<p>This address sent more requests than Conduit accepts in a minute. Nothing was lost.</p>"
        + "<p>Wait a minute, then <a href=\"\">load this page again</a>.</p>"
        + "</body></html>";
}
