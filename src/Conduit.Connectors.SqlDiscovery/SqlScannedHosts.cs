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

    /// <param name="FiledUnder">
    /// SQL-SCAN-FILED-UNDER-01: the connection name the scan filed this server's facts under in IdentityCenter when
    /// that is not the scan's own: a domain server's facts enrich the directory's record of the computer, so
    /// IdentityCenter names the directory connection when it asks for a change. Null when filed under the scan's own.
    /// </param>
    public sealed record Entry(
        [property: JsonPropertyName("host")] string Host,
        [property: JsonPropertyName("tenantId")] Guid TenantId,
        [property: JsonPropertyName("lastScannedUtc")] DateTime LastScannedUtc,
        [property: JsonPropertyName("filedUnder")] string? FiledUnder = null);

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
    public static string Merge(string? stored, Guid tenantId, IEnumerable<string> reachedNow, DateTime nowUtc) =>
        Merge(stored, tenantId, reachedNow.Select(h => (h, (string?)null)), nowUtc);

    /// <summary>As <see cref="Merge(string?, Guid, IEnumerable{string}, DateTime)"/>, each name with the connection its facts were filed under.</summary>
    public static string Merge(string? stored, Guid tenantId, IEnumerable<(string Host, string? FiledUnder)> reachedNow, DateTime nowUtc)
    {
        var entries = Parse(stored)
            .Where(e => nowUtc - e.LastScannedUtc <= KeptFor)
            .ToDictionary(e => (Normalise(e.Host).ToUpperInvariant(), e.TenantId));
        foreach (var (raw, filedUnder) in reachedNow)
        {
            var host = Normalise(raw);
            if (host.Length == 0) continue;
            entries[(host.ToUpperInvariant(), tenantId)] = new Entry(host, tenantId, nowUtc, string.IsNullOrWhiteSpace(filedUnder) ? null : filedUnder.Trim());
        }
        return JsonSerializer.Serialize(entries.Values.OrderBy(e => e.Host, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.TenantId).ToList());
    }

    /// <summary>
    /// SQL-SCAN-FILED-UNDER-01: the scan connection whose credential carries a change to <paramref name="serverName"/>
    /// that IdentityCenter asked for under <paramref name="namedConnection"/> (which resolved to
    /// <paramref name="namedTenantId"/>): the named connection when its own scan reached the server; otherwise the scan
    /// that reached it and filed its facts under that name, the latest one if several did. Null when neither: the job
    /// server does not act. IdentityCenter still cannot reach a server no scan of this job server reached.
    /// </summary>
    public static Guid? ScanConnectionFor(string? serverName, string? namedConnection, Guid namedTenantId, IReadOnlyList<Entry> entries, DateTime nowUtc)
    {
        if (WhyNotScanned(serverName, namedTenantId, entries, nowUtc) is null) return namedTenantId;
        var host = Normalise(serverName);
        var name = (namedConnection ?? string.Empty).Trim();
        if (host.Length == 0 || name.Length == 0) return null;
        return entries
            .Where(e => nowUtc - e.LastScannedUtc <= KeptFor
                && string.Equals(Normalise(e.Host), host, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.FiledUnder, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.LastScannedUtc)
            .Select(e => (Guid?)e.TenantId)
            .FirstOrDefault();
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
