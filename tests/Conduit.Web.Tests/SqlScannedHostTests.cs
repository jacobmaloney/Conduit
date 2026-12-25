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
    public void Both_executors_ask_before_they_connect_and_the_scan_records_what_it_reached()
    {
        var write = Source("Conduit.Web/Services/SqlAgentWriteExecutor.cs");
        var check = write.IndexOf("SqlScannedHosts.WhyNotScanned(serverName, resolvedTenantId.Value, scanned, DateTime.UtcNow)", StringComparison.Ordinal);
        Assert.True(check > 0 && check < write.IndexOf("config = await SqlDiscoveryConfigReader.ReadAsync(", StringComparison.Ordinal), "before the credential is read");

        var stop = Source("Conduit.Web/Services/SqlServiceAgentExecutor.cs");
        var stopCheck = stop.IndexOf("SqlScannedHosts.WhyNotScanned(host, null, scanned, DateTime.UtcNow)", StringComparison.Ordinal);
        Assert.True(stopCheck > 0 && stopCheck < stop.IndexOf("var (exit, stdout, stderr) = await RunPowerShellAsync(script, ct);", StringComparison.Ordinal), "before the remote command runs");

        var scan = Source("Conduit.Connectors.SqlDiscovery/SqlDiscoverySource.cs");
        Assert.Contains("foreach (var name in new[] { \"dNSHostName\", \"CN\" })", scan);
        Assert.Contains("await RecordReachedAsync(reached);", scan);
        Assert.Contains("builder.Services.AddScoped<Conduit.Connectors.SqlDiscovery.ISqlScannedHostStore, Conduit.Web.Services.SqlScannedHostSettings>();", Source("Conduit.Web/Program.cs"));
    }
}
