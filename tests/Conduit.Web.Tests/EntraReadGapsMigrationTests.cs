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
        var m48 = Assert.Single(migrator.GetRequiredMigrations(new SchemaAnalysisResult { CurrentVersion = 47 }));
        Assert.Equal(48, m48.Version);
        Assert.Contains("('user', 'passwordNeverExpires', 'passwordNeverExpires', ", m48.SqlScript);
        Assert.Contains("('group', 'membershipRule', 'membershipRule', ", m48.SqlScript);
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
