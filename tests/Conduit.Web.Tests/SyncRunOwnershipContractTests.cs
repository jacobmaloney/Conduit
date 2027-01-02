using System.Runtime.CompilerServices;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>Source/SQL contract pins. Execution and SQL Server concurrency are separate acceptance work.</summary>
public class SyncRunOwnershipContractTests
{
    [Fact]
    public void Startup_observation_cannot_rewrite_running_owners()
    {
        var source = Read("src/Conduit.DataAccess/DatabaseInitializer.cs");
        var observe = Between(source, "private async Task ObserveRunningOwnershipAsync()", "private async Task EnsureDatabaseExistsAsync()");
        Assert.Contains("RunOwnershipUnverified", observe);
        Assert.Contains("SELECT @Running", observe);
        Assert.DoesNotContain("UPDATE ", observe);
        Assert.DoesNotContain("DELETE ", observe);
        Assert.DoesNotContain("SweepInterruptedRunsAsync", source);
    }

    /// <summary>
    /// UC009-F12 (Jacob, 2026-10-16: "conduit run looks to be stuck"): a run orphaned by a process
    /// restart is closed by a HUMAN from Sync History, never by startup. The run write is fenced on
    /// Status = 'Running', the project release goes through the owner-fenced FinishRunAsync, the page
    /// offers Stop only when this process really owns the run, and the initializer still only observes.
    /// </summary>
    [Fact]
    public void Mark_interrupted_is_an_operator_action_fenced_on_Running_and_never_a_startup_sweep()
    {
        var runs = Read("src/Conduit.DataAccess/Repositories/SyncRunRepository.cs");
        var mark = Between(runs, "public Task<int> MarkInterruptedAsync", "// ─── Logs");
        Assert.Contains("SET Status = 'Failed'", mark);
        Assert.Contains("WHERE Id = @RunId AND Status = 'Running'", mark);
        Assert.DoesNotContain("SyncProjects", mark);

        var page = Read("src/Conduit.Web/Pages/Sync/SyncHistory.razor");
        Assert.Contains("Cancellation.IsRunningHere(selectedRun.SyncProjectId, selectedRun.Id)", page);
        Assert.Contains("Cancellation.RequestCancel(selectedRun.SyncProjectId, selectedRun.Id)", page);
        Assert.Contains("RunRepo.MarkInterruptedAsync(run.Id, message)", page);
        Assert.Contains("ProjectRepo.FinishRunAsync(run.SyncProjectId, run.Id, \"Failed\")", page);
        Assert.Contains("interruptConfirm.ShowAsync(", page);
        Assert.Contains("action: \"SyncRunMarkedInterrupted\"", page);

        var initializer = Read("src/Conduit.DataAccess/DatabaseInitializer.cs");
        Assert.DoesNotContain("MarkInterruptedAsync", initializer);
        var orchestrator = Read("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs");
        Assert.DoesNotContain("MarkInterruptedAsync", orchestrator);
    }

    [Fact]
    public void Admission_cleanup_completion_and_recovery_keep_exact_owner_predicates()
    {
        var source = Read("src/Conduit.DataAccess/Repositories/SyncProjectRepository.cs");
        var admission = Between(source, "public async Task<bool> SetRunningAsync", "public Task ClearRunningAsync");
        Assert.Contains("SyncRunOwnership.RequireOwner(runId)", admission);
        Assert.Contains("LastRunId = @RunId", admission);
        Assert.Contains("WHERE Id = @ProjectId AND IsRunning = 0", admission);
        Assert.Contains("(@RequireEnabled = 0 OR IsEnabled = 1)", admission);
        var clear = Between(source, "public Task ClearRunningAsync", "public Task FinishRunAsync");
        var finish = Between(source, "public Task FinishRunAsync", "public async Task RecoverCompletedRunAsync");
        foreach (var write in new[] { clear, finish })
        {
            Assert.Contains("WHERE Id = @ProjectId AND IsRunning = 1 AND LastRunId = @OwnerRunId", write);
            Assert.DoesNotContain("LastRunId = NULL", write);
        }
        var recover = Between(source, "public async Task RecoverCompletedRunAsync", "public Task<SyncProjectScope?> GetScopeAsync");
        Assert.Contains("SyncRunOwnership.RequireRecoverable", recover);
        Assert.Contains("JOIN SyncRuns r WITH (UPDLOCK,HOLDLOCK)", recover);
        Assert.Contains("r.Id = p.LastRunId AND r.SyncProjectId = p.Id", recover);
        Assert.Contains("p.IsRunning = 1 AND p.LastRunId = @RunId", recover);
        Assert.Contains("r.Status IN @TerminalStatuses", recover);
        Assert.DoesNotContain("UPDATE SyncRuns", recover);
    }

