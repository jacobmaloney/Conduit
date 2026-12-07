using System.Runtime.CompilerServices;
using Conduit.Sync.Orchestration;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// FULL-SYNC-STEP-HASH-01 (lab, 2026-12-06): a full sync of the user class reread 174 employees and skipped all 174 as
/// unchanged, because a step scoped to part of a class keeps its skip-unchanged memory under its own key and the reset
/// cleared only the rows keyed by the class name. The reset clears the scoped steps of the class too.
/// </summary>
public class FullSyncResetTests
{
    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    [Fact]
    public void The_reset_clears_the_keys_of_the_scoped_steps_of_the_class()
    {
        var repo = File.ReadAllText(RepoFile(Path.Combine("src", "Conduit.DataAccess", "Repositories", "SyncProjectRepository.cs"))).Replace("\r\n", "\n");
        var reset = repo.Substring(repo.IndexOf("public async Task ResetForFullSyncAsync", StringComparison.Ordinal));
        reset = reset.Substring(0, reset.IndexOf("tx.Commit();", StringComparison.Ordinal));
        Assert.Contains("SELECT 'step:' + LOWER(REPLACE(CONVERT(varchar(36), s.Id), '-', ''))", reset);
        Assert.Contains("AND LOWER(LTRIM(RTRIM(s.ObjectClass))) = @ObjectClass));", reset);
        Assert.Contains("WHERE w.SyncProjectId = @ProjectId", reset);   // only this project's steps
    }

    [Fact]
    public void The_key_the_reset_builds_in_SQL_is_the_key_the_run_writes()
    {
        // SQL: 'step:' + the id, lower case, no dashes. The run: HashScopeKey with the step id.
        var id = Guid.Parse("8053254E-855F-4C69-AE56-4A7AD884801C");
        var fromSql = "step:" + id.ToString("D").ToUpperInvariant().Replace("-", string.Empty).ToLowerInvariant();
        Assert.Equal(fromSql, SyncProjectOrchestrator.HashScopeKey("user", id));
        Assert.Equal("user", SyncProjectOrchestrator.HashScopeKey("user", null));
    }
}
