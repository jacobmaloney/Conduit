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

    /// <summary>SQL-MAY-CHANGE-01: what the scan account may change; null when the server did not say.</summary>
    public ScanMayChange? MayChange { get; init; }
}

/// <summary>
/// SQL-MAY-CHANGE-01 (walk 2026-12-26): what the job server's account may change on this server, read by the scan,
/// so IdentityCenter offers only what the server will do. A null answer means the server did not say.
/// </summary>
internal sealed record ScanMayChange(bool? Logins, IReadOnlyList<string>? ServerRoles, IReadOnlyList<DatabaseMayChange> Databases);

/// <summary>What the account may change in one database it opened.</summary>
internal sealed record DatabaseMayChange(string Name, bool? Users, bool? Roles);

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

    /// <summary>
    /// SQL-MAY-CHANGE-01: the fixed server roles whose members the account may change. Seen on the lab (rolled-back
    /// probe, 2026-12-26): a member of securityadmin was refused on every fixed role but its own, so the rule is the
    /// server's: a member of the role, or a sysadmin for all of them. Null when the server did not say.
    /// </summary>
    internal static IReadOnlyList<string>? ChangeableServerRoles(bool? isSysadmin, IReadOnlyList<(string Role, bool? Member)> fixedRoles)
    {
        if (isSysadmin == true) return fixedRoles.Select(r => r.Role).ToList();
        if (isSysadmin is null || fixedRoles.Count == 0 || fixedRoles.All(r => r.Member is null)) return null;
        return fixedRoles.Where(r => r.Member == true).Select(r => r.Role).ToList();
    }

    /// <summary>
    /// SQL-MAY-CHANGE-01: what the account may change in one database. Users need ALTER ANY USER. A fixed database
    /// role's members need db_owner (or a sysadmin, who is the owner): on the lab a db_securityadmin was refused on
    /// every fixed role, db_datareader included.
    /// </summary>
    internal static DatabaseMayChange InDatabase(string name, bool? isSysadmin, bool? alterAnyUser, bool? isOwner) =>
        new(name, isSysadmin == true ? true : alterAnyUser, isSysadmin == true ? true : isOwner);

    private static object? MayChangeJsonObject(ScanMayChange? m) => m is null ? null : new
    {
        logins = m.Logins,
        serverRoles = m.ServerRoles,
        databases = m.Databases.Select(d => new { name = d.Name, users = d.Users, roles = d.Roles }).ToList()
    };

    internal static object VisibilityJsonObject(ScanVisibility v) => new
    {
        mayChange = MayChangeJsonObject(v.MayChange),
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