    [Fact]
    public void Full_reset_and_checkpoint_require_owner_at_the_write_boundary()
    {
        var reset = Between(Read("src/Conduit.DataAccess/Repositories/SyncProjectRepository.cs"),
            "public async Task ResetForFullSyncAsync", "public async Task<Guid> CloneAsync");
        Assert.Contains("SyncProjects WITH (UPDLOCK,HOLDLOCK)", reset);
        Assert.Contains("IsRunning = 1 AND LastRunId = @OwnerRunId", reset);
        Assert.True(reset.IndexOf("if (owns != 1)", StringComparison.Ordinal) < reset.IndexOf("UPDATE s", StringComparison.Ordinal));
        var checkpoint = Between(Read("src/Conduit.DataAccess/Repositories/WorkflowRepository.cs"),
            "public async Task SetStepCursorAsync", "public async Task ReorderStepsAsync");
        Assert.Contains("p.IsRunning = 1 AND p.LastRunId = @OwnerRunId", checkpoint);
        Assert.Contains("s.Id = @StepId AND p.Id = @ProjectId", checkpoint);
        Assert.Contains("RunOwnershipLost", checkpoint);
        var legacy = Between(Read("src/Conduit.DataAccess/Repositories/SyncRunRepository.cs"),
            "public async Task SetCursorAsync", "public Task<SyncRun?> GetByIdAsync");
        Assert.Contains("r.Id = @RunId AND p.Id = @ProjectId", legacy);
        Assert.Contains("p.IsRunning = 1 AND p.LastRunId = @RunId", legacy);
        Assert.Contains("RunOwnershipLost", legacy);
    }

    [Fact]
    public void Preclaimed_execution_checks_persisted_owner_before_run_creation_or_connector_execution()
    {
        var execute = Between(Read("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs"),
            "public async Task<Guid> ExecuteAsync", "private async Task<Guid> RunCoreAsync");
        var guard = execute.IndexOf("SyncRunOwnership.RequireCurrentOwner(project, runId)", StringComparison.Ordinal);
        Assert.True(guard > execute.IndexOf("_projectRepo.GetByIdAsync", StringComparison.Ordinal));
        Assert.True(guard < execute.IndexOf("_runRepo.CreateAsync", StringComparison.Ordinal));
        Assert.True(guard < execute.IndexOf("RunCoreAsync(project, run, runToken, partition)", StringComparison.Ordinal));   // SPLIT-ENUM-01: the partition rides along; the owner check still comes first
        Assert.Contains("Id = runId", execute);
        Assert.DoesNotContain("StampLastRunIdAsync", execute);
        Assert.Contains("_cancellation.Unregister(project.Id, run.Id)", execute);
    }

    [Fact]
    public void History_cancellation_uses_run_identity_and_recovery_does_not_rewrite_history()
    {
        var history = Read("src/Conduit.Web/Pages/Sync/ProcessingCenter.razor");
        Assert.Contains("IsRunningHere(r.SyncProjectId, r.Id)", history);
        Assert.Contains("RequestCancel(run.SyncProjectId, run.Id)", history);
        var page = Read("src/Conduit.Web/Pages/Sync/SyncProjects.razor");
        var recovery = Between(page, "private async Task ForceReleaseConfirmed()", "private void ShowCopyTemplateModal()");
        Assert.Contains("RecoverCompletedRunAsync(projectId, expectedOwner)", recovery);
        Assert.DoesNotContain("RunRepo.FinishAsync", recovery);
        Assert.Contains("selectedProject.LastRunId == ownerRunId", page);
    }

