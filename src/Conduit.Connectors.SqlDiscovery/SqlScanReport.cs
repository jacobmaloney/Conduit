using System.Globalization;

namespace Conduit.Connectors.SqlDiscovery;

/// <summary>One database as a scan read it. A null is "the scan account could not read this", never zero and never "none".</summary>
internal sealed class ScannedDatabase
{
    public string Name { get; init; } = string.Empty;
    public string RecoveryModel { get; init; } = string.Empty;
    public int CompatibilityLevel { get; init; }
    public bool IsSystemDb { get; init; }
    public string State { get; init; } = string.Empty;
    /// <summary>Data and log files together, in GB.</summary>
    public double? SizeGb { get; set; }
    public DateTime? LastBackupAtUtc { get; set; }
    /// <summary>Full, Differential or Log.</summary>
    public string? LastBackupType { get; set; }
}

/// <summary>
/// SQL-SERVER-PAGE-01: what the scan account was allowed to see, so the reader of a short list can tell "there are two
/// logins" from "this account may see two logins". A null answer means the server did not say.
/// </summary>
internal sealed record ScanVisibility(
    string? ScanLogin,
    bool? IsSysadmin,
    bool? SeesEveryLogin,
    bool SizesRead,
    bool BackupsRead,
    int DatabasesOpened,
    IReadOnlyList<string> DatabasesNotOpened)
{
    /// <summary>False when the list of databases itself could not be read (SCAN-DATABASES-NOT-READ-01).</summary>
    public bool DatabasesRead { get; init; } = true;
}

/// <summary>
/// SQL-SERVER-PAGE-01. Seen on a server scanned as the machine account with only VIEW SERVER STATE: every database was
/// reported as 0 GB (the file catalog showed that account no rows and the missing sum was written as zero), two of
/// thirteen logins were listed as if they were all of them, and no backup was read. The parts of a scan report that can
/// be held by a test without a server.
/// </summary>
internal static class SqlScanReport
{
    /// <summary>The longest list of unopened databases a report carries.</summary>
    internal const int MaxNotOpenedNames = 100;

    internal static double? SizeGbFromKb(long? kilobytes) =>
        kilobytes is > 0 ? Math.Round(kilobytes.Value / 1048576.0, 3) : null;

    /// <summary>msdb's one-letter backup kind as a word; null for a kind that is not a database or log backup.</summary>
    internal static string? BackupTypeWord(string? code) => code?.Trim().ToUpperInvariant() switch
    {
        "D" => "Full",
        "I" => "Differential",
        "L" => "Log",
        _ => null
    };

    /// <summary>Fills a size only where the file catalog gave none, from the server's own size counters (KB, data and log together).</summary>
    internal static void FillMissingSizes(IEnumerable<ScannedDatabase> databases, IReadOnlyDictionary<string, long> counterKilobytes)
    {
        foreach (var db in databases)
        {
            if (db.SizeGb is not null) continue;
            if (counterKilobytes.TryGetValue(db.Name, out var kb)) db.SizeGb = SizeGbFromKb(kb);
        }
    }

    internal static void FillBackups(IEnumerable<ScannedDatabase> databases, IReadOnlyDictionary<string, (DateTime AtUtc, string? Type)> lastBackups)
    {
        foreach (var db in databases)
        {
            if (!lastBackups.TryGetValue(db.Name, out var last)) continue;
            db.LastBackupAtUtc = last.AtUtc;
            db.LastBackupType = last.Type;
        }
    }

    internal static string DatabasesJson(IEnumerable<ScannedDatabase> databases) =>
        System.Text.Json.JsonSerializer.Serialize(databases.Select(db => new
        {
            name = db.Name,
            sizeGb = db.SizeGb,
            recoveryModel = db.RecoveryModel,
            compatibilityLevel = db.CompatibilityLevel,
            isSystemDb = db.IsSystemDb,
            state = db.State,
            lastBackupAt = db.LastBackupAtUtc?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            lastBackupType = db.LastBackupType
        }));

    internal static object VisibilityJsonObject(ScanVisibility v) => new
    {
        scanLogin = v.ScanLogin,
        databasesRead = v.DatabasesRead,
        isSysadmin = v.IsSysadmin,
        seesEveryLogin = v.SeesEveryLogin,
        sizesRead = v.SizesRead,
        backupsRead = v.BackupsRead,
        databasesOpened = v.DatabasesOpened,
        databasesNotOpened = v.DatabasesNotOpened.Take(MaxNotOpenedNames).ToList(),
        databasesNotOpenedCount = v.DatabasesNotOpened.Count
    };
}
