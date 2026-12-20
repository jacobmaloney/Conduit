using Conduit.Sync.Connectors;
using Conduit.Sync.Orchestration;
using Xunit;

namespace Conduit.Connectors.IdentityCenter.Tests;

public class SyncRunIntegrityTests
{
    [Theory]
    [InlineData(false, "Failed")]
    [InlineData(true, "PartialSuccess")]
    public void Required_step_exception_is_counted_and_cannot_finish_green(bool priorSuccess, string expected)
    {
        var progress = new SyncRunProgress();
        if (priorSuccess) progress.Add(new(3, 0, 3, 0, 0, 0), true, true, null);
        progress.Add(SyncStepDelta.Exception, false, false, "Required lookup threw.");
        var result = progress.Complete();
        Assert.Equal(expected, result.Status);
        Assert.Equal("Required lookup threw.", result.ErrorMessage);
        Assert.Equal(1, progress.Failed);
        Assert.Equal(1, progress.FailedSteps);
    }

    // SPLIT-ENUM-01: a whole read of 0 objects is a misread source; a container read of 0 objects is an empty container.
    [Theory]
    [InlineData(false, "Failed")]
    [InlineData(true, "Succeeded")]
    public void A_zero_record_read_fails_a_whole_run_and_passes_a_container_run(bool partialRead, string expected)
    {
        var progress = new SyncRunProgress { PartialRead = partialRead };
        progress.Add(new(0, 0, 0, 0, 0, 0), true, false, null);
        var result = progress.Complete();
        Assert.Equal(expected, result.Status);
        if (partialRead) Assert.Null(result.ErrorMessage);
        else Assert.Contains("returned 0 objects", result.ErrorMessage);
    }

    // PARTIAL-RUN-01: 192 of 195 rows applied, 3 refused by name, is a partial run, not a failed one; a step where every
    // object failed still fails the run.
    [Theory]
    [InlineData(195, 0, 192, 3, "PartialSuccess")]
    [InlineData(3, 0, 0, 3, "Failed")]
    [InlineData(195, 0, 195, 0, "Succeeded")]
    public void A_step_with_some_objects_refused_is_partial(int read, int created, int updated, int failed, string expected)
    {
        var progress = new SyncRunProgress();
        progress.Add(new(read, created, updated, 0, failed, 0), true, false, failed > 0 ? "Step 'user upsert' [Mapping] reported 3 failure(s)." : null);
        Assert.Equal(expected, progress.Complete().Status);
    }

    // UNRUNNABLE-STEP-01 (lab test 2026-12-19): a project whose only step was skipped read and wrote nothing and still
    // reported Succeeded. A run where every step was skipped fails, saying so.
    [Fact]
    public void A_run_where_every_step_was_skipped_fails_with_the_reason()
    {
        var progress = new SyncRunProgress();
        progress.Add(new(0, 0, 0, 1, 0, 0), false, false, null);
        progress.Add(new(0, 0, 0, 1, 0, 0), false, false, null);
        var result = progress.Complete();
        Assert.Equal("Failed", result.Status);
        Assert.Contains("Every step of this run was skipped", result.ErrorMessage);

        // A skipped marker step beside a step that read rows changes nothing.
        var normal = new SyncRunProgress();
        normal.Add(new(45, 0, 0, 45, 0, 0), true, false, null);
        normal.Add(new(0, 0, 0, 1, 0, 0), false, false, null);
        Assert.Equal("Succeeded", normal.Complete().Status);
    }

