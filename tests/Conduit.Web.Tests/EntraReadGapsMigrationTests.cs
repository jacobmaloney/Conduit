using Conduit.DataAccess;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>ENTRA-READ-GAPS-01: migration 47 is the newest, and it is the only one a schema at 46 needs.</summary>
public class EntraReadGapsMigrationTests
{
    [Fact]
    public void Migration_48_is_the_one_migration_a_schema_at_47_needs()
    {
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m48 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 47 }), m => m.Version == 48);
        Assert.Equal(48, m48.Version);
        Assert.Contains("('user', 'passwordNeverExpires', 'passwordNeverExpires', ", m48.SqlScript);
        Assert.Contains("('group', 'membershipRule', 'membershipRule', ", m48.SqlScript);
    }

    // ENTRA-LEAVE-DATE-01: 49 is the newest, the only one a schema at 48 needs, and it maps the three new user fields.
    [Fact]
    public void Migration_49_is_the_one_migration_a_schema_at_48_needs()
    {
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m49 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 48 }), m => m.Version == 49);
        Assert.Equal(49, m49.Version);
        Assert.Contains("('user', 'employeeLeaveDateTime', 'employeeLeaveDateTime', 1)", m49.SqlScript);
        Assert.Contains("('user', 'customSecurityAttributes', 'customSecurityAttributes', 2)", m49.SqlScript);
        Assert.Contains("('user', 'customSecurityAttributeCount', 'customSecurityAttributeCount', 3)", m49.SqlScript);
        Assert.Contains("WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source)", m49.SqlScript);
    }

    // AZURE-IDENTITY-CERT-01: 50 is the newest, the only one a schema at 49 needs, and it touches only Azure resource steps.
    [Fact]
    public void Migration_50_is_the_one_migration_a_schema_at_49_needs()
    {
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m50 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 49 }), m => m.Version == 50);
        Assert.Equal(50, m50.Version);
        Assert.Contains("t.SystemType = 'AzureResourceGraph'", m50.SqlScript);
        Assert.Contains("('azureresource', 'identityPrincipalId', 'identityPrincipalId', 3)", m50.SqlScript);
        Assert.Contains("('azureresource', 'certificateExpires', 'certificateExpires', 11)", m50.SqlScript);
        Assert.DoesNotContain("pfxBlob", m50.SqlScript);
        Assert.Contains("WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source)", m50.SqlScript);
    }

    // AZURE-SECURITY-SETTINGS-01: 51 is the newest, the only one a schema at 50 needs, Azure resource steps only.
    [Fact]
    public void Migration_51_is_the_one_migration_a_schema_at_50_needs()
    {
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m51 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 50 }));
        Assert.Equal(51, m51.Version);
        Assert.Contains("t.SystemType = 'AzureResourceGraph'", m51.SqlScript);
        Assert.Contains("('azureresource', 'publicNetworkAccess', 'publicNetworkAccess', 1)", m51.SqlScript);
        Assert.Contains("('azureresource', 'entraOnlyAuthentication', 'entraOnlyAuthentication', 14)", m51.SqlScript);
        Assert.Contains("WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source)", m51.SqlScript);
    }

    [Fact]
    public void Migration_47_is_the_one_migration_a_schema_at_46_needs()
    {
        var migrator = new DatabaseMigrator("Server=offline;Database=offline;", NullLogger<DatabaseMigrator>.Instance);
        var m47 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 46 }), m => m.Version == 47);
        Assert.Equal(47, m47.Version);
        Assert.Contains("('device', 'deviceOwnership', 'deviceOwnership', 1)", m47.SqlScript);
        Assert.Contains("('servicePrincipal', 'description', 'Description', ", m47.SqlScript);   // lands in the column, as an application's does
    }
}
