using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Conduit.Connectors.SqlDiscovery;

/// <summary>One TCP endpoint candidate on a scan target (named instance OR port).</summary>
internal sealed class SqlEndpoint
{
    public string? Instance { get; init; }
    public int? Port { get; init; }

    public string ToDataSource(string host)
    {
        var ds = host;
        if (!string.IsNullOrEmpty(Instance)) ds = string.Concat(ds, "\\", Instance);
        if (Port is { } p) ds = string.Concat(ds, ",", p.ToString(CultureInfo.InvariantCulture));
        return ds;
    }
}

internal enum ScanStatus { Success, AuthFailed, Unreachable, Timeout, Failed }

/// <summary>License-relevant facts read from one live SQL Server instance.</summary>
internal sealed class SqlServerFacts
{
    public string? MachineName { get; init; }
    public string InstanceName { get; init; } = "MSSQLSERVER";
    public string EditionRaw { get; init; } = string.Empty;
    public string Edition { get; init; } = string.Empty;
    public string ProductVersion { get; init; } = string.Empty;
    public string OperatingSystem { get; init; } = string.Empty;
    public int? CpuCount { get; init; }
    public int? MemoryGb { get; init; }
    public int? TcpPort { get; init; }
    /// <summary>sys.dm_os_sys_info.virtual_machine_type_desc: "NONE" (physical) | "HYPERVISOR" | null (old server).</summary>
    public string? VirtualMachineType { get; init; }
    /// <summary>Physical socket count (sys.dm_os_sys_info.socket_count), when the server exposes it.</summary>
    public int? SocketCount { get; init; }
    /// <summary>Physical cores per socket (sys.dm_os_sys_info.cores_per_socket).</summary>
    public int? CoresPerSocket { get; init; }
    /// <summary>
    /// PHYSICAL cores = socket_count * cores_per_socket. This — not CpuCount (logical, inflated
    /// by hyperthreading) — is what SQL Server core licensing counts. Null when the topology
    /// columns are unavailable (pre-2016-SP2 / 2017).
    /// </summary>
    public int? PhysicalCores { get; init; }
    /// <summary>Average SQL process CPU % from the scheduler-monitor ring buffer (recent ~4h). Null if unavailable.</summary>
    public int? CpuAvgPercent { get; init; }
    /// <summary>Peak SQL process CPU % from the ring buffer — feeds utilization-based right-sizing.</summary>
    public int? CpuPeakPercent { get; init; }
    /// <summary>Minutes of per-minute CPU samples behind the avg/peak (the ring buffer window).</summary>
    public int? CpuSampleMinutes { get; init; }
    /// <summary>Most recent user read/write across user DBs (UTC), from sys.dm_db_index_usage_stats. Null if unavailable. Feeds idle detection.</summary>
    public DateTime? LastUserActivityUtc { get; init; }
    /// <summary>User sessions open at scan time (sys.dm_exec_sessions is_user_process=1). Null if unavailable.</summary>
    public int? ActiveUserSessions { get; init; }
    /// <summary>Null when the list of databases could not be read: a list that was not read is not an empty list.</summary>
    public string? DatabasesJson { get; init; }
    public bool DatabasesRead { get; init; }
    public int DatabaseCount { get; init; }
    /// <summary>Null when login collection is disabled or the query failed.</summary>
    public string? LoginsJson { get; init; }
    public int LoginCount { get; init; }
    /// <summary>
    /// Deeper governance signal (bounded): server role memberships, per-DB role
    /// memberships, orphaned users, guest-enabled DBs, and the sysadmin/db_owner
    /// roster. Null when collection is disabled or every query failed.
    /// </summary>
    public string? PrincipalsJson { get; init; }
}