    [Fact]
    public void A_step_this_job_server_does_not_run_fails_the_run_by_name_and_its_reasons_are_logged()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Sync", "Orchestration", "SyncProjectOrchestrator.cs")).Replace("\r\n", "\n");
        Assert.Contains("_                                    => StepResult.NotRunHere(step.Name, step.StepType)", source);
        Assert.DoesNotContain("Unknown StepType", source);
        Assert.Contains("is a {stepType} step, which this job server does not run, so nothing was read or written.", source);
        Assert.Contains("await Log(run.Id, \"Info\", $\"  Step '{step.Name}' skipped: {skipReason}\");", source);
        Assert.Contains("await Log(run.Id, \"Error\", $\"  Step '{step.Name}': {stepError}\");", source);
        Assert.DoesNotContain("public static StepResult Skipped(string _)", source);

        // The failed step fails the run with its own sentence.
        var progress = new SyncRunProgress();
        progress.Add(new(0, 0, 0, 0, 1, 0), false, false, "Step 'Import Identities from Conduit' is a HRImport step, which this job server does not run, so nothing was read or written.");
        var result = progress.Complete();
        Assert.Equal("Failed", result.Status);
        Assert.Contains("HRImport step, which this job server does not run", result.ErrorMessage);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [Theory]
    [InlineData(false, "Failed")]
    [InlineData(true, "Succeeded")]
    public void Empty_delta_is_success_but_empty_full_read_retains_existing_failure_policy(bool incremental, string expected)
    {
        var progress = new SyncRunProgress();
        progress.Add(default, true, incremental, null);
        Assert.Equal(expected, progress.Complete().Status);
    }

    [Theory]
    [InlineData(false, 0, 0)] // capped/incomplete delta
    [InlineData(true, 1, 0)]  // failed tombstone or membership
    [InlineData(true, 0, 1)]  // submitted async effect has not completed
    public async Task Unfinished_mapping_keeps_all_prior_checkpoints(bool complete, int failed, int pending)
    {
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var saved = new Dictionary<Guid, string> { [first] = "old-1", [second] = "old-2" };
        var checkpoints = new SyncCheckpointBuffer();
        Assert.True(checkpoints.Offer(first, new() { Token = "new-1" }, true, 0));
        Assert.False(checkpoints.Offer(second, new() { Token = "new-2" }, complete, failed, pending));
        await checkpoints.CommitAsync(true, Persist, default);
        Assert.Equal("old-1", saved[first]); Assert.Equal("old-2", saved[second]);
        Task Persist(Guid id, SyncCursor cursor) { saved[id] = cursor.Token; return Task.CompletedTask; }
    }

    [Fact]
    public async Task Dependent_failure_keeps_mapping_cursor_and_successful_replay_commits()
    {
        var step = Guid.NewGuid(); var saved = "prior"; var writes = 0;
        Task Persist(Guid _, SyncCursor cursor) { saved = cursor.Token; writes++; return Task.CompletedTask; }
        var firstAttempt = new SyncCheckpointBuffer();
        Assert.True(firstAttempt.Offer(step, new() { Token = "after-read" }, true, 0));
        Assert.Equal("prior", saved); // completing Mapping alone never persists
        var progress = new SyncRunProgress();
        progress.Add(new(1, 0, 1, 0, 0, 0), true, true, null);
        progress.Add(SyncStepDelta.Exception, false, false, "Dependent creation failed.");
        await firstAttempt.CommitAsync(progress.Complete().Status == "Succeeded", Persist, default);
        Assert.Equal("prior", saved); Assert.Equal(0, writes);

        // A new attempt begins from the still-durable prior cursor.
        var replay = new SyncCheckpointBuffer();
        Assert.True(replay.Offer(step, new() { Token = "after-read" }, true, 0));
        await replay.CommitAsync(true, Persist, default);
        Assert.Equal("after-read", saved); Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Cancellation_before_commit_leaves_the_durable_cursor_unchanged()
    {
        var checkpoints = new SyncCheckpointBuffer(); var writes = 0;
        checkpoints.Offer(Guid.NewGuid(), new() { Token = "new" }, true, 0);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkpoints.CommitAsync(true,
            (_, _) => { writes++; return Task.CompletedTask; }, cancelled.Token));
        Assert.Equal(0, writes);
    }
}
