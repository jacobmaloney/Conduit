using System.Text.Json;
using Conduit.Sync.Security;
using Microsoft.Graph.Models.ODataErrors;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// ENTRA-ATTRIBUTES-01: reads ONE Microsoft Entra object from Microsoft Graph with every property the connection's
/// own credential can read. Read-only: one GET, and on a refused property name one more GET for the default set.
/// The two addresses are built by the job server from the object's class and id (never taken from a request): the
/// one that names every property, and the plain one used when Graph refuses a name.
/// </summary>
public static class EntraObjectReader
{
    /// <summary>What a read gave: the object as Graph returned it, whether it is less than everything, or why there is none.</summary>
    public sealed record Result(JsonElement? Object, bool Incomplete, string? Failure);

    /// <summary>Null when the connection has no Entra credential on this job server.</summary>
    public static async Task<Result?> ReadAsync(CredentialProtector protector, Guid tenantId, string url, string? plainUrl, CancellationToken ct)
    {
        if (!IsGraphObjectAddress(url) || (plainUrl is not null && !IsGraphObjectAddress(plainUrl)))
            return new Result(null, false, "this kind of object is not read this way.");
        var client = await EntraGraph.TryCreateClientAsync(protector, tenantId);
        if (client is null) return null;

        var incomplete = false;
        JsonDocument? document;
        try
        {
            document = await GraphRead.GetJsonAsync(client, url, ct);
        }
        catch (ODataError ex) when (ex.ResponseStatusCode == 400 && plainUrl is not null)
        {
            // Graph refused one of the named properties (a tenant or cloud that does not have it). Ask again for the
            // default set and say the answer is not everything, rather than show nothing.
            try { document = await GraphRead.GetJsonAsync(client, plainUrl, ct); }
            catch (ODataError again) { return new Result(null, false, FailureOf(again)); }
            incomplete = true;
        }
        catch (ODataError ex)
        {
            return new Result(null, false, FailureOf(ex));
        }
        if (document is null) return new Result(null, false, "Microsoft Entra gave no answer for the object.");
        using (document)
            return new Result(document.RootElement.Clone(), incomplete, null);
    }

    /// <summary>Only a v1.0 address of Microsoft Graph is ever read, whatever the caller built.</summary>
    private static bool IsGraphObjectAddress(string? url) =>
        url is not null && url.StartsWith("https://graph.microsoft.com/v1.0/", StringComparison.Ordinal);

    /// <summary>A refusal in plain words. Graph's own message is not passed on: it can name the tenant.</summary>
    private static string FailureOf(ODataError ex) =>
        ex.ResponseStatusCode == 404 ? "Microsoft Entra holds no such object. It may have been deleted since the last sync."
        : GraphRead.IsForbidden(ex) ? "this job server's Entra credential may not read this kind of object."
        : ex.ResponseStatusCode == 429 ? "Microsoft Entra is limiting requests right now. Try again in a minute."
        : "Microsoft Entra refused the read.";
}