internal sealed class ScanOutcome
{
    public ScanStatus Status { get; init; }
    public string Message { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public SqlServerFacts? Facts { get; init; }
    /// <summary>The endpoint that produced this outcome (the successful one, or the last tried).</summary>
    public SqlEndpoint? Endpoint { get; init; }
}

/// <summary>
/// Connects to a single SQL Server instance and reads SERVERPROPERTY /
/// sys.dm_os_sys_info / sys.databases facts. The connection string is built
/// ONLY via SqlConnectionStringBuilder — discovered hostnames and instance
/// names are untrusted input and are never concatenated into a string.
/// Every failure is classified into a finding (AuthFailed / Unreachable /
/// Timeout / Failed); this type never throws except on cancellation.
/// </summary>
internal static class SqlServerScanner
{
    public static async Task<ScanOutcome> ScanAsync(
        string host,
        IReadOnlyList<SqlEndpoint> endpoints,
        SqlDiscoveryConfig config,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        ScanOutcome? last = null;

        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = await ScanEndpointAsync(host, endpoint, config, cancellationToken);
            if (attempt.Status == ScanStatus.Success)
                return attempt;
            last = attempt;
            // Auth failures will not improve on another endpoint of the same host
            // with the same credential — stop probing instead of locking out.
            if (attempt.Status == ScanStatus.AuthFailed)
                break;
        }

        sw.Stop();
        return last ?? new ScanOutcome
        {
            Status = ScanStatus.Failed,
            Message = "No endpoint candidates to scan.",
            DurationMs = sw.ElapsedMilliseconds
        };
    }

    private static async Task<ScanOutcome> ScanEndpointAsync(
        string host,
        SqlEndpoint endpoint,
        SqlDiscoveryConfig config,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        // Fast TCP pre-probe for port-addressed endpoints (explicit port, or the
        // default instance's 1433). A dead host otherwise costs ~40s while
        // SqlClient walks its TCP→Named Pipes phases regardless of ConnectTimeout
        // — at 1,000 servers that is the difference between a 5-minute and a
        // 40-minute sweep. Named-instance endpoints skip the probe (their port
        // comes from the Browser service at connect time).
        if (string.IsNullOrEmpty(endpoint.Instance))
        {
            var probePort = endpoint.Port ?? 1433;
            var probeError = await ProbeTcpAsync(host, probePort, config.ConnectTimeoutSeconds, cancellationToken);
            if (probeError is not null)
            {
                sw.Stop();
                return new ScanOutcome
                {
                    Status = ScanStatus.Unreachable,
                    Message = $"TCP {probePort} unreachable: {probeError}",
                    DurationMs = sw.ElapsedMilliseconds,
                    Endpoint = endpoint
                };
            }
        }

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = endpoint.ToDataSource(host),
            InitialCatalog = "master",
            ConnectTimeout = config.ConnectTimeoutSeconds,
            TrustServerCertificate = config.TrustServerCertificate,
            // A 1,000-server sweep must not retain a connection pool per host.
            Pooling = false,
            ApplicationName = "Conduit SQL Discovery"
        };
        if (string.Equals(config.AuthType, "WindowsAuth", StringComparison.OrdinalIgnoreCase))
        {
            builder.IntegratedSecurity = true;
            // No password on the wire (Kerberos/NTLM); Optional keeps older
            // lab servers scannable. Servers that enforce encryption still get it.
            builder.Encrypt = SqlConnectionEncryptOption.Optional;
        }
        else
        {
            // SqlAuth sends the scan credential to a DISCOVERED (untrusted) host
            // — TLS is mandatory so a rogue endpoint cannot harvest it in cleartext.
            builder.Encrypt = SqlConnectionEncryptOption.Mandatory;
            builder.UserID = config.SqlUsername ?? string.Empty;
            builder.Password = config.SqlPassword ?? string.Empty;
        }

