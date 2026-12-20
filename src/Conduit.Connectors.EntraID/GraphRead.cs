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
        Func<Task<T?>> fetch, Action<T?> assign, bool required = false) where T : class
    {
        try
        {
            assign(await fetch());
            return true;
        }
        catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (IsForbidden(ex))
        {
            if (required)
                throw new InvalidOperationException(
                    $"EntraID {objectClass} read failed: the app registration lacks Graph scope {scope} (403 on {what}). " +
                    $"Grant {scope} (application) and admin-consent it, then re-run.", ex);
            logger.LogWarning(
                "EntraID: skipping {ObjectClass} ({What}): app registration lacks scope {Scope} (403)",
                objectClass, what, scope);
            return false;
        }
    }

    /// <summary>A date in UTC ISO 8601: IdentityCenter's import drops an offset rather than applying it.</summary>
    public static string? Utc(DateTimeOffset? value) => value?.UtcDateTime.ToString("o");
}
