using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Conduit.Connectors.SqlDiscovery;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SQL-MAY-CHANGE-01 (walk 2026-12-26): the page offered every change, and the lab server refused them all after the
/// person had confirmed. The scan now says what its account may change, by the server's own rules as seen on the lab.
/// </summary>
public class SqlMayChangeTests
{
    private static readonly (string, bool?)[] Roles =
        { ("sysadmin", false), ("securityadmin", true), ("dbcreator", false), ("bulkadmin", false) };

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    [Fact]
    public void A_server_role_is_changed_by_its_own_members_and_by_a_sysadmin_for_every_role()
    {
        // On the lab a member of securityadmin was refused on dbcreator and every other fixed role but its own.
        Assert.Equal(new[] { "securityadmin" }, SqlScanReport.ChangeableServerRoles(false, Roles));
        Assert.Equal(new[] { "sysadmin", "securityadmin", "dbcreator", "bulkadmin" }, SqlScanReport.ChangeableServerRoles(true, Roles));
        Assert.Empty(SqlScanReport.ChangeableServerRoles(false, new (string, bool?)[] { ("dbcreator", false) })!);
        // The server did not say: no answer, never "none".
        Assert.Null(SqlScanReport.ChangeableServerRoles(null, Roles));
        Assert.Null(SqlScanReport.ChangeableServerRoles(false, new (string, bool?)[] { ("dbcreator", null) }));
    }

    [Fact]
    public void In_a_database_users_need_alter_any_user_and_roles_need_the_owner()
    {
        Assert.Equal(new DatabaseMayChange("Sales", true, false), SqlScanReport.InDatabase("Sales", false, true, false));
        Assert.Equal(new DatabaseMayChange("Sales", false, true), SqlScanReport.InDatabase("Sales", false, false, true));
        Assert.Equal(new DatabaseMayChange("Sales", true, true), SqlScanReport.InDatabase("Sales", true, false, false));
        Assert.Equal(new DatabaseMayChange("Sales", null, null), SqlScanReport.InDatabase("Sales", null, null, null));
    }

    [Fact]
    public void The_report_carries_what_the_account_may_change()
    {
        var json = JsonSerializer.Serialize(SqlScanReport.VisibilityJsonObject(
            new ScanVisibility("EXAMPLE\\scan", false, true, true, true, 1, Array.Empty<string>())
            {
                MayChange = new ScanMayChange(true, new[] { "securityadmin" }, new[] { new DatabaseMayChange("Sales", false, false) })
            }));
        using var doc = JsonDocument.Parse(json);
        var may = doc.RootElement.GetProperty("mayChange");
        Assert.True(may.GetProperty("logins").GetBoolean());
        Assert.Equal("securityadmin", may.GetProperty("serverRoles")[0].GetString());
        var db = may.GetProperty("databases")[0];
        Assert.Equal("Sales", db.GetProperty("name").GetString());
        Assert.False(db.GetProperty("users").GetBoolean());
        Assert.False(db.GetProperty("roles").GetBoolean());

        // A report from before: no statement at all.
        var older = JsonSerializer.Serialize(SqlScanReport.VisibilityJsonObject(
            new ScanVisibility(null, null, null, false, false, 0, Array.Empty<string>())));
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(older).RootElement.GetProperty("mayChange").ValueKind);
    }

    [Fact]
    public void The_scan_asks_the_server_and_a_database_it_cannot_open_changes_nothing()
    {
        var scan = Source("Conduit.Connectors.SqlDiscovery/SqlServerScanner.cs");
        Assert.Contains("HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY LOGIN')\nUNION ALL\nSELECT name, IS_SRVROLEMEMBER(name)", scan);
        Assert.Contains("\"SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY USER'), IS_ROLEMEMBER('db_owner');\"", scan);
        Assert.Contains("catch (SqlException) { databasesMayChange.Add(new DatabaseMayChange(db, false, false));", scan);
        Assert.Contains("SqlScanReport.ChangeableServerRoles(isSysadmin, fixedServerRoles), databasesMayChange)", scan);
    }
}
