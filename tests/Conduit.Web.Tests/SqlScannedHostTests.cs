using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Conduit.Connectors.SqlDiscovery;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SQL-HOST-SCANNED-01 (security review 2026-12-25): the job server changes, or stops, only a SQL server its own
/// scan reached. IdentityCenter names the server; it cannot point the job server at one it never scanned.
/// </summary>
public class SqlScannedHostTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 15, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Scan = Guid.Parse("5a5a5a5a-0000-0000-0000-000000000001");
    private static readonly Guid OtherScan = Guid.Parse("5a5a5a5a-0000-0000-0000-000000000002");

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    [Fact]
    public void A_reached_server_is_acted_on_by_any_spelling_of_its_name_and_others_are_not()
    {
        var record = SqlScannedHosts.Parse(SqlScannedHosts.Merge(null, Scan, new[] { "sql01.example.com", "SQL01" }, Now));
        Assert.Null(SqlScannedHosts.WhyNotScanned("SQL01.EXAMPLE.COM.", Scan, record, Now));
        Assert.Null(SqlScannedHosts.WhyNotScanned(" sql01 ", Scan, record, Now));
        Assert.Contains("has not reached 'sql02.example.com' through this connection", SqlScannedHosts.WhyNotScanned("sql02.example.com", Scan, record, Now));
        // Another connection's scan does not speak for this one; a command with no connection takes any scan.
        Assert.NotNull(SqlScannedHosts.WhyNotScanned("sql01.example.com", OtherScan, record, Now));
        Assert.Null(SqlScannedHosts.WhyNotScanned("sql01.example.com", null, record, Now));
    }

    [Fact]
    public void No_record_is_no_server_and_an_unreadable_record_is_none()
    {
        Assert.NotNull(SqlScannedHosts.WhyNotScanned("sql01.example.com", null, SqlScannedHosts.Parse(null), Now));
        Assert.Empty(SqlScannedHosts.Parse("{ not json"));
        Assert.Empty(SqlScannedHosts.Parse("[{\"host\":\" \",\"tenantId\":\"5a5a5a5a-0000-0000-0000-000000000001\",\"lastScannedUtc\":\"2026-12-25T00:00:00Z\"}]"));
    }

    [Fact]
    public void A_server_not_reached_for_thirty_days_drops_off_and_other_connections_are_kept()
    {
        var old = SqlScannedHosts.Merge(null, Scan, new[] { "sql01.example.com" }, Now.AddDays(-31));
        old = SqlScannedHosts.Merge(old, OtherScan, new[] { "sql09.example.com" }, Now.AddDays(-2));
        var now = SqlScannedHosts.Parse(SqlScannedHosts.Merge(old, Scan, new[] { "sql02.example.com" }, Now));
        Assert.Equal(new[] { "sql02.example.com", "sql09.example.com" }, now.Select(e => e.Host).ToArray());
        Assert.NotNull(SqlScannedHosts.WhyNotScanned("sql01.example.com", Scan, now, Now));
        // Stale by age even before the next merge.
        Assert.NotNull(SqlScannedHosts.WhyNotScanned("sql09.example.com", null, now, Now.AddDays(29)));
    }

    [Fact]
    public void A_domain_server_filed_under_the_directory_connection_is_changed_with_the_scan_that_reached_it()
    {
        // SQL-SCAN-FILED-UNDER-01: the scan of 'SQL servers' reached sql01 and filed it under the directory's
        // connection 'corp'; IdentityCenter asks under 'corp', which resolves to the directory connection.
        var directory = Guid.Parse("5a5a5a5a-0000-0000-0000-000000000003");
        var record = SqlScannedHosts.Parse(SqlScannedHosts.Merge(null, Scan, new (string, string?)[] { ("sql01.example.com", "corp"), ("sql05.example.com", null) }, Now));
        Assert.Equal("corp", record.Single(e => e.Host == "sql01.example.com").FiledUnder);

        Assert.Equal(Scan, SqlScannedHosts.ScanConnectionFor("SQL01.example.com", " CORP ", directory, record, Now));
        // The scan's own connection named: as before.
        Assert.Equal(Scan, SqlScannedHosts.ScanConnectionFor("sql05.example.com", "sql-servers", Scan, record, Now));
        // Filed under another connection, or under none, or a server never reached: the job server does not act.
        Assert.Null(SqlScannedHosts.ScanConnectionFor("sql01.example.com", "branch", directory, record, Now));
        Assert.Null(SqlScannedHosts.ScanConnectionFor("sql05.example.com", "corp", directory, record, Now));
        Assert.Null(SqlScannedHosts.ScanConnectionFor("sql02.example.com", "corp", directory, record, Now));
        Assert.Null(SqlScannedHosts.ScanConnectionFor("sql01.example.com", null, directory, record, Now));
        // Not reached for thirty days drops off here too.
        Assert.Null(SqlScannedHosts.ScanConnectionFor("sql01.example.com", "corp", directory, record, Now.AddDays(31)));
    }

    [Fact]
    public void Of_two_scans_that_filed_a_server_under_one_name_the_latest_carries_the_change_and_old_records_still_read()
    {
        var directory = Guid.Parse("5a5a5a5a-0000-0000-0000-000000000003");
        var stored = SqlScannedHosts.Merge(null, Scan, new (string, string?)[] { ("sql01.example.com", "corp") }, Now.AddDays(-3));
        stored = SqlScannedHosts.Merge(stored, OtherScan, new (string, string?)[] { ("sql01.example.com", "corp") }, Now.AddDays(-1));
        Assert.Equal(OtherScan, SqlScannedHosts.ScanConnectionFor("sql01.example.com", "corp", directory, SqlScannedHosts.Parse(stored), Now));

        // A record written before the connection was kept reads with none: the next scan adds it.
        var before = SqlScannedHosts.Parse("[{\"host\":\"sql01.example.com\",\"tenantId\":\"5a5a5a5a-0000-0000-0000-000000000001\",\"lastScannedUtc\":\"2026-12-25T00:00:00Z\"}]");
        Assert.Null(Assert.Single(before).FiledUnder);
        Assert.Null(SqlScannedHosts.ScanConnectionFor("sql01.example.com", "corp", directory, before, Now));
        Assert.Equal(Scan, SqlScannedHosts.ScanConnectionFor("sql01.example.com", "corp", Scan, before, Now));
    }

    [Fact]
    public void Both_executors_ask_before_they_connect_and_the_scan_records_what_it_reached()
    {
        var write = Source("Conduit.Web/Services/SqlAgentWriteExecutor.cs");
        var check = write.IndexOf("SqlScannedHosts.ScanConnectionFor(serverName, sourceConnectionName, resolvedTenantId.Value, scanned, DateTime.UtcNow)", StringComparison.Ordinal);
        var credential = write.IndexOf("config = await SqlDiscoveryConfigReader.ReadAsync(_protector, resolvedTenantId.Value);", StringComparison.Ordinal);
        Assert.True(check > 0 && check < credential, "before the credential is read");
        // The credential read is the scan's: the connection chosen by the record, never the caller's connectionId.
        var chosen = write.IndexOf("resolvedTenantId = scanTenantId;", StringComparison.Ordinal);
        Assert.True(chosen > check && chosen < credential, "the credential read is the chosen scan's");

        var stop = Source("Conduit.Web/Services/SqlServiceAgentExecutor.cs");
        var stopCheck = stop.IndexOf("SqlScannedHosts.WhyNotScanned(host, null, scanned, DateTime.UtcNow)", StringComparison.Ordinal);
        Assert.True(stopCheck > 0 && stopCheck < stop.IndexOf("var (exit, stdout, stderr) = await RunPowerShellAsync(script, ct);", StringComparison.Ordinal), "before the remote command runs");

        var scan = Source("Conduit.Connectors.SqlDiscovery/SqlDiscoverySource.cs");
        Assert.Contains("foreach (var name in new[] { \"dNSHostName\", \"CN\" })", scan);
        Assert.Contains("var filedUnder = found.Attributes.TryGetValue(\"_sourceConnection\", out var stamp) ? stamp as string : null;", scan);
        Assert.Contains("await RecordReachedAsync(reached);", scan);
        Assert.Contains("builder.Services.AddScoped<Conduit.Connectors.SqlDiscovery.ISqlScannedHostStore, Conduit.Web.Services.SqlScannedHostSettings>();", Source("Conduit.Web/Program.cs"));
    }
}
