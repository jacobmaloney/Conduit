using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// The pieces every Graph reader in this connector shares: recognising a permission refusal, running a first call
/// that may be refused, and setting an attribute only when it has a value. GRAPH-READ-SHARED-01: each reader carried
/// its own copy of these until the Intune readers would have made it five.
/// </summary>
internal static class GraphRead
{
    /// <summary>True when Graph refused the call for lack of permission (the app registration lacks a scope).</summary>
    public static bool IsForbidden(Microsoft.Graph.Models.ODataErrors.ODataError ex)
    {
        if (ex.ResponseStatusCode == 403) return true;
        var code = ex.Error?.Code;
        return string.Equals(code, "Authorization_RequestDenied", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "Forbidden", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Graph's error code when the data needs a Microsoft Entra ID P1 or P2 licence the tenant does not have
    /// (sign-in logs, sign-in activity, MFA registration details). It arrives as a 403 like a missing permission,
    /// so without this check the run would tell the admin to grant a permission that is already granted.
    /// </summary>
    public const string PremiumLicenseMissingCode = "Authentication_RequestFromNonPremiumTenantOrB2CTenant";

    /// <summary>True when Graph refused the call because the tenant lacks the Entra ID P1/P2 licence it needs.</summary>
    public static bool IsPremiumLicenseMissing(Microsoft.Graph.Models.ODataErrors.ODataError ex) =>
        string.Equals(ex.Error?.Code, PremiumLicenseMissingCode, StringComparison.OrdinalIgnoreCase)
        // GRAPH-COLLECTION-01, first live run: PIM answers 400 AadPremiumLicenseRequired for the same cause.
        || string.Equals(ex.Error?.Code, "AadPremiumLicenseRequired", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why Graph refused a read, in words an admin can act on: the missing licence when that is the cause,
    /// otherwise the permission to grant. ENTRA-SYNC-FIDELITY-01.
    /// </summary>
    /// <remarks>
    /// A plain 403 cannot say whether the permission or a licence is missing. When the data is known to need
    /// <paramref name="licence"/>, both are named: risky users went on saying "lacks scope" on a tenant where the
    /// scope was granted and the Entra ID P2 licence was what was missing.
    /// </remarks>
    public static string RefusalReason(Microsoft.Graph.Models.ODataErrors.ODataError ex, string scope, string? licence = null) =>
        IsPremiumLicenseMissing(ex)
            ? "the tenant has no Microsoft Entra ID P1 or P2 licence, which Microsoft requires for this data"
            : licence is not null
                ? $"Graph refused it: the tenant may lack {licence}, or the app registration lacks Graph scope {scope}"
                : $"the app registration lacks Graph scope {scope}";

    /// <summary>Sets <paramref name="key"/> only when the value is present: null and empty strings are left out.</summary>
    public static void Set(Dictionary<string, object?> dict, string key, object? value)
    {
        if (value is null) return;
        if (value is string s && string.IsNullOrEmpty(s)) return;
        dict[key] = value;
    }

    /// <summary>
    /// Runs a Graph call and hands its result to <paramref name="assign"/>. Returns false when Graph refused it for
    /// lack of <paramref name="scope"/>, after a warning that names the class and the scope to grant; any other
    /// error propagates. With <paramref name="required"/> the refusal throws instead, so a run whose whole read was
    /// refused fails visibly rather than ending green and empty.
    /// </summary>
    public static async Task<bool> TryAsync<T>(
        ILogger logger, string objectClass, string what, string scope,
        Func<Task<T?>> fetch, Action<T?> assign, bool required = false, string? licence = null) where T : class
    {
        try
        {
            assign(await fetch());
            return true;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (IsForbidden(ex))
        {
            var reason = RefusalReason(ex, scope, licence);
            if (required)
                throw new InvalidOperationException(
                    $"EntraID {objectClass} read failed: {reason} (403 on {what}). " +
                    (IsPremiumLicenseMissing(ex) ? "Add the licence, then re-run." : $"Grant {scope} (application) and admin-consent it, then re-run."), ex);
            logger.LogWarning(
                "EntraID: skipping {ObjectClass} ({What}): {Reason} (403, Graph code {Code})",
                objectClass, what, reason, ex.Error?.Code);
            await SkipToRunLogAsync(objectClass, reason);
            return false;
        }
    }

    /// <summary>
    /// Puts a skipped class in the run's own log, so the Sync History page says why a class read nothing instead
    /// of showing a plain zero. Before ENTRA-SYNC-FIDELITY-01 the reason went only to the service log.
    /// </summary>
    public static Task SkipToRunLogAsync(string objectClass, string reason) =>
        Conduit.Sync.Orchestration.SourceRunLogContext.LogAsync(
            "Warning", $"EntraID: {objectClass} was not read: {reason}.");

    /// <summary>
    /// A GET of any Graph URL as JSON, through the client's own pipeline (its token, throttling and retry). A Graph
    /// error arrives as an <see cref="Microsoft.Graph.Models.ODataErrors.ODataError"/>, so <see cref="IsForbidden"/>
    /// and <see cref="RefusalReason"/> apply. Shared by the Graph collection reader and the licence reader
    /// (LICENSE-RENEWALS-01).
    /// </summary>
    public static async Task<System.Text.Json.JsonDocument?> GetJsonAsync(
        Microsoft.Graph.GraphServiceClient client, string url, System.Threading.CancellationToken cancellationToken)
    {
        var request = new Microsoft.Kiota.Abstractions.RequestInformation
        {
            HttpMethod = Microsoft.Kiota.Abstractions.Method.GET,
            URI = new Uri(url)
        };
        request.Headers.Add("Accept", "application/json");
        var errors = new Dictionary<string, Microsoft.Kiota.Abstractions.Serialization.ParsableFactory<Microsoft.Kiota.Abstractions.Serialization.IParsable>>
        {
            ["XXX"] = Microsoft.Graph.Models.ODataErrors.ODataError.CreateFromDiscriminatorValue
        };
        await using var stream = await client.RequestAdapter.SendPrimitiveAsync<System.IO.Stream>(request, errors, cancellationToken);
        if (stream is null) return null;
        return await System.Text.Json.JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    /// <summary>A date in UTC ISO 8601: IdentityCenter's import drops an offset rather than applying it.</summary>
    public static string? Utc(DateTimeOffset? value) => value?.UtcDateTime.ToString("o");
}
