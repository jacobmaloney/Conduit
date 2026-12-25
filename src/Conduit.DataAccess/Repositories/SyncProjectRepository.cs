using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Conduit.Core.SyncModels;

namespace Conduit.DataAccess.Repositories;

/// <summary>
/// CRUD over SyncProjects + the per-project SyncProjectScope. Dapper, matches
/// the Conduit data-access convention (one repo per aggregate, no service layer
/// between repo and caller).
/// </summary>
public class SyncProjectRepository : BaseRepository
{
    public SyncProjectRepository(DatabaseConfig config) : base(config) { }

    public async Task<List<SyncProject>> GetAllAsync()
    {
        var rows = await QueryAsync<SyncProject>("SELECT * FROM SyncProjects ORDER BY Name");
        return rows.ToList();
    }

    public Task<SyncProject?> GetByIdAsync(Guid id) =>
        QuerySingleOrDefaultAsync<SyncProject>("SELECT * FROM SyncProjects WHERE Id = @Id", new { Id = id });

    /// <summary>
    /// The scheduler's candidate read: every enabled, cron-bearing project together with whether
    /// each of its two Connected Systems is still switched on.
    ///
    /// <para>LEFT JOIN, not INNER: a project whose source or sink row has been DELETED outright must
    /// come back with that side reported inactive, rather than vanishing from the result set. A
    /// missing connection is exactly as unrunnable as a deactivated one, and the operator needs it
    /// named in the log either way.</para>
    /// </summary>
    public async Task<List<ScheduledProjectConnectionState>> GetEnabledScheduledWithConnectionStateAsync()
    {
        // A flat row that IS a SyncProject plus the two joined flags, so Dapper maps the whole shape
        // in one pass. Multi-map would need a splitOn seam and a new BaseRepository overload for a
        // single caller; this needs neither, and the projection stays explicit below.
        var rows = await QueryAsync<ScheduledRow>(@"
            SELECT p.*,
                   CAST(CASE WHEN src.IsActive = 1 THEN 1 ELSE 0 END AS bit) AS SourceActive,
                   CAST(CASE WHEN snk.IsActive = 1 THEN 1 ELSE 0 END AS bit) AS SinkActive
              FROM SyncProjects p
              LEFT JOIN Tenants src ON src.Id = p.SourceTenantId
              LEFT JOIN Tenants snk ON snk.Id = p.SinkTenantId
             WHERE p.IsEnabled = 1
               AND p.CronSchedule IS NOT NULL
               AND LEN(p.CronSchedule) > 0");
        return rows
            .Select(r => new ScheduledProjectConnectionState(r, r.SourceActive, r.SinkActive))
            .ToList();
    }

    /// <summary>Query shape only: SyncProject plus the two joined connection flags.</summary>
    private sealed class ScheduledRow : SyncProject
    {
        public bool SourceActive { get; set; }
        public bool SinkActive { get; set; }
    }

    public async Task<List<SyncProject>> GetEnabledScheduledAsync()
    {
        var rows = await QueryAsync<SyncProject>(@"
            SELECT * FROM SyncProjects
             WHERE IsEnabled = 1
               AND CronSchedule IS NOT NULL
               AND LEN(CronSchedule) > 0");
        return rows.ToList();
    }

    public async Task<SyncProject> CreateAsync(SyncProject p)
    {
        if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
        p.CreatedAt = DateTime.UtcNow;
        p.LastModified = p.CreatedAt;

        const string sql = @"
            INSERT INTO SyncProjects
                (Id, WorkspaceId, Name, Description, SourceTenantId, SinkTenantId, ObjectClass,
                 SourceCredentialName, SinkCredentialName, SourceTable, SinkTable, TargetContainer,
                 CronSchedule, IsEnabled, IsRunning, SkipUnchanged, LastRunAt, LastRunStatus, LastRunId,
                 NextScheduledRunAt, TotalRuns, SuccessfulRuns, FailedRuns, CreatedAt, LastModified)
            VALUES
                (@Id, @WorkspaceId, @Name, @Description, @SourceTenantId, @SinkTenantId, @ObjectClass,
                 @SourceCredentialName, @SinkCredentialName, @SourceTable, @SinkTable, @TargetContainer,
                 @CronSchedule, @IsEnabled, @IsRunning, @SkipUnchanged, @LastRunAt, @LastRunStatus, @LastRunId,
                 @NextScheduledRunAt, @TotalRuns, @SuccessfulRuns, @FailedRuns, @CreatedAt, @LastModified);";
        await ExecuteAsync(sql, p);
        return p;
    }

    public async Task<bool> UpdateAsync(SyncProject p)
    {
        p.LastModified = DateTime.UtcNow;

        const string sql = @"
            UPDATE SyncProjects
               SET Name = @Name,
                   Description = @Description,
                   SourceTenantId = @SourceTenantId,
                   SinkTenantId = @SinkTenantId,
                   ObjectClass = @ObjectClass,
                   SourceCredentialName = @SourceCredentialName,
                   SinkCredentialName = @SinkCredentialName,
                   SourceTable = @SourceTable,
                   SinkTable = @SinkTable,
                   TargetContainer = @TargetContainer,
                   CronSchedule = @CronSchedule,
                   IsEnabled = @IsEnabled,
                   SkipUnchanged = @SkipUnchanged,
                   LastModified = @LastModified
             WHERE Id = @Id;";
        var rows = await ExecuteAsync(sql, p);
        return rows > 0;
    }

    /// <summary>
    /// Resets incremental and skip-unchanged state so the next execution rereads and
    /// rewrites either one object class or the entire project. The caller must claim
    /// the project's single-run flag first, preventing a scheduler/manual run from
    /// advancing a cursor between this reset and execution.
    /// </summary>
    public async Task ResetForFullSyncAsync(Guid projectId, Guid sinkTenantId, string? objectClass, Guid ownerRunId)
    {
        SyncRunOwnership.RequireOwner(ownerRunId);
        var canonicalClass = string.IsNullOrWhiteSpace(objectClass)
            ? null
            : objectClass.Trim().ToLowerInvariant();

        using var conn = CreateConnection();
        using var tx = conn.BeginTransaction();
        try
        {
            var owns = await conn.ExecuteScalarAsync<int>(@"
                SELECT COUNT(*) FROM SyncProjects WITH (UPDLOCK,HOLDLOCK)
                 WHERE Id = @ProjectId AND IsRunning = 1 AND LastRunId = @OwnerRunId;",
                new { ProjectId = projectId, OwnerRunId = ownerRunId }, tx);
            if (owns != 1)
                throw new SyncRunOwnershipException("RunOwnershipLost", "Full-sync state was not reset because this run no longer owns the project.");
            await conn.ExecuteAsync(@"
                UPDATE s
                   SET s.IncrementalCursor = NULL,
                       s.CursorUpdatedAt = NULL
                  FROM WorkflowSteps s
                  JOIN Workflows w ON w.Id = s.WorkflowId
                 WHERE w.SyncProjectId = @ProjectId
                   AND (@ObjectClass IS NULL OR LOWER(LTRIM(RTRIM(s.ObjectClass))) = @ObjectClass);

                -- FULL-SYNC-STEP-HASH-01 (lab, 2026-12-06): a step scoped to part of a class keeps its skip-unchanged
                -- memory under its own key, 'step:' + the step id without dashes (SyncProjectOrchestrator.HashScopeKey).
                -- A full sync of one class cleared only the rows keyed by the class name, so a scoped step of that
                -- class reread its 174 users and skipped all 174 as unchanged. Those keys are cleared with the class.
                -- REMOVAL-HOLD-01: cleared by making every saved fingerprint untrusted, not by deleting the rows. The
                -- rows are also the list of earlier records delete detection compares with: deleting them made the next
                -- run blind to every departure of the class, and ended a held removal for good without a word.
                UPDATE SinkRecordHashes SET ContentHash = '--------------------------------------------'
                 WHERE SyncProjectId = @ProjectId
                   AND SinkTenantId = @SinkTenantId
                   AND (@ObjectClass IS NULL OR ObjectClass = @ObjectClass OR ObjectClass IS NULL
                        OR ObjectClass IN (
                            SELECT 'step:' + LOWER(REPLACE(CONVERT(varchar(36), s.Id), '-', ''))
                              FROM WorkflowSteps s
                              JOIN Workflows w ON w.Id = s.WorkflowId
                             WHERE w.SyncProjectId = @ProjectId
                               AND LOWER(LTRIM(RTRIM(s.ObjectClass))) = @ObjectClass));",
                new { ProjectId = projectId, SinkTenantId = sinkTenantId, ObjectClass = canonicalClass }, tx);
            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Clones a sync project as a brand-new project under <paramref name="newName"/>,
    /// mirroring IC's "Copy Template" action. Deep-copies the config — project row,
    /// project-level scope, project-level (legacy) attribute mappings, AND the full
    /// Phase-7 workflow tree (Workflows → WorkflowSteps → per-step mappings → per-step
    /// scopes) — every row re-keyed with a fresh Guid. The clone is created
    /// <b>Disabled, unscheduled, never-run</b> (run history + counters are NOT copied)
    /// so it cannot fire until the operator reviews it. The whole copy runs in one
    /// transaction so a half-cloned project can never be left behind.
    /// Returns the new project's Id.
    /// </summary>
    public async Task<Guid> CloneAsync(Guid sourceProjectId, string newName)
    {
        using var conn = CreateConnection();
        using var tx = conn.BeginTransaction();
        try
        {
            var source = await conn.QuerySingleOrDefaultAsync<SyncProject>(
                "SELECT * FROM SyncProjects WHERE Id = @Id", new { Id = sourceProjectId }, tx);
            if (source is null)
                throw new InvalidOperationException($"SyncProject {sourceProjectId} not found.");

            var now = DateTime.UtcNow;
            var newId = Guid.NewGuid();

            // 1) The project row. New identity; disabled + unscheduled + zeroed run
            //    state so the clone is inert until the operator enables it.
            await conn.ExecuteAsync(@"
                INSERT INTO SyncProjects
                    (Id, WorkspaceId, Name, Description, SourceTenantId, SinkTenantId, ObjectClass,
                     SourceCredentialName, SinkCredentialName, SourceTable, SinkTable,
                     CronSchedule, IsEnabled, IsRunning, SkipUnchanged, LastRunAt, LastRunStatus, LastRunId,
                     NextScheduledRunAt, TotalRuns, SuccessfulRuns, FailedRuns, CreatedAt, LastModified)
                VALUES
                    (@Id, @WorkspaceId, @Name, @Description, @SourceTenantId, @SinkTenantId, @ObjectClass,
                     @SourceCredentialName, @SinkCredentialName, @SourceTable, @SinkTable,
                     NULL, 0, 0, @SkipUnchanged, NULL, NULL, NULL,
                     NULL, 0, 0, 0, @CreatedAt, @LastModified);",
                new
                {
                    Id = newId,
                    source.WorkspaceId,
                    Name = newName,
                    source.Description,
                    source.SourceTenantId,
                    source.SinkTenantId,
                    source.ObjectClass,
                    source.SourceCredentialName,
                    source.SinkCredentialName,
                    source.SourceTable,
                    source.SinkTable,
                    source.SkipUnchanged,
                    CreatedAt = now,
                    LastModified = now
                }, tx);

            // 2) Project-level scope (WorkflowStepId IS NULL).
            var projectScope = await conn.QuerySingleOrDefaultAsync<SyncProjectScope>(
                "SELECT * FROM SyncProjectScopes WHERE SyncProjectId = @Id AND WorkflowStepId IS NULL",
                new { Id = sourceProjectId }, tx);
            if (projectScope is not null)
            {
                await conn.ExecuteAsync(@"
                    INSERT INTO SyncProjectScopes
                        (Id, SyncProjectId, WorkflowStepId, BaseDN, IncludedBaseDNs, ExcludedBaseDNs, LdapFilter, QueryExpression, PageSize, MaxObjects, IncludeDeleted, CreatedAt, LastModified)
                    VALUES
                        (@Id, @SyncProjectId, NULL, @BaseDN, @IncludedBaseDNs, @ExcludedBaseDNs, @LdapFilter, @QueryExpression, @PageSize, @MaxObjects, @IncludeDeleted, @CreatedAt, @LastModified);",
                    new
                    {
                        Id = Guid.NewGuid(),
                        SyncProjectId = newId,
                        projectScope.BaseDN,
                        projectScope.IncludedBaseDNs,
                        projectScope.ExcludedBaseDNs,
                        projectScope.LdapFilter,
                        projectScope.QueryExpression,
                        projectScope.PageSize,
                        projectScope.MaxObjects,
                        projectScope.IncludeDeleted,
                        CreatedAt = now,
                        LastModified = now
                    }, tx);
            }

            // 3) Project-level (legacy) mappings (WorkflowStepId IS NULL).
            var projectMappings = (await conn.QueryAsync<AttributeMapping>(
                "SELECT * FROM AttributeMappings WHERE SyncProjectId = @Id AND WorkflowStepId IS NULL ORDER BY SortOrder, SinkAttribute",
                new { Id = sourceProjectId }, tx)).ToList();
            foreach (var m in projectMappings)
            {
                await conn.ExecuteAsync(@"
                    INSERT INTO AttributeMappings
                        (Id, SyncProjectId, WorkflowStepId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder)
                    VALUES
                        (@Id, @SyncProjectId, NULL, @SourceAttribute, @SinkAttribute, @TransformExpr, @IsRequired, @SortOrder);",
                    new
                    {
                        Id = Guid.NewGuid(),
                        SyncProjectId = newId,
                        m.SourceAttribute,
                        m.SinkAttribute,
                        m.TransformExpr,
                        m.IsRequired,
                        m.SortOrder
                    }, tx);
            }

            // 4) Workflow tree. Each old WorkflowStep.Id → new id so per-step
            //    mappings + scopes can be re-pointed.
            var workflows = (await conn.QueryAsync<Workflow>(
                "SELECT * FROM Workflows WHERE SyncProjectId = @Id ORDER BY Ordinal, Name",
                new { Id = sourceProjectId }, tx)).ToList();

            foreach (var wf in workflows)
            {
                var newWorkflowId = Guid.NewGuid();
                await conn.ExecuteAsync(@"
                    INSERT INTO Workflows (Id, SyncProjectId, Name, Description, Ordinal, Enabled, CreatedAt, ModifiedAt)
                    VALUES (@Id, @SyncProjectId, @Name, @Description, @Ordinal, @Enabled, @CreatedAt, @ModifiedAt);",
                    new
                    {
                        Id = newWorkflowId,
                        SyncProjectId = newId,
                        wf.Name,
                        wf.Description,
                        wf.Ordinal,
                        wf.Enabled,
                        CreatedAt = now,
                        ModifiedAt = now
                    }, tx);

                var steps = (await conn.QueryAsync<WorkflowStep>(
                    "SELECT * FROM WorkflowSteps WHERE WorkflowId = @Id ORDER BY Ordinal, Name",
                    new { Id = wf.Id }, tx)).ToList();

                foreach (var step in steps)
                {
                    var newStepId = Guid.NewGuid();
                    await conn.ExecuteAsync(@"
                        INSERT INTO WorkflowSteps (Id, WorkflowId, Name, StepType, Ordinal, Enabled, Configuration, CreatedAt, ModifiedAt)
                        VALUES (@Id, @WorkflowId, @Name, @StepType, @Ordinal, @Enabled, @Configuration, @CreatedAt, @ModifiedAt);",
                        new
                        {
                            Id = newStepId,
                            WorkflowId = newWorkflowId,
                            step.Name,
                            step.StepType,
                            step.Ordinal,
                            step.Enabled,
                            step.Configuration,
                            CreatedAt = now,
                            ModifiedAt = now
                        }, tx);

                    // Per-step mappings.
                    var stepMappings = (await conn.QueryAsync<AttributeMapping>(
                        "SELECT * FROM AttributeMappings WHERE WorkflowStepId = @Id ORDER BY SortOrder, SinkAttribute",
                        new { Id = step.Id }, tx)).ToList();
                    foreach (var m in stepMappings)
                    {
                        await conn.ExecuteAsync(@"
                            INSERT INTO AttributeMappings
                                (Id, SyncProjectId, WorkflowStepId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder)
                            VALUES
                                (@Id, @SyncProjectId, @WorkflowStepId, @SourceAttribute, @SinkAttribute, @TransformExpr, @IsRequired, @SortOrder);",
                            new
                            {
                                Id = Guid.NewGuid(),
                                SyncProjectId = newId,
                                WorkflowStepId = newStepId,
                                m.SourceAttribute,
                                m.SinkAttribute,
                                m.TransformExpr,
                                m.IsRequired,
                                m.SortOrder
                            }, tx);
                    }

                    // Per-step scope.
                    var stepScope = await conn.QuerySingleOrDefaultAsync<SyncProjectScope>(
                        "SELECT TOP 1 * FROM SyncProjectScopes WHERE WorkflowStepId = @Id",
                        new { Id = step.Id }, tx);
                    if (stepScope is not null)
                    {
                        await conn.ExecuteAsync(@"
                            INSERT INTO SyncProjectScopes
                                (Id, SyncProjectId, WorkflowStepId, BaseDN, IncludedBaseDNs, ExcludedBaseDNs, LdapFilter, QueryExpression, PageSize, MaxObjects, IncludeDeleted, CreatedAt, LastModified)
                            VALUES
                                (@Id, @SyncProjectId, @WorkflowStepId, @BaseDN, @IncludedBaseDNs, @ExcludedBaseDNs, @LdapFilter, @QueryExpression, @PageSize, @MaxObjects, @IncludeDeleted, @CreatedAt, @LastModified);",
                            new
                            {
                                Id = Guid.NewGuid(),
                                SyncProjectId = newId,
                                WorkflowStepId = newStepId,
                                stepScope.BaseDN,
                                stepScope.IncludedBaseDNs,
                                stepScope.ExcludedBaseDNs,
                                stepScope.LdapFilter,
                                stepScope.QueryExpression,
                                stepScope.PageSize,
                                stepScope.MaxObjects,
                                stepScope.IncludeDeleted,
                                CreatedAt = now,
                                LastModified = now
                            }, tx);
                    }
                }
            }

            tx.Commit();
            return newId;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public Task<int> DeleteAsync(Guid id) =>
        ExecuteAsync(@"
            DELETE FROM SyncProjectScopes WHERE SyncProjectId = @Id;
            DELETE FROM AttributeMappings WHERE SyncProjectId = @Id;
            -- Phase 7: cascade workflow tree.
            DELETE FROM WorkflowSteps     WHERE WorkflowId IN (SELECT Id FROM Workflows WHERE SyncProjectId = @Id);
            DELETE FROM Workflows         WHERE SyncProjectId = @Id;
            DELETE FROM SyncRunLogs       WHERE SyncRunId IN (SELECT Id FROM SyncRuns WHERE SyncProjectId = @Id);
            DELETE FROM SyncRuns          WHERE SyncProjectId = @Id;
            DELETE FROM SyncProjects      WHERE Id = @Id;",
            new { Id = id });

    /// <summary>
    /// Atomically admits one uniquely identified run. Manual callers may run disabled schedules.
    ///
    /// <para><paramref name="requireActiveConnections"/> re-checks, INSIDE the same statement, that
    /// both Connected Systems are still switched on. Filtering them out of the candidate read is not
    /// sufficient on its own: an operator who deactivates a connection in the seconds between that
    /// read and this claim would still get one more run into a system they had just switched off.
    /// The existing <paramref name="requireEnabled"/> guard closes the identical race for the
    /// project's own enabled flag, and this is the same guarantee for its two endpoints.</para>
    ///
    /// <para>It is a separate flag rather than being folded into <paramref name="requireEnabled"/>
    /// because the two mean different things. Disabling a project says "do not run this on a
    /// cadence", which manual callers are deliberately allowed to override; deactivating a
    /// connection says "this system is off", which is about the endpoint and not the timing. It
    /// defaults to false so no existing caller changes behaviour by accident — each one opts in.</para>
    ///
    /// <para>EXISTS also requires the connection ROW to be present, so a project pointing at a
    /// deleted Connected System refuses rather than being admitted against nothing.</para>
    /// </summary>
    public async Task<bool> SetRunningAsync(Guid projectId, Guid runId, bool requireEnabled = false,
                                            bool requireActiveConnections = false)
    {
        var outcome = await TryAdmitRunAsync(projectId, runId, requireEnabled, requireActiveConnections);
        return outcome == SyncAdmissionOutcome.Admitted;
    }

    /// <summary>
    /// The admission CAS, answering WHY rather than just whether.
    ///
    /// <para>The claim itself is still one atomic UPDATE and is the only thing that decides the
    /// outcome. The diagnosis that follows is a best-effort read of the row AFTER the refusal, taken
    /// in the same round trip: it explains a decision already made, and it is deliberately not a
    /// second gate. The state could in principle move again between the two, so the reason is a
    /// message and never an authorisation — a caller that is told RefusedAlreadyRunning still does
    /// not own the run, which is the only fact that matters for safety.</para>
    ///
    /// <para>Diagnosing rather than assuming matters because every caller previously reported the
    /// same guess. Once the claim can also refuse a disabled project or a deactivated Connected
    /// System, "a run is already in progress" sends an operator hunting a run that is not there.</para>
    /// </summary>
    public async Task<SyncAdmissionOutcome> TryAdmitRunAsync(Guid projectId, Guid runId,
        bool requireEnabled = false, bool requireActiveConnections = false)
    {
        SyncRunOwnership.RequireOwner(runId);
        var answer = await ExecuteScalarAsync<string>(@"
            UPDATE SyncProjects
               SET IsRunning = 1,
                   LastRunId = @RunId,
                   LastRunAt = SYSUTCDATETIME(),
                   LastRunStatus = 'Running',
                   TotalRuns = TotalRuns + 1,
                   LastModified = SYSUTCDATETIME()
             WHERE Id = @ProjectId AND IsRunning = 0
               AND (@RequireEnabled = 0 OR IsEnabled = 1)
               AND (@RequireActiveConnections = 0 OR (
                        EXISTS (SELECT 1 FROM Tenants src
                                 WHERE src.Id = SyncProjects.SourceTenantId AND src.IsActive = 1)
                    AND EXISTS (SELECT 1 FROM Tenants snk
                                 WHERE snk.Id = SyncProjects.SinkTenantId   AND snk.IsActive = 1)));

            IF @@ROWCOUNT > 0
                SELECT 'Admitted';
            ELSE
                SELECT CASE
                    WHEN NOT EXISTS (SELECT 1 FROM SyncProjects WHERE Id = @ProjectId)
                        THEN 'RefusedNotFound'
                    WHEN EXISTS (SELECT 1 FROM SyncProjects WHERE Id = @ProjectId AND IsRunning = 1)
                        THEN 'RefusedAlreadyRunning'
                    WHEN @RequireEnabled = 1
                         AND EXISTS (SELECT 1 FROM SyncProjects WHERE Id = @ProjectId AND IsEnabled = 0)
                        THEN 'RefusedDisabled'
                    WHEN @RequireActiveConnections = 1
                         AND EXISTS (SELECT 1 FROM SyncProjects p
                                      WHERE p.Id = @ProjectId
                                        AND (NOT EXISTS (SELECT 1 FROM Tenants src
                                                          WHERE src.Id = p.SourceTenantId AND src.IsActive = 1)
                                          OR NOT EXISTS (SELECT 1 FROM Tenants snk
                                                          WHERE snk.Id = p.SinkTenantId   AND snk.IsActive = 1)))
                        THEN 'RefusedInactiveConnection'
                    ELSE 'RefusedAlreadyRunning'
                END;",
            new { ProjectId = projectId, RunId = runId, RequireEnabled = requireEnabled,
                  RequireActiveConnections = requireActiveConnections });

        // Matched by exact token rather than Enum.TryParse, which would also accept a numeric string
        // and turn an unexpected answer into a plausible-looking outcome.
        return answer switch
        {
            "Admitted" => SyncAdmissionOutcome.Admitted,
            "RefusedNotFound" => SyncAdmissionOutcome.RefusedNotFound,
            "RefusedAlreadyRunning" => SyncAdmissionOutcome.RefusedAlreadyRunning,
            "RefusedDisabled" => SyncAdmissionOutcome.RefusedDisabled,
            "RefusedInactiveConnection" => SyncAdmissionOutcome.RefusedInactiveConnection,
            _ => throw new InvalidOperationException(
                $"SyncAdmissionOutcomeUnknown: admitting a run for project {projectId} answered "
                + $"'{answer ?? "<null>"}', which is not an outcome this repository can report. "
                + "The claim state is unknown; do not treat it as admitted."),
        };
    }

    /// <summary>Only the admission owner can release its claim; late cleanup cannot release another run.</summary>
    public Task ClearRunningAsync(Guid projectId, Guid ownerRunId)
    {
        SyncRunOwnership.RequireOwner(ownerRunId);
        return ExecuteAsync(@"
            UPDATE SyncProjects SET IsRunning = 0, LastModified = SYSUTCDATETIME()
             WHERE Id = @ProjectId AND IsRunning = 1 AND LastRunId = @OwnerRunId;",
            new { ProjectId = projectId, OwnerRunId = ownerRunId });
    }

    /// <summary>Owner-fenced terminal update; LastRunId remains available to history readers.</summary>
    public Task FinishRunAsync(Guid projectId, Guid ownerRunId, string status)
    {
        SyncRunOwnership.RequireOwner(ownerRunId);
        return ExecuteAsync(@"
            UPDATE SyncProjects
               SET IsRunning = 0,
                   LastRunStatus = @Status,
                   SuccessfulRuns = SuccessfulRuns + CASE WHEN @Status = 'Succeeded' THEN 1 ELSE 0 END,
                   FailedRuns = FailedRuns + CASE WHEN @Status = 'Failed' THEN 1 ELSE 0 END,
                   LastModified = SYSUTCDATETIME()
             WHERE Id = @ProjectId AND IsRunning = 1 AND LastRunId = @OwnerRunId;",
            new { ProjectId = projectId, OwnerRunId = ownerRunId, Status = status });
    }

    /// <summary>
    /// Repairs a flag only after the exact owner has durably finished. Running/missing
    /// owners require a future lease-based recovery mechanism, never process-local inference.
    /// </summary>
    public async Task RecoverCompletedRunAsync(Guid projectId, Guid expectedRunId)
    {
        if (expectedRunId == Guid.Empty)
            throw new SyncRunOwnershipException("RunOwnershipUnverified", "A missing admission owner cannot be recovered without proof of completion.");
        var project = await GetByIdAsync(projectId)
            ?? throw new SyncRunOwnershipException("RunOwnershipUnverified", "The project is no longer available.");
        var owner = await QuerySingleOrDefaultAsync<SyncRun>(
            "SELECT * FROM SyncRuns WHERE Id = @RunId AND SyncProjectId = @ProjectId",
            new { RunId = expectedRunId, ProjectId = projectId });
        SyncRunOwnership.RequireRecoverable(project, owner, expectedRunId);
        // Recheck the whole proof in the write itself. No history rows are rewritten.
        var rows = await ExecuteAsync(@"
            UPDATE p
               SET IsRunning = 0, LastRunStatus = r.Status,
                   SuccessfulRuns = SuccessfulRuns + CASE WHEN r.Status = 'Succeeded' THEN 1 ELSE 0 END,
                   FailedRuns = FailedRuns + CASE WHEN r.Status = 'Failed' THEN 1 ELSE 0 END,
                   LastModified = SYSUTCDATETIME()
              FROM SyncProjects p
              JOIN SyncRuns r WITH (UPDLOCK,HOLDLOCK) ON r.Id = p.LastRunId AND r.SyncProjectId = p.Id
             WHERE p.Id = @ProjectId AND p.IsRunning = 1 AND p.LastRunId = @RunId
               AND r.Status IN @TerminalStatuses;",
            new { ProjectId = projectId, RunId = expectedRunId, SyncRunOwnership.TerminalStatuses });
        if (rows != 1)
            throw new SyncRunOwnershipException("RunOwnershipUnverified", "The persisted owner changed; recovery made no change. Reload the project.");
    }

    // ─── SyncProjectScope ────────────────────────────────────────────────

    // Project-level scope ONLY (WorkflowStepId IS NULL). Per-step scope rows live in
    // the same table (Phase 7) and are owned by WorkflowRepository; without this
    // filter a multi-class project with per-step scopes returns multiple rows and
    // QuerySingleOrDefault throws ("Sequence contains more than one element") —
    // which killed the circuit on Manage-open. Mirrors UpsertScopeAsync's MERGE key.
    public Task<SyncProjectScope?> GetScopeAsync(Guid projectId) =>
        QuerySingleOrDefaultAsync<SyncProjectScope>(
            "SELECT * FROM SyncProjectScopes WHERE SyncProjectId = @Id AND WorkflowStepId IS NULL",
            new { Id = projectId });

    public async Task UpsertScopeAsync(SyncProjectScope scope)
    {
        scope.LastModified = DateTime.UtcNow;

        // SQL Server MERGE on the project-level scope (WorkflowStepId IS NULL).
        // Per-step scopes are owned by WorkflowRepository.UpsertScopeForStepAsync;
        // this method keeps the pre-Phase-7 semantics: one project-scoped row.
        const string sql = @"
            MERGE SyncProjectScopes AS tgt
            USING (SELECT @SyncProjectId AS SyncProjectId) AS src
               ON tgt.SyncProjectId = src.SyncProjectId AND tgt.WorkflowStepId IS NULL
            WHEN MATCHED THEN
                UPDATE SET BaseDN = @BaseDN,
                           IncludedBaseDNs = @IncludedBaseDNs,
                           ExcludedBaseDNs = @ExcludedBaseDNs,
                           LdapFilter = @LdapFilter,
                           QueryExpression = @QueryExpression,
                           PageSize = @PageSize,
                           MaxObjects = @MaxObjects,
                           IncludeDeleted = @IncludeDeleted,
                           LastModified = @LastModified
            WHEN NOT MATCHED THEN
                INSERT (Id, SyncProjectId, WorkflowStepId, BaseDN, IncludedBaseDNs, ExcludedBaseDNs, LdapFilter, QueryExpression, PageSize, MaxObjects, IncludeDeleted, CreatedAt, LastModified)
                VALUES (@Id, @SyncProjectId, NULL, @BaseDN, @IncludedBaseDNs, @ExcludedBaseDNs, @LdapFilter, @QueryExpression, @PageSize, @MaxObjects, @IncludeDeleted, @CreatedAt, @LastModified);";

        if (scope.Id == Guid.Empty) scope.Id = Guid.NewGuid();
        if (scope.CreatedAt == default) scope.CreatedAt = DateTime.UtcNow;
        await ExecuteAsync(sql, scope);
    }

    /// <summary>
    /// Phase 7. Returns the project-level scope (WorkflowStepId IS NULL). Per-step
    /// scopes go through <see cref="WorkflowRepository.GetScopeByStepAsync"/>.
    /// </summary>
    public Task<SyncProjectScope?> GetProjectScopeAsync(Guid projectId) =>
        QuerySingleOrDefaultAsync<SyncProjectScope>(
            "SELECT TOP 1 * FROM SyncProjectScopes WHERE SyncProjectId = @Id AND WorkflowStepId IS NULL",
            new { Id = projectId });

    // ─── AttributeMapping ────────────────────────────────────────────────

    public async Task<List<AttributeMapping>> GetMappingsAsync(Guid projectId)
    {
        // Project-level mappings ONLY (WorkflowStepId IS NULL) — the symmetric read
        // for ReplaceMappingsAsync, which deletes/re-inserts only unattached rows.
        // Without the filter, the edit form loads per-step mappings into the
        // project-level tab and Save re-inserts them as duplicated project rows.
        var rows = await QueryAsync<AttributeMapping>(@"
            SELECT * FROM AttributeMappings
             WHERE SyncProjectId = @Id AND WorkflowStepId IS NULL
             ORDER BY SortOrder, SinkAttribute",
            new { Id = projectId });
        return rows.ToList();
    }

    public async Task ReplaceMappingsAsync(Guid projectId, IEnumerable<AttributeMapping> mappings)
    {
        using var connection = CreateConnection();
        using var tx = connection.BeginTransaction();
        try
        {
            // Phase 7: project-scoped delete only touches the unattached (legacy)
            // mappings. Per-step mappings live under WorkflowSteps and are owned
            // by WorkflowRepository.ReplaceMappingsForStepAsync.
            await connection.ExecuteAsync(
                "DELETE FROM AttributeMappings WHERE SyncProjectId = @Id AND WorkflowStepId IS NULL",
                new { Id = projectId }, tx);

            int order = 0;
            foreach (var m in mappings)
            {
                if (m.Id == Guid.Empty) m.Id = Guid.NewGuid();
                m.SyncProjectId = projectId;
                m.WorkflowStepId = null;
                if (m.SortOrder == 0) m.SortOrder = order++;
                await connection.ExecuteAsync(@"
                    INSERT INTO AttributeMappings
                        (Id, SyncProjectId, WorkflowStepId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder)
                    VALUES
                        (@Id, @SyncProjectId, @WorkflowStepId, @SourceAttribute, @SinkAttribute, @TransformExpr, @IsRequired, @SortOrder);",
                    m, tx);
            }
            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    // ─── IdentityCenter binding (SYNC-SERVICE-05) ────────────────────────────

    /// <summary>
    /// One predicated UPDATE: NULL always clears; a non-null id is written only when no OTHER local
    /// project already holds it. 0 rows means the caller must read the holder and refuse by name.
    /// </summary>
    public const string SetIdentityCenterBindingSql = @"
        UPDATE SyncProjects
           SET IdentityCenterProjectId = @IdentityCenterProjectId,
               LastModified = @LastModified
         WHERE Id = @Id
           AND (@IdentityCenterProjectId IS NULL
                OR NOT EXISTS (SELECT 1 FROM SyncProjects o
                                WHERE o.IdentityCenterProjectId = @IdentityCenterProjectId AND o.Id <> @Id));";

    public Task<SyncProject?> GetByIdentityCenterProjectIdAsync(Guid identityCenterProjectId) =>
        QuerySingleOrDefaultAsync<SyncProject>(
            "SELECT * FROM SyncProjects WHERE IdentityCenterProjectId = @IdentityCenterProjectId",
            new { IdentityCenterProjectId = identityCenterProjectId });

    /// <summary>True when the row changed; false when the project is missing or another project holds the id.</summary>
    public async Task<bool> SetIdentityCenterBindingAsync(Guid projectId, Guid? identityCenterProjectId)
    {
        if (identityCenterProjectId == Guid.Empty)
            throw new ArgumentException("An IdentityCenter project id must be a real GUID or null.", nameof(identityCenterProjectId));
        var rows = await ExecuteAsync(SetIdentityCenterBindingSql,
            new { Id = projectId, IdentityCenterProjectId = identityCenterProjectId, LastModified = DateTime.UtcNow });
        return rows == 1;
    }

    /// <summary>
    /// ZERO-TOUCH-01: bind a project the mirror created to its IdentityCenter project and record the definition
    /// fingerprint it was built from, under the same one-holder predicate as <see cref="SetIdentityCenterBindingAsync"/>.
    /// True when the row changed; false when the project is missing or another project holds the id.
    /// </summary>
    public async Task<bool> SetIdentityCenterMirrorAsync(Guid projectId, Guid identityCenterProjectId, string fingerprint)
    {
        if (identityCenterProjectId == Guid.Empty)
            throw new ArgumentException("An IdentityCenter project id must be a real GUID.", nameof(identityCenterProjectId));
        if (string.IsNullOrWhiteSpace(fingerprint))
            throw new ArgumentException("A mirrored project records the fingerprint it was built from.", nameof(fingerprint));
        var rows = await ExecuteAsync(@"
        UPDATE SyncProjects
           SET IdentityCenterProjectId = @IdentityCenterProjectId,
               IdentityCenterDefinitionFingerprint = @Fingerprint,
               LastModified = @LastModified
         WHERE Id = @Id
           AND NOT EXISTS (SELECT 1 FROM SyncProjects o
                            WHERE o.IdentityCenterProjectId = @IdentityCenterProjectId AND o.Id <> @Id);",
            new { Id = projectId, IdentityCenterProjectId = identityCenterProjectId, Fingerprint = fingerprint, LastModified = DateTime.UtcNow });
        return rows == 1;
    }

    public static string BindingRefusedReason(Guid identityCenterProjectId, string holderName, Guid holderId) =>
        $"Binding refused: IdentityCenter project {identityCenterProjectId} is already bound to Conduit project '{holderName}' ({holderId}). Unbind it there first.";
}
