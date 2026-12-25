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
        var m41 = migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 40 }).Single(m => m.Version == 41);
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

    [Fact]
    public void Migration_42_adds_the_group_mappings_once_to_entra_licence_steps_that_have_mappings()
    {
        // LICENSE-GROUPS-01: the granting group and the assignment's state and error, the same way as 41.
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m42 = migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 41 }).Single(m => m.Version == 42);
        var sql = m42.SqlScript;

        foreach (var name in new[] { "SourceGroupId", "AssignmentState", "AssignmentError" })
            Assert.Contains($"('{name}',", sql);
        Assert.Contains("ws.ObjectClass = 'license'", sql);
        Assert.Contains("t.SystemType = 'EntraID'", sql);
        Assert.Contains("EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)", sql);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Name)", sql);
    }

    [Fact]
    public void Migration_43_adds_the_device_owner_mappings_once_to_entra_device_steps_that_have_mappings()
    {
        // DEVICE-OWNERS-01: a device's registered owners, the same way as 41 and 42.
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m43 = migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 42 }).Single(m => m.Version == 43);
        Assert.Equal(43, m43.Version);
        foreach (var name in new[] { "owners", "ownerCount", "ownerIds", "ownerNames" })
            Assert.Contains($"('{name}',", m43.SqlScript);
        Assert.Contains("ws.ObjectClass = 'device'", m43.SqlScript);
        Assert.Contains("t.SystemType = 'EntraID'", m43.SqlScript);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Name)", m43.SqlScript);
    }

    [Fact]
    public void Migration_44_adds_the_two_group_facts_once_to_entra_group_steps_that_have_mappings()
    {
        // ENTRA-GROUP-FACTS-01: whether a group can hold admin roles, and whether it is copied from Active Directory.
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m44 = migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 43 }).Single(m => m.Version == 44);
        Assert.Equal(44, m44.Version);
        Assert.Contains("('isAssignableToRole', 'IsAssignableToRole', 1)", m44.SqlScript);
        Assert.Contains("('onPremisesSyncEnabled', 'OnPremisesSyncEnabled', 2)", m44.SqlScript);
        Assert.Contains("ws.ObjectClass = 'group'", m44.SqlScript);
        Assert.Contains("t.SystemType = 'EntraID'", m44.SqlScript);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source)", m44.SqlScript);
    }

    [Fact]
    public void Migration_45_adds_the_owning_organisation_once_to_entra_service_principal_steps_that_have_mappings()
    {
        // NHI-FIRST-PARTY-01: Microsoft's own applications are told from the organisation's by who owns them.
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m45 = migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 44 }).Single(m => m.Version == 45);
        Assert.Equal(45, m45.Version);
        Assert.Contains("'appOwnerOrganizationId', 'AppOwnerOrganizationId'", m45.SqlScript);
        Assert.Contains("ws.ObjectClass = 'servicePrincipal'", m45.SqlScript);
        Assert.Contains("t.SystemType = 'EntraID'", m45.SqlScript);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = 'appOwnerOrganizationId')", m45.SqlScript);
    }
    [Fact]
    public void Migration_46_adds_the_service_plans_once_to_entra_licence_steps_that_have_mappings()
    {
        // SERVICE-PLAN-NAMES-01: a product's service plans travel on its licence rows so IdentityCenter can name a plan id.
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m46 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 45 }), m => m.Version == 46);
        Assert.Equal(46, m46.Version);
        Assert.Contains("'ServicePlans', 'ServicePlans'", m46.SqlScript);
        Assert.Contains("ws.ObjectClass = 'license'", m46.SqlScript);
        Assert.Contains("t.SystemType = 'EntraID'", m46.SqlScript);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = 'ServicePlans')", m46.SqlScript);
    }
}
