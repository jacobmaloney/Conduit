using Conduit.DataAccess;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// LICENSE-RENEWALS-01: a step's mappings are fixed when it is created, so existing Entra licence steps get the trial and
/// renewal mappings from migration 41 (new projects get them from the licence template).
/// </summary>
public class LicenceRenewalMappingMigrationTests
{
    [Fact]
    public void Migration_41_adds_the_three_mappings_once_to_entra_licence_steps_that_have_mappings()
    {
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m41 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 40 }));
        Assert.Equal(41, m41.Version);
        var sql = m41.SqlScript;

        foreach (var name in new[] { "SubscriptionIsTrial", "SubscriptionStatus", "SubscriptionNextLifecycleAt" })
            Assert.Contains($"('{name}',", sql);
        Assert.Contains("ws.ObjectClass = 'license'", sql);
        Assert.Contains("t.SystemType = 'EntraID'", sql);
        // A step with no mappings already passes every field; it is left alone.
        Assert.Contains("EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)", sql);
        // Running it twice adds nothing the second time.
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Name)", sql);
    }
}
