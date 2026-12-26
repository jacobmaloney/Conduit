using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Templates;
using Microsoft.Graph.Models;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// ENTRA-LEAVE-DATE-01 (2026-12-26): once User-LifeCycleInfo.Read.All was granted, the user read asks for the leave date,
/// and for the custom security attributes whose permission was already granted. Both are among the wider fields, so a
/// tenant that has not granted them still reads its people; a value Graph did not send is left out.
/// </summary>
public class EntraLeaveDateTests
{
    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar))));

    [Fact]
    public void The_leave_date_and_security_attributes_are_asked_for_among_the_wider_fields()
    {
        Assert.Contains("employeeLeaveDateTime", EntraIDSource.UserMoreFields);
        Assert.Contains("customSecurityAttributes", EntraIDSource.UserMoreFields);
        Assert.DoesNotContain("employeeLeaveDateTime", EntraIDSource.UserCoreFields);
        Assert.DoesNotContain("customSecurityAttributes", EntraIDSource.UserCoreFields);
    }

    [Fact]
    public void A_tenant_that_has_not_granted_them_still_reads_its_people_with_the_fields_read_before()
    {
        // A missing permission is refused with 403; a field Microsoft does not accept with 400. The user read steps down on both.
        Assert.True(EntraIDSource.UserFieldListRefused(new Microsoft.Graph.Models.ODataErrors.ODataError { ResponseStatusCode = 403 }));
        Assert.True(EntraIDSource.UserFieldListRefused(new Microsoft.Graph.Models.ODataErrors.ODataError { ResponseStatusCode = 400 }));
        Assert.False(EntraIDSource.UserFieldListRefused(new Microsoft.Graph.Models.ODataErrors.ODataError { ResponseStatusCode = 429 }));
        var source = Read("src/Conduit.Connectors.EntraID/EntraIDSource.cs");
        Assert.Contains("when (!coreOnly && UserFieldListRefused(ex))", source);   // the full read
        Assert.Contains("when (UserFieldListRefused(ex))\n            {\n                // ENTRA-READ-GAPS-01: the changes read", source.Replace("\r\n", "\n"));
        // The licence check still comes first: without Entra ID P1/P2 only the sign-in time is dropped.
        Assert.True(source.IndexOf("IsPremiumLicenseMissing(ex))", StringComparison.Ordinal) < source.IndexOf("when (!coreOnly && UserFieldListRefused(ex))", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_new_name_is_in_the_template_and_in_migration_49()
    {
        var template = AttributeTemplateCatalog.Get(AttributeTemplateCatalog.Systems.EntraID, "User")!
            .Select(e => e.SourceAttribute).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var migrator = Read("src/Conduit.DataAccess/DatabaseMigrator.cs").Replace("\r\n", "\n");
        var start = migrator.IndexOf("Version = 49,", StringComparison.Ordinal);
        Assert.True(start > 0, "migration 49 is missing");
        var end = migrator.IndexOf("// Filter migrations that haven't been applied yet", start, StringComparison.Ordinal);
        var script = migrator[start..end];
        foreach (var name in EntraReadGaps.UserLifecycleNames)
        {
            Assert.True(template.Contains(name), $"user.{name} is emitted and the template drops it");
            Assert.Contains($"('user', '{name}', ", script);
        }
    }

    [Fact]
    public void The_leave_date_is_sent_in_UTC_and_an_absent_one_is_left_out()
    {
        var attrs = new Dictionary<string, object?>();
        EntraReadGaps.Apply(attrs, new User { EmployeeLeaveDateTime = new DateTimeOffset(2027, 1, 31, 17, 0, 0, TimeSpan.FromHours(-8)) });
        Assert.Equal("2027-02-01T01:00:00Z", attrs["employeeLeaveDateTime"]);

        var none = new Dictionary<string, object?>();
        EntraReadGaps.Apply(none, new User());
        Assert.False(none.ContainsKey("employeeLeaveDateTime"));
        Assert.False(none.ContainsKey("customSecurityAttributes"));
        Assert.False(none.ContainsKey("customSecurityAttributeCount"));   // not read is not "none"
    }

    [Fact]
    public void Security_attributes_are_said_as_set_dot_attribute_and_their_odata_markers_are_skipped()
    {
        var attrs = new Dictionary<string, object?>();
        EntraReadGaps.SecurityAttributes(attrs, new Dictionary<string, object>
        {
            ["Engineering"] = new Dictionary<string, object>
            {
                ["@odata.type"] = "#microsoft.graph.customSecurityAttributeValue",
                ["Project@odata.type"] = "#Collection(String)",
                ["Project"] = new List<string> { "Baker", "Cascade" },
                ["Certified"] = true,
            },
            ["Finance"] = new Dictionary<string, object> { ["CostCenter"] = "CC-100" },
        });
        Assert.Equal(3, attrs["customSecurityAttributeCount"]);
        Assert.Equal("Engineering.Certified=true;Engineering.Project=Baker,Cascade;Finance.CostCenter=CC-100", attrs["customSecurityAttributes"]);

        var empty = new Dictionary<string, object?>();
        EntraReadGaps.SecurityAttributes(empty, new Dictionary<string, object>());
        Assert.Equal(0, empty["customSecurityAttributeCount"]);   // read, and the person has none
        Assert.False(empty.ContainsKey("customSecurityAttributes"));
    }
}