    [Fact]
    public void Automatic_admission_rechecks_enabled_while_manual_runs_may_still_run_a_disabled_project()
    {
        // Renamed from "...without_changing_manual_policy". Manual policy DID change, deliberately:
        // every surface now refuses a deactivated Connected System. What has NOT changed, and is
        // what this still guards, is that a manual caller may run a DISABLED project — a disabled
        // schedule means "not on a cadence", which an operator is allowed to override by hand.
        var automatic = new[]
        {
            "src/Conduit.Sync/Orchestration/ScheduledSyncRunnerJob.cs",
            "src/Conduit.Web/Services/SqlDiscoveryRunner.cs",
            "src/Conduit.Web/Services/IcSyncProjectJobRunner.cs",
        };
        foreach (var path in automatic)
            Assert.Contains("requireEnabled: true", Read(path));

        foreach (var path in new[] { "src/Conduit.Web/Controllers/ApiV1SyncRunsController.cs",
            "src/Conduit.Web/Pages/Sync/SyncProjects.razor", "src/Conduit.Web/Pages/Sync/ScheduleManager.razor" })
        {
            var source = Read(path);
            // No requireEnabled on the manual surfaces: running a disabled project by hand is allowed.
            Assert.DoesNotContain("requireEnabled: true", source);
            // Owner-fenced dispatch and release are unchanged by the admission rework.
            Assert.Contains("claimedRunId: ownerRunId", source);
            Assert.Contains("ClearRunningAsync(projectId, ownerRunId)", source);
            Assert.DoesNotContain("SetRunningAsync(projectId, Guid.Empty)", source);
        }
    }