        try
        {
            await using var conn = new SqlConnection(builder.ConnectionString);
            await conn.OpenAsync(cancellationToken);

            var facts = await ReadFactsAsync(conn, endpoint, config.CollectLogins, cancellationToken);
            sw.Stop();
            return new ScanOutcome
            {
                Status = ScanStatus.Success,
                Message = $"{facts.Edition} {facts.ProductVersion}, {(facts.CpuCount?.ToString(CultureInfo.InvariantCulture) ?? "?")} cores, {(facts.MemoryGb?.ToString(CultureInfo.InvariantCulture) ?? "?")} GB, {(facts.DatabasesRead ? string.Concat(facts.DatabaseCount.ToString(CultureInfo.InvariantCulture), " database(s)") : "the list of databases was NOT read")}",
                DurationMs = sw.ElapsedMilliseconds,
                Facts = facts,
                Endpoint = endpoint
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException ex)
        {
            sw.Stop();
            return new ScanOutcome
            {
                Status = Classify(ex),
                Message = FirstLine(ex.Message),
                DurationMs = sw.ElapsedMilliseconds,
                Endpoint = endpoint
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScanOutcome
            {
                Status = ScanStatus.Failed,
                Message = FirstLine(ex.Message),
                DurationMs = sw.ElapsedMilliseconds,
                Endpoint = endpoint
            };
        }
    }

    /// <summary>Returns null when the TCP port answers within the timeout, else a short reason.</summary>
    private static async Task<string?> ProbeTcpAsync(string host, int port, int timeoutSeconds, CancellationToken ct)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await client.ConnectAsync(host, port, timeoutCts.Token);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return $"no answer within {timeoutSeconds}s";
        }
        catch (Exception ex)
        {
            return FirstLine(ex.Message);
        }
    }

    private static ScanStatus Classify(SqlException ex)
    {
        // 18456/18452/18470: login failed / not associated / account disabled.
        foreach (SqlError err in ex.Errors)
        {
            if (err.Number is 18456 or 18452 or 18470 or 4060)
                return ScanStatus.AuthFailed;
        }
        // -2 is the client-side timeout sentinel.
        if (ex.Number == -2) return ScanStatus.Timeout;
        // 0/53/26/40/10060/10061: network-path / instance-not-found family.
        return ScanStatus.Unreachable;
    }

    private static string FirstLine(string message)
    {
        var idx = message.IndexOf('\n');
        var line = idx >= 0 ? message[..idx] : message;
        return line.Trim();
    }

    private static async Task<SqlServerFacts> ReadFactsAsync(SqlConnection conn, SqlEndpoint endpoint, bool collectLogins, CancellationToken ct)
    {
        string? machineName = null, instanceName = null, editionRaw = null, productVersion = null, versionBanner = null;

        const string serverPropsSql = @"
SELECT CONVERT(nvarchar(128), SERVERPROPERTY('MachineName'))     AS MachineName,
       CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName'))    AS InstanceName,
       CONVERT(nvarchar(128), SERVERPROPERTY('Edition'))         AS Edition,
       CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion'))  AS ProductVersion,
       @@VERSION                                                 AS VersionBanner;";
        await using (var cmd = new SqlCommand(serverPropsSql, conn))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                machineName = reader.IsDBNull(0) ? null : reader.GetString(0);
                instanceName = reader.IsDBNull(1) ? null : reader.GetString(1);
                editionRaw = reader.IsDBNull(2) ? null : reader.GetString(2);
                productVersion = reader.IsDBNull(3) ? null : reader.GetString(3);
                versionBanner = reader.IsDBNull(4) ? null : reader.GetString(4);
            }
        }

        int? cpuCount = null, memoryGb = null;
        try
        {
            const string sysInfoSql =
                "SELECT cpu_count, physical_memory_kb FROM sys.dm_os_sys_info;";
            await using var cmd = new SqlCommand(sysInfoSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                cpuCount = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                if (!reader.IsDBNull(1))
                    memoryGb = (int)Math.Max(1, Math.Round(reader.GetInt64(1) / 1048576.0));
            }
        }
        catch (SqlException)
        {
            // Pre-2012 servers expose physical_memory_in_bytes instead.
            try
            {
                const string legacySql =
                    "SELECT cpu_count, physical_memory_in_bytes FROM sys.dm_os_sys_info;";
                await using var cmd = new SqlCommand(legacySql, conn);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    cpuCount = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                    if (!reader.IsDBNull(1))
                        memoryGb = (int)Math.Max(1, Math.Round(reader.GetInt64(1) / 1073741824.0));
                }
            }
            catch (SqlException) { /* findings without sizing are still findings */ }
        }

        int? tcpPort = endpoint.Port;
        try
        {
            const string portSql =
                "SELECT TOP 1 local_tcp_port FROM sys.dm_exec_connections WHERE session_id = @@SPID;";
            await using var cmd = new SqlCommand(portSql, conn);
            var result = await cmd.ExecuteScalarAsync(ct);
            if (result is int p && p > 0) tcpPort = p;
        }
        catch (SqlException) { /* keep the configured/default port */ }

        // Virtualization + PHYSICAL topology. cpu_count above is LOGICAL processors (inflated
        // by hyperthreading); SQL core licensing counts PHYSICAL cores = socket_count *
        // cores_per_socket. virtual_machine_type_desc tells us definitively whether this is a
        // VM (so the reported cores are vCPUs) or bare metal. socket/core columns are
        // 2016-SP2/2017+, so try them first and degrade to just the VM type on older servers.
        string? vmType = null;
        int? socketCount = null, coresPerSocket = null, physicalCores = null;
        try
        {
            const string topoSql =
                "SELECT virtual_machine_type_desc, socket_count, cores_per_socket FROM sys.dm_os_sys_info;";
            await using var cmd = new SqlCommand(topoSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                vmType = reader.IsDBNull(0) ? null : reader.GetString(0);
                socketCount = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                coresPerSocket = reader.IsDBNull(2) ? null : reader.GetInt32(2);
                if (socketCount is > 0 && coresPerSocket is > 0)
                    physicalCores = socketCount * coresPerSocket;
            }
        }
        catch (SqlException)
        {
            // Older server without socket/core columns — still learn if it's virtualized.
            try
            {
                const string vmOnlySql = "SELECT virtual_machine_type_desc FROM sys.dm_os_sys_info;";
                await using var cmd = new SqlCommand(vmOnlySql, conn);
                var result = await cmd.ExecuteScalarAsync(ct);
                vmType = result as string;
            }
            catch (SqlException) { /* pre-2008R2 — no virtualization signal available */ }
        }

        // Recent CPU from the scheduler-monitor ring buffer (~256 minutes of per-minute samples).
        // SQL keeps no long CPU history, so this snapshot is accumulated over scans IC-side into a
        // multi-day peak for right-sizing. SET QUOTED_IDENTIFIER ON is required for the XML .value().
        int? cpuAvg = null, cpuPeak = null, cpuSamples = null;
        try
        {
            const string cpuSql = @"
SET QUOTED_IDENTIFIER ON;
SELECT AVG(SQLProcessUtilization), MAX(SQLProcessUtilization), COUNT(*)
FROM (
  SELECT record.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]','int') AS SQLProcessUtilization
  FROM (
    SELECT CONVERT(xml, record) AS record
    FROM sys.dm_os_ring_buffers
    WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE '%<SystemHealth>%'
  ) AS x
) AS y;";
            await using var cmd = new SqlCommand(cpuSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                cpuAvg = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                cpuPeak = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                cpuSamples = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            }
        }
        catch (SqlException) { /* ring buffer unreadable — right-sizing simply skips this host */ }

        // Last user activity + open user sessions (P1.5 idle detection). last_user_* reset on
        // restart, so IC keeps the most recent value ever observed. Converted to UTC in-query so
        // the timestamp is comparable regardless of the server's local timezone. Best-effort.
        DateTime? lastActivity = null;
        int? activeSessions = null;
        try
        {
            const string actSql = @"
SELECT (SELECT DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), MAX(v))
        FROM sys.dm_db_index_usage_stats s
        CROSS APPLY (VALUES (s.last_user_seek),(s.last_user_scan),(s.last_user_lookup),(s.last_user_update)) AS x(v)
        WHERE s.database_id > 4) AS LastUserActivityUtc,
       (SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE is_user_process = 1) AS ActiveUserSessions;";
            await using var cmd = new SqlCommand(actSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                lastActivity = reader.IsDBNull(0) ? null : reader.GetDateTime(0);
                activeSessions = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            }
        }
        catch (SqlException) { /* activity DMVs unreadable — idle detection falls back to CPU/DB signals */ }

        var databases = new List<ScannedDatabase>();
        var dbCount = 0;
        // SCAN-DATABASES-NOT-READ-01: seen on the lab, a scan whose database query timed out behind other work on
        // the server reported "0 database(s)" as a success and sent an empty list, which reads as every database gone.
        var databasesRead = false;
        try
        {
            const string dbSql = @"
SELECT d.name,
       d.recovery_model_desc,
       d.compatibility_level,
       d.state_desc,
       CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END AS is_system,
       CAST(SUM(CAST(mf.size AS bigint)) * 8.0 / 1048576.0 AS float) AS size_gb
FROM sys.databases d
LEFT JOIN sys.master_files mf ON mf.database_id = d.database_id
GROUP BY d.name, d.recovery_model_desc, d.compatibility_level, d.state_desc, d.database_id
ORDER BY d.name;";
            await using var cmd = new SqlCommand(dbSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                dbCount++;
                databases.Add(new ScannedDatabase
                {
                    Name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                    // SQL-SERVER-PAGE-01: an account that may not read the file catalog gets no rows and a NULL sum.
                    // That is "not read", which the counters below may still answer; it was written as 0 GB.
                    SizeGb = reader.IsDBNull(5) ? null : Math.Round(reader.GetDouble(5), 3),
                    RecoveryModel = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    CompatibilityLevel = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                    IsSystemDb = !reader.IsDBNull(4) && Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture) == 1,
                    State = reader.IsDBNull(3) ? string.Empty : reader.GetString(3)
                });
            }
            databasesRead = true;
        }
        catch (SqlException) { databases.Clear(); dbCount = 0; /* not read: said so below, never sent as an empty list */ }

        // SQL-SERVER-PAGE-01: sizes the file catalog withheld, from the server's own counters (VIEW SERVER STATE is enough).
        if (databases.Any(d => d.SizeGb is null))
        {
            try
            {
                const string counterSql = @"
SELECT RTRIM(instance_name), SUM(CAST(cntr_value AS bigint))
FROM sys.dm_os_performance_counters
WHERE object_name LIKE '%:Databases%'
  AND counter_name IN ('Data File(s) Size (KB)', 'Log File(s) Size (KB)')
GROUP BY RTRIM(instance_name);";
                var counters = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                await using var cmd = new SqlCommand(counterSql, conn);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                        counters[reader.GetString(0)] = reader.GetInt64(1);
                SqlScanReport.FillMissingSizes(databases, counters);
            }
            catch (SqlException) { /* a size stays unread */ }
        }
        var sizesRead = databases.Count > 0 && databases.All(d => d.SizeGb is not null);

        // SQL-SERVER-PAGE-01: each database's most recent backup of any kind, from the server's backup history. The
        // history is kept in server local time; it is turned to UTC on the server.
        var backupsRead = false;
        try
        {
            const string backupSql = @"
SELECT b.database_name, b.type,
       DATEADD(minute, DATEDIFF(minute, GETDATE(), GETUTCDATE()), b.backup_finish_date)
FROM msdb.dbo.backupset b
JOIN (SELECT database_name, MAX(backup_finish_date) AS last_finish
      FROM msdb.dbo.backupset
      WHERE backup_finish_date IS NOT NULL
      GROUP BY database_name) l
  ON l.database_name = b.database_name AND l.last_finish = b.backup_finish_date;";
            var lastBackups = new Dictionary<string, (DateTime AtUtc, string? Type)>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = new SqlCommand(backupSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(2)) continue;
                lastBackups[reader.GetString(0)] = (
                    DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                    SqlScanReport.BackupTypeWord(reader.IsDBNull(1) ? null : reader.GetValue(1).ToString()));
            }
            SqlScanReport.FillBackups(databases, lastBackups);
            backupsRead = true;
        }
        catch (SqlException) { /* the backup history stays unread, and the report says so */ }

        // Server-level logins for the licensing "who can access" picture. Names,
        // type, and enabled state ONLY — never sids or password hashes. The
        // ##MS_*## certificate-mapped service principals are noise, not access.
        string? loginsJson = null;
        var loginCount = 0;
        if (collectLogins)
        {
            try
            {
                const string loginSql = @"
SELECT name, type_desc, is_disabled
FROM sys.server_principals
WHERE type IN ('S','U','G')
  AND name NOT LIKE '##%##'
ORDER BY name;";
                var logins = new List<object>();
                await using var cmd = new SqlCommand(loginSql, conn);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    loginCount++;
                    logins.Add(new
                    {
                        name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                        type = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        isDisabled = !reader.IsDBNull(2) && reader.GetBoolean(2)
                    });
                }
                loginsJson = System.Text.Json.JsonSerializer.Serialize(logins);
            }
            catch (SqlException) { /* login inventory is best-effort */ }
        }

        // Deeper governance signal — gated on the same CollectLogins toggle (the
        // "read principals" opt-in). Best-effort and bounded; a failure here never
        // fails the scan, it just leaves PrincipalsJson null.
        string? principalsJson = collectLogins ? await ReadPrincipalsAsync(conn, databasesRead, sizesRead, backupsRead, ct) : null;

        return new SqlServerFacts
        {
            MachineName = machineName,
            InstanceName = string.IsNullOrWhiteSpace(instanceName) ? "MSSQLSERVER" : instanceName!,
            EditionRaw = editionRaw ?? string.Empty,
            Edition = NormalizeEdition(editionRaw),
            ProductVersion = productVersion ?? string.Empty,
            OperatingSystem = ParseOperatingSystem(versionBanner),
            CpuCount = cpuCount,
            MemoryGb = memoryGb,
            TcpPort = tcpPort,
            VirtualMachineType = vmType,
            SocketCount = socketCount,
            CoresPerSocket = coresPerSocket,
            PhysicalCores = physicalCores,
            CpuAvgPercent = cpuAvg,
            CpuPeakPercent = cpuPeak,
            CpuSampleMinutes = cpuSamples,
            LastUserActivityUtc = lastActivity,
            ActiveUserSessions = activeSessions,
            DatabasesJson = databasesRead ? SqlScanReport.DatabasesJson(databases) : null,
            DatabasesRead = databasesRead,
            DatabaseCount = dbCount,
            LoginsJson = loginsJson,
            LoginCount = loginCount,
            PrincipalsJson = principalsJson
        };
    }

    /// <summary>
    /// Reads the deeper governance signal IC's SQL management form renders:
    /// server-role memberships, per-database role memberships, orphaned users (DB
    /// user whose SID has no matching server login), guest-enabled databases, and
    /// the sysadmin/db_owner roster. Queries are lifted from IC's
    /// SqlDirectScanService.GetPermissionsAsync. Read-only; every block is
    /// best-effort and individually bounded so one inaccessible DB never aborts the
    /// rest. Database scope is set with USE [name] using a server-side QUOTENAME-
    /// equivalent (']' doubled) — never raw concatenation of untrusted text.
    /// </summary>
    private static async Task<string?> ReadPrincipalsAsync(SqlConnection conn, bool databasesRead, bool sizesRead, bool backupsRead, CancellationToken ct)
    {
        // Bounds so a sprawling estate can't produce an unbounded attribute blob.
        const int MaxServerRows = 500;
        const int MaxDatabases = 100;
        const int MaxRowsPerDb = 500;

        var serverRoleMembers = new List<object>();
        var dbRoleMembers = new List<object>();
        var orphanedUsers = new List<object>();
        var guestEnabledDbs = new List<string>();
        var sysadmins = new List<string>();

        // SQL-SERVER-PAGE-01: what this account may see. Without it a short list reads as the whole truth.
        string? scanLogin = null;
        bool? isSysadmin = null, seesEveryLogin = null;
        try
        {
            const string whoSql = @"
SELECT SYSTEM_USER,
       IS_SRVROLEMEMBER('sysadmin'),
       HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION'),
       HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN');";
            await using var cmd = new SqlCommand(whoSql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                scanLogin = reader.IsDBNull(0) ? null : reader.GetString(0);
                isSysadmin = reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 1;
                bool? Flag(int i) => reader.IsDBNull(i) ? null : Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture) == 1;
                var viewAny = Flag(2);
                var alterLogin = Flag(3);
                seesEveryLogin = isSysadmin == true || viewAny == true || alterLogin == true
                    ? true
                    : (isSysadmin is null && viewAny is null && alterLogin is null ? null : false);
            }
        }
        catch (SqlException) { /* the server did not say; the report carries nulls */ }

        // SQL-MAY-CHANGE-01: what this account may change, so IdentityCenter offers only what the server will do.
        bool? changesLogins = null;
        var fixedServerRoles = new List<(string Role, bool? Member)>();
        try
        {
            const string maySql = @"
SELECT N'', HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN')
UNION ALL
SELECT name, IS_SRVROLEMEMBER(name) FROM sys.server_principals
WHERE type = 'R' AND is_fixed_role = 1 AND name <> 'public' AND name NOT LIKE '##%';";
            await using var cmd = new SqlCommand(maySql, conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                bool? answer = reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 1;
                if (name.Length == 0) changesLogins = answer;
                else fixedServerRoles.Add((name, answer));
            }
        }
        catch (SqlException) { /* the server did not say; the page then leaves the decision to the server */ }
        var databasesMayChange = new List<DatabaseMayChange>();

        var notOpened = new List<string>();
        var opened = 0;

        try
        {
            const string serverRoleSql = @"
SELECT TOP (@max) sp.name AS PrincipalName, sp.type_desc AS PrincipalType, sr.name AS RoleName
FROM sys.server_role_members srm
JOIN sys.server_principals sp ON srm.member_principal_id = sp.principal_id
JOIN sys.server_principals sr ON srm.role_principal_id = sr.principal_id
WHERE sp.name NOT LIKE '##%' AND sp.name <> 'sa'
ORDER BY sr.name, sp.name;";
            await using var cmd = new SqlCommand(serverRoleSql, conn);
            cmd.Parameters.AddWithValue("@max", MaxServerRows);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var roleName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                serverRoleMembers.Add(new
                {
                    principalName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                    principalType = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    roleName,
                    isPrivileged = string.Equals(roleName, "sysadmin", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(roleName, "securityadmin", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(roleName, "serveradmin", StringComparison.OrdinalIgnoreCase)
                });
                if (string.Equals(roleName, "sysadmin", StringComparison.OrdinalIgnoreCase)
                    && !reader.IsDBNull(0))
                    sysadmins.Add(reader.GetString(0));
            }
        }
        catch (SqlException) { /* server-role read is best-effort */ }

        // User databases only (id > 4), online (state = 0).
        var dbNames = new List<string>();
        try
        {
            const string dbListSql =
                "SELECT TOP (@max) name FROM sys.databases WHERE state = 0 AND database_id > 4 ORDER BY name;";
            await using var cmd = new SqlCommand(dbListSql, conn);
            cmd.Parameters.AddWithValue("@max", MaxDatabases);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(0)) dbNames.Add(reader.GetString(0));
        }
        catch (SqlException) { /* keep whatever we have */ }

        foreach (var db in dbNames)
        {
            ct.ThrowIfCancellationRequested();
            // ']' doubling = the QUOTENAME escape; the name itself came from
            // sys.databases (server-side), not from any payload. USE cannot be
            // parameterized, so this is the only safe form.
            var safeDb = db.Replace("]", "]]");
            var usePrefix = string.Concat("USE [", safeDb, "]; ");

            try
            {
                var roleSql = string.Concat(usePrefix, @"
SELECT TOP (", MaxRowsPerDb.ToString(CultureInfo.InvariantCulture), @") dp.name AS PrincipalName, dp.type_desc AS PrincipalType, r.name AS RoleName
FROM sys.database_role_members drm
JOIN sys.database_principals dp ON drm.member_principal_id = dp.principal_id
JOIN sys.database_principals r ON drm.role_principal_id = r.principal_id
WHERE dp.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys') AND r.name <> 'public'
ORDER BY r.name, dp.name;");
                await using var cmd = new SqlCommand(roleSql, conn);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var roleName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    var principalName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    dbRoleMembers.Add(new
                    {
                        databaseName = db,
                        principalName,
                        principalType = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                        roleName,
                        isPrivileged = string.Equals(roleName, "db_owner", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(roleName, "db_securityadmin", StringComparison.OrdinalIgnoreCase)
                    });
                }
                opened++;
            }
            catch (SqlException) { notOpened.Add(db); /* inaccessible: named in the report, the rest still read */ }

            try
            {
                // SQL-MAY-CHANGE-01: users need ALTER ANY USER; fixed roles need db_owner.
                var maySql = string.Concat(usePrefix,
                    "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY USER'), IS_ROLEMEMBER('db_owner');");
                await using var cmd = new SqlCommand(maySql, conn);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    bool? Flag(int i) => reader.IsDBNull(i) ? null : Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture) == 1;
                    databasesMayChange.Add(SqlScanReport.InDatabase(db, isSysadmin, Flag(0), Flag(1)));
                }
            }
            catch (SqlException) { databasesMayChange.Add(new DatabaseMayChange(db, false, false)); /* not opened: nothing changes in it */ }

            try
            {
                // Orphaned users: a SQL/Windows DB principal whose SID has no
                // matching server login.
                var orphanSql = string.Concat(usePrefix, @"
SELECT TOP (", MaxRowsPerDb.ToString(CultureInfo.InvariantCulture), @") dp.name
FROM sys.database_principals dp
LEFT JOIN sys.server_principals sp ON dp.sid = sp.sid
WHERE dp.type IN ('S','U','G') AND sp.sid IS NULL
  AND dp.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys')
ORDER BY dp.name;");
                await using var cmd = new SqlCommand(orphanSql, conn);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    if (!reader.IsDBNull(0))
                        orphanedUsers.Add(new { databaseName = db, principalName = reader.GetString(0) });
            }
            catch (SqlException) { /* best-effort */ }

            try
            {
                // guest enabled = guest has CONNECT on the database.
                var guestSql = string.Concat(usePrefix, @"
SELECT COUNT(*) FROM sys.database_permissions dperm
JOIN sys.database_principals dp ON dperm.grantee_principal_id = dp.principal_id
WHERE dp.name = 'guest' AND dperm.permission_name = 'CONNECT' AND dperm.state_desc = 'GRANT';");
                await using var cmd = new SqlCommand(guestSql, conn);
                var result = await cmd.ExecuteScalarAsync(ct);
                if (result is int gc && gc > 0) guestEnabledDbs.Add(db);
            }
            catch (SqlException) { /* best-effort */ }
        }

        // SQL-SERVER-PAGE-01: an empty report used to be sent as nothing at all, which made "nobody holds a role" and
        // "this account may see nobody" the same silence. It is always sent now, with what the account could see.
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            serverRoleMembers,
            databaseRoleMembers = dbRoleMembers,
            orphanedUsers,
            guestEnabledDatabases = guestEnabledDbs,
            sysadmins,
            visibility = SqlScanReport.VisibilityJsonObject(
                new ScanVisibility(scanLogin, isSysadmin, seesEveryLogin, sizesRead, backupsRead, opened, notOpened)
                {
                    DatabasesRead = databasesRead,
                    MayChange = new ScanMayChange(isSysadmin == true ? true : changesLogins,
                        SqlScanReport.ChangeableServerRoles(isSysadmin, fixedServerRoles), databasesMayChange)
                })
        });
    }

    /// <summary>
    /// IC's cost model exact-matches the bare edition token: "Enterprise Edition:
    /// Core-based Licensing (64-bit)" must come out as "Enterprise".
    /// </summary>
    internal static string NormalizeEdition(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        // SQL-LICENSE-FACTS-01: SQL Server 2025 names its free developer editions "Standard Developer Edition" and
        // "Enterprise Developer Edition". The prefix match below read them as Standard and Enterprise, so License
        // Center counted a free development server (the lab's own) as a paid licence. Developer is checked first.
        if (trimmed.Contains("Developer", StringComparison.OrdinalIgnoreCase)) return "Developer";
        foreach (var known in new[] { "Enterprise", "Standard", "Developer", "Express", "Web", "Workgroup", "Datacenter", "Business Intelligence", "Azure" })
        {
            if (trimmed.StartsWith(known, StringComparison.OrdinalIgnoreCase))
                return known;
        }
        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    /// <summary>
    /// Extracts the OS from the @@VERSION banner ("... on Windows Server 2022
    /// Standard 10.0 &lt;X64&gt; ..."). IC keys on the word "Server" being present,
    /// so non-matching or unparseable banners fall back to a Server-containing
    /// placeholder, and non-Windows results get an explicit "(SQL Server host)"
    /// suffix.
    /// </summary>
    internal static string ParseOperatingSystem(string? versionBanner)
    {
        const string fallback = "Windows Server (SQL host)";
        if (string.IsNullOrWhiteSpace(versionBanner)) return fallback;

        var idx = versionBanner.LastIndexOf(" on ", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return fallback;

        var os = versionBanner[(idx + 4)..].Trim();
        var newline = os.IndexOf('\n');
        if (newline >= 0) os = os[..newline].Trim();
        var angle = os.IndexOf('<');
        if (angle > 0) os = os[..angle].Trim();
        var build = os.IndexOf("(Build", StringComparison.OrdinalIgnoreCase);
        if (build > 0) os = os[..build].Trim();

        if (os.Length == 0) return fallback;
        return os.Contains("Server", StringComparison.OrdinalIgnoreCase)
            ? os
            : string.Concat(os, " (SQL Server host)");
    }
}
