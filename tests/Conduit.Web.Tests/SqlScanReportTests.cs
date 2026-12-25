using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Conduit.Connectors.SqlDiscovery;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SQL-SERVER-PAGE-01. A server scanned as an account with only VIEW SERVER STATE reported every database as 0 GB, two
/// of thirteen logins as if they were all of them, and no backups. What a scan could not read is now sent as not read.
/// </summary>
public class SqlScanReportTests
{
    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar))));

    private static ScannedDatabase Db(string name, double? size = null) => new() { Name = name, SizeGb = size, RecoveryModel = "FULL", State = "ONLINE" };

    [Fact]
    public void A_size_that_was_not_read_is_sent_as_null_not_zero()
    {
        using var doc = JsonDocument.Parse(SqlScanReport.DatabasesJson(new[] { Db("Sales") }));
        Assert.Equal(JsonValueKind.Null, doc.RootElement[0].GetProperty("sizeGb").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement[0].GetProperty("lastBackupAt").ValueKind);
    }

    [Fact]
    public void The_counters_fill_only_the_sizes_the_file_catalog_withheld()
    {
        var dbs = new List<ScannedDatabase> { Db("Sales"), Db("Payroll", 4.5), Db("Unknown") };
        SqlScanReport.FillMissingSizes(dbs, new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["sales"] = 1_785_848,      // 991,232 KB data + 794,616 KB log
            ["Payroll"] = 9_999_999,    // already read: left alone
            ["_Total"] = 50_000_000
        });
        Assert.Equal(1.703, dbs[0].SizeGb);
        Assert.Equal(4.5, dbs[1].SizeGb);
        Assert.Null(dbs[2].SizeGb);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    public void A_counter_of_nothing_is_not_a_size(long kb) => Assert.Null(SqlScanReport.SizeGbFromKb(kb));

    [Theory]
    [InlineData("D", "Full")]
    [InlineData("i", "Differential")]
    [InlineData("L ", "Log")]
    [InlineData("F", null)]
    [InlineData(null, null)]
    public void A_backup_kind_is_worded(string? code, string? word) => Assert.Equal(word, SqlScanReport.BackupTypeWord(code));

    [Fact]
    public void The_last_backup_is_sent_in_UTC_with_its_kind()
    {
        var dbs = new List<ScannedDatabase> { Db("Sales", 1), Db("Payroll", 1) };
        SqlScanReport.FillBackups(dbs, new Dictionary<string, (DateTime, string?)>(StringComparer.OrdinalIgnoreCase)
        {
            ["SALES"] = (new DateTime(2026, 8, 9, 20, 34, 56, DateTimeKind.Utc), "Full")
        });
        using var doc = JsonDocument.Parse(SqlScanReport.DatabasesJson(dbs));
        Assert.Equal("2026-08-09T20:34:56Z", doc.RootElement[0].GetProperty("lastBackupAt").GetString());
        Assert.Equal("Full", doc.RootElement[0].GetProperty("lastBackupType").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("lastBackupAt").ValueKind);
    }

    [Fact]
    public void What_the_scan_account_could_see_is_stated_and_the_list_of_unopened_databases_is_bounded()
    {
        var names = new List<string>();
        for (var i = 0; i < SqlScanReport.MaxNotOpenedNames + 40; i++) names.Add("db" + i);
        var json = JsonSerializer.Serialize(SqlScanReport.VisibilityJsonObject(
            new ScanVisibility("EXAMPLE\\scan", false, false, SizesRead: true, BackupsRead: false, DatabasesOpened: 2, names)));
        using var doc = JsonDocument.Parse(json);
        var v = doc.RootElement;
        Assert.False(v.GetProperty("seesEveryLogin").GetBoolean());
        Assert.False(v.GetProperty("backupsRead").GetBoolean());
        Assert.True(v.GetProperty("sizesRead").GetBoolean());
        Assert.Equal(SqlScanReport.MaxNotOpenedNames, v.GetProperty("databasesNotOpened").GetArrayLength());
        Assert.Equal(names.Count, v.GetProperty("databasesNotOpenedCount").GetInt32());
    }

    [Fact]
    public void A_list_of_databases_that_was_not_read_is_never_sent_as_an_empty_list()
    {
        // SCAN-DATABASES-NOT-READ-01. Seen on the lab: the database query timed out behind other work on the server and
        // the scan reported "0 database(s)" as a success.
        var scanner = Read("src/Conduit.Connectors.SqlDiscovery/SqlServerScanner.cs");
        Assert.Contains("DatabasesJson = databasesRead ? SqlScanReport.DatabasesJson(databases) : null,", scanner);
        Assert.Contains("\"the list of databases was NOT read\"", scanner);
        var source = Read("src/Conduit.Connectors.SqlDiscovery/SqlDiscoverySource.cs");
        Assert.Contains("if (facts.DatabasesJson is not null)", source);
        Assert.DoesNotContain("[\"sqlDatabasesJson\"] = facts.DatabasesJson,", source);   // not unconditionally, in the initialiser

        var json = JsonSerializer.Serialize(SqlScanReport.VisibilityJsonObject(
            new ScanVisibility("EXAMPLE\\scan", false, false, SizesRead: false, BackupsRead: false, DatabasesOpened: 0, Array.Empty<string>()) { DatabasesRead = false }));
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("databasesRead").GetBoolean());
    }

    [Fact]
    public void The_scanner_never_writes_an_unread_size_as_zero_and_always_sends_the_principals_report()
    {
        var scanner = Read("src/Conduit.Connectors.SqlDiscovery/SqlServerScanner.cs");
        Assert.DoesNotContain("reader.IsDBNull(5) ? 0.0", scanner);
        Assert.Contains("SqlScanReport.DatabasesJson(databases)", scanner);
        Assert.Contains("visibility = SqlScanReport.VisibilityJsonObject(", scanner);
        // The empty report was dropped: that made "nobody" and "could not see" the same silence.
        Assert.DoesNotContain("&& orphanedUsers.Count == 0 && guestEnabledDbs.Count == 0 && sysadmins.Count == 0)", scanner);
    }
}