    private static string Between(string source, string start, string end)
    {
        var first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, start);
        var last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last > first, end);
        return source[first..last];
    }

    /// <summary>
    /// RUN-NO-OWNER-SHOWN-01 (2027-01-01): a restart killed an hourly sync and the lists went on showing it as a
    /// turning "Running" for two days. A project marked running that this process is not running, past the time a
    /// start takes, is shown as such with the way to its run. It is only shown: nothing is released by it.
    /// </summary>
    [Fact]
    public void A_run_no_process_here_is_running_is_told_apart_from_work_in_progress()
    {
        var registry = new Conduit.Sync.Orchestration.SyncCancellationRegistry();
        var now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var run = Guid.NewGuid();
        var project = new Conduit.Core.SyncModels.SyncProject { Id = Guid.NewGuid(), IsRunning = true, LastRunId = run, LastRunAt = now.AddDays(-2) };

        Assert.True(registry.NoOwnerHere(project, now));

        project.LastRunAt = now.AddSeconds(-30);                       // just admitted: it may not have registered yet
        Assert.False(registry.NoOwnerHere(project, now));

        project.LastRunAt = now.AddDays(-2);
        registry.Register(project.Id, run, CancellationToken.None);    // this process is running it
        Assert.False(registry.NoOwnerHere(project, now));
        registry.Unregister(project.Id, run);

        registry.Register(project.Id, Guid.NewGuid(), CancellationToken.None);   // a different run of the project is not this one
        Assert.True(registry.NoOwnerHere(project, now));

        project.IsRunning = false;
        Assert.False(registry.NoOwnerHere(project, now));
    }

    [Fact]
    public void The_lists_show_an_unowned_run_and_lead_to_it_without_changing_it()
    {
        var registry = Read("src/Conduit.Sync/Orchestration/SyncCancellationRegistry.cs");
        var rule = Between(registry, "public bool NoOwnerHere(", "public bool IsRunningHere(Guid projectId, Guid runId)");
        Assert.DoesNotContain("Cancel", rule);                          // an observation: it signals nothing
        foreach (var page in new[] { "src/Conduit.Web/Pages/Sync/ScheduleManager.razor", "src/Conduit.Web/Pages/Sync/SyncProjects.razor" })
        {
            var markup = Read(page);
            Assert.Contains("CancellationRegistry.NoOwnerHere(", markup);
            Assert.Contains("sync-history/{", markup);                  // the run, where an operator closes it
            // The unowned case is asked before the running one, or the turning "Running" wins again.
            Assert.True(markup.IndexOf("NoOwnerHere(", StringComparison.Ordinal) < markup.IndexOf("Text=\"Running\"", StringComparison.Ordinal), page);
        }
    }

    /// <summary>
    /// EVENT-LOG-NO-REMOVAL-01 (2027-01-01): the directory audit log is read over a window of days, as the sign-in log
    /// is. Its aged-out events were counted as removed records, so the daily tenant sync held 881 of 992 "removals"
    /// and ended partial every day. No removal is computed for a class of events.
    /// </summary>
    [Theory]
    [InlineData("signinlog", true)]
    [InlineData("directoryaudit", true)]
    [InlineData("DirectoryAudit", true)]
    [InlineData("graph.messagecenter", true)]      // EVENT-LOG-NO-REMOVAL-02: what Microsoft publishes and retires itself
    [InlineData("graph.serviceissues", true)]
    [InlineData("graph.securityalerts", true)]
    [InlineData("graph.securityincidents", true)]
    [InlineData("graph.securescores", true)]
    [InlineData("graph.servicehealth", false)]     // the state of each service, not a dated entry
    [InlineData("graph.deletedusers", false)]      // leaving the recycle bin is a real change
    [InlineData("user", false)]
    [InlineData("group", false)]
    [InlineData("riskyuser", false)]     // a state per person, not an event: a person no longer risky is a real change
    [InlineData(null, false)]
    public void Event_logs_age_out_and_are_never_counted_as_removed(string? objectClass, bool agesOut)
    {
        Assert.Equal(agesOut, Conduit.Sync.Orchestration.EventLogClasses.AgesOutAtSource(objectClass));
        var pump = Read("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs");
        var veto = Between(pump, "EventLogClasses.AgesOutAtSource(objectClass)", "var deleteDetectionOn = tombstoneSink is not null;");
        Assert.Contains("tombstoneSink = null;", veto);   // the veto is applied before removal detection is decided
    }

    /// <summary>
    /// NOTHING-UPSTREAM-01 (2027-01-01): the daily tenant sync warned "needs a Mapping step before it" on every day
    /// no group had changed, with the Mapping step right above it in the log. Read nothing is not a fault.
    /// </summary>
    [Fact]
    public void A_step_with_nothing_to_work_on_says_which_of_the_two_cases_it_is()
    {
        Assert.Equal("Warning", Conduit.Sync.Orchestration.NothingUpstream.Level<string>(null));
        Assert.Contains("has no Mapping step before it", Conduit.Sync.Orchestration.NothingUpstream.Say<string>("Lookup step 'Owners'", null));

        var readNothing = new List<string>();
        Assert.Equal("Info", Conduit.Sync.Orchestration.NothingUpstream.Level(readNothing));
        var said = Conduit.Sync.Orchestration.NothingUpstream.Say("Lookup step 'Owners'", readNothing);
        Assert.Contains("read nothing this run", said);
        Assert.DoesNotContain("Skipped", said);              // nothing was passed over: there was nothing

        var pump = Read("src/Conduit.Sync/Orchestration/SyncProjectOrchestrator.cs");
        Assert.DoesNotContain("has no upstream batch", pump);   // every such step goes through the one wording
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(pump, "await LogNothingUpstreamAsync\\(").Count);
    }

    private static string Read(string relative, [CallerFilePath] string file = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../..", relative)));
}
