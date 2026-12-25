using System.Text.Json;
using System.Text.Json.Serialization;

namespace Conduit.Connectors.SqlDiscovery;

/// <summary>
/// SQL-HOST-SCANNED-01 (security review 2026-12-25): where this job server keeps the record of SQL servers its own
/// scan reached. Implemented by the job server over its settings table; the scan writes, the change executors read.
/// </summary>
public interface ISqlScannedHostStore
{
    Task<string?> ReadAsync();
    Task WriteAsync(string value);
}

/// <summary>
/// SQL-HOST-SCANNED-01: the SQL servers this job server's own scan reached, by the names it sent IdentityCenter for
/// them, each with the scan connection that reached it. A change to a SQL server, or a stop of its service, is
/// carried out only on a host named here: IdentityCenter chooses the server, but it cannot point the job server at
/// a machine this job server never scanned. A host not reached for <see cref="KeptFor"/> drops off.
/// </summary>
public static class SqlScannedHosts
{
    public const string Key = "SqlDiscovery.ScannedHosts";
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    public sealed record Entry(
        [property: JsonPropertyName("host")] string Host,
        [property: JsonPropertyName("tenantId")] Guid TenantId,
        [property: JsonPropertyName("lastScannedUtc")] DateTime LastScannedUtc);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>A host name as compared: trimmed, without a trailing dot, case ignored by the callers.</summary>
    public static string Normalise(string? host) => (host ?? string.Empty).Trim().TrimEnd('.');

    public static IReadOnlyList<Entry> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return Array.Empty<Entry>();
        try { return JsonSerializer.Deserialize<List<Entry>>(stored, Json)?.Where(e => Normalise(e.Host).Length > 0).ToList() ?? (IReadOnlyList<Entry>)Array.Empty<Entry>(); }
        catch (JsonException) { return Array.Empty<Entry>(); }
    }

    /// <summary>
    /// The record after a scan of <paramref name="tenantId"/>: the names it reached now, stamped now; what it reached
    /// before and every other connection's entries kept, unless not reached for <see cref="KeptFor"/>.
    /// </summary>
    public static string Merge(string? stored, Guid tenantId, IEnumerable<string> reachedNow, DateTime nowUtc)
    {
        var entries = Parse(stored)
            .Where(e => nowUtc - e.LastScannedUtc <= KeptFor)
            .ToDictionary(e => (Normalise(e.Host).ToUpperInvariant(), e.TenantId));
        foreach (var host in reachedNow.Select(Normalise).Where(h => h.Length > 0))
            entries[(host.ToUpperInvariant(), tenantId)] = new Entry(host, tenantId, nowUtc);
        return JsonSerializer.Serialize(entries.Values.OrderBy(e => e.Host, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.TenantId).ToList());
    }

    /// <summary>
    /// Why the job server does not act on <paramref name="serverName"/>, or null when its scan reached it: through
    /// <paramref name="tenantId"/> when one is given, through any scan connection when none is.
    /// </summary>
    public static string? WhyNotScanned(string? serverName, Guid? tenantId, IReadOnlyList<Entry> entries, DateTime nowUtc)
    {
        var host = Normalise(serverName);
        var reached = entries.Any(e => nowUtc - e.LastScannedUtc <= KeptFor
            && string.Equals(Normalise(e.Host), host, StringComparison.OrdinalIgnoreCase)
            && (tenantId is null || e.TenantId == tenantId.Value));
        return reached ? null : string.Concat(
            "this job server's SQL discovery has not reached '", host, "'",
            tenantId is null ? string.Empty : " through this connection",
            " in the last ", ((int)KeptFor.TotalDays).ToString(System.Globalization.CultureInfo.InvariantCulture),
            " days, so it does not act on it. Run the SQL discovery sync, then try again.");
    }
}
