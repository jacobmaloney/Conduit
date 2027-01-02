using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Conduit.Core.SyncModels;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Connectors;
using Conduit.Sync.Security;
using Conduit.Sync.Provisioning;

namespace Conduit.Sync.Orchestration;

/// <summary>
/// Pump. Reads from a source connector, applies the per-step AttributeMapping
/// table, writes to a sink connector. One pass per call; the caller decides
/// scheduling (Quartz job + manual Run-Now).
///
/// This is the SLIM Conduit version of IC's 2700-line SyncProjectOrchestrator —
/// person matching, identity resolution, governance hooks, write-back audit,
/// and step-based routing are deliberately gone. Conduit is a pump, not a
/// governance engine.
///
/// Phase 7 layering:
///   - A project owns 1..N Workflows (executed in Ordinal order).
///   - Each Workflow owns 1..N WorkflowSteps (executed in Ordinal order).
///   - A WorkflowStep has a StepType: Mapping / PersonMatch / PersonCreate /
///     AssignManager / AssignGroupOwner / Custom. The Mapping step runs the
///     classic Phase-2 source→mapping→sink loop using the step's own mappings
///     + optional per-step scope. The four person-aware step types call the
///     matching IConnectorSink method directly (without re-enumerating source).
///   - V17 backfill guarantees every existing project gets a Default workflow
///     with a Default Mapping step, so pre-Phase-7 projects keep working with
///     no edit form changes required.
///
/// Phase 2 additions (still in force inside Mapping steps):
///   - Bulk path: accumulator flushes at Capabilities.MaxBatchSize when the
///     sink advertises SupportsBulk. Falls through to per-record loop otherwise.
///   - Incremental: source.EnumerateAsync is called with the prior run's
///     cursor; the new cursor is persisted at the end of a successful run.
/// </summary>
public sealed class SyncProjectOrchestrator
{
    private readonly SyncProjectRepository _projectRepo;
    private readonly SyncRunRepository _runRepo;
    private readonly TenantRepository _tenantRepo;
    private readonly ConnectorRegistry _connectors;
    private readonly SyncRunAsyncJobRepository _asyncJobRepo;
    private readonly WorkflowRepository _workflowRepo;
    private readonly SinkRecordHashRepository _hashRepo;
    private readonly ProvisioningRouteRegistrar _routeRegistrar;
    private readonly SyncCancellationRegistry _cancellation;
    private readonly IPartitionGroupRepository _partitionGroups;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _config;
    private readonly ILogger<SyncProjectOrchestrator> _logger;
    private readonly Conduit.DataAccess.Repositories.SystemConfigurationRepository? _settings;

    public SyncProjectOrchestrator(
        SyncProjectRepository projectRepo,
        SyncRunRepository runRepo,
        TenantRepository tenantRepo,
        ConnectorRegistry connectors,
        SyncRunAsyncJobRepository asyncJobRepo,
        WorkflowRepository workflowRepo,
        SinkRecordHashRepository hashRepo,
        ProvisioningRouteRegistrar routeRegistrar,
        SyncCancellationRegistry cancellation,
        IPartitionGroupRepository partitionGroups,
        Microsoft.Extensions.Configuration.IConfiguration config,
        ILogger<SyncProjectOrchestrator> logger,
        Conduit.DataAccess.Repositories.SystemConfigurationRepository? settings = null)
    {
        _projectRepo = projectRepo;
        _runRepo = runRepo;
        _tenantRepo = tenantRepo;
        _connectors = connectors;
        _asyncJobRepo = asyncJobRepo;
        _workflowRepo = workflowRepo;
        _hashRepo = hashRepo;
        _routeRegistrar = routeRegistrar;
        _cancellation = cancellation;
        _partitionGroups = partitionGroups;
        _config = config;
        _logger = logger;
        _settings = settings;
    }

    /// <summary>
    /// REMOVAL-HOLD-01: the stored percentage under <paramref name="key"/> (set on the Configuration page), or null when
    /// none is set or the table cannot be read. Unreadable falls back to the settings file and the default, which is the
    /// stricter limit unless an administrator lowered it.
    /// </summary>
    private async Task<string?> ReadStoredRemovalSettingAsync(string key)
    {
        if (_settings is null) return null;
        try { return await _settings.GetValueAsync(key); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The removal hold setting {Key} could not be read; the settings file's value or the default applies.", key);
            return null;
        }
    }

    /// <summary>
    /// Run a project once. Creates a SyncRun row, walks the workflow tree,
    /// updates counters per step, marks the run Succeeded or Failed at the end.
    /// Returns the SyncRun.Id so callers (UI, Quartz) can deep-link to history.
    ///
    /// A caller that already won admission passes its exact persisted claimedRunId.
    /// Otherwise this method claims a new owner. A refused claim never executes connectors.
    /// </summary>
    public async Task<Guid> ExecuteAsync(Guid projectId, string triggeredBy, CancellationToken cancellationToken, Guid? claimedRunId = null)
        => await ExecuteAsync(projectId, triggeredBy, cancellationToken, claimedRunId, partition: null);

    /// <summary>
    /// The same run reading ONE container of the project's scope (IdentityCenter SPLIT-ENUM-01): every Mapping step's
    /// included bases are replaced by the partition's, cursors are not advanced (a partial read must not move a step's
    /// watermark) and the deleted-objects pass runs only for the container that carries it. Admission, the run row and
    /// the counts are the ordinary ones: a partition is a run of the project like any other in Sync History.
    /// </summary>
    public async Task<Guid> ExecuteAsync(Guid projectId, string triggeredBy, CancellationToken cancellationToken, Guid? claimedRunId, SyncRunPartition? partition)
    {
        // Worf HIGH-1: the IsRunning flag must be released on EVERY exit path,
        // including the early throws that happen before a SyncRun row exists
        // (GetById null, CreateAsync, tenant resolution) — but ONLY when this
        // invocation actually owns the flag (won the CAS or was pre-claimed).
        // A lost CAS means another run owns it; we must never clear theirs.
        SyncRun? run = null;
        var runId = claimedRunId ?? Guid.NewGuid();
        SyncRunOwnership.RequireOwner(runId);
        bool ownsFlag = claimedRunId.HasValue;

        try
        {
            var project = await _projectRepo.GetByIdAsync(projectId)
                ?? throw new InvalidOperationException($"SyncProject {projectId} not found.");

            if (claimedRunId.HasValue)
                SyncRunOwnership.RequireCurrentOwner(project, runId);

            run = await _runRepo.CreateAsync(new SyncRun
            {
                Id = runId,
                SyncProjectId = project.Id,
                Status = "Running",
                TriggeredBy = triggeredBy,
                StartedAt = DateTime.UtcNow
            });

            if (!claimedRunId.HasValue)
            {
                // Single-run ownership CAS. Losing means a run is already in
                // flight for this project (scheduler overlap, double-click, …):
                // record the skip honestly and leave the other run's flag alone.
                // This is the catch-all claim for any caller that did not pre-claim, so the
                // connection gate has to be here too or it is simply routed around. The reason is
                // diagnosed rather than assumed: recording "already in progress" on a run that was
                // actually refused for a deactivated Connected System leaves a permanently wrong
                // row in Sync History, which is where an operator goes to find out what happened.
                var admission = await _projectRepo.TryAdmitRunAsync(
                    project.Id, run.Id, requireActiveConnections: true);
                if (admission != SyncAdmissionOutcome.Admitted)
                {
                    var skipReason = SyncAdmissionRefusal.Describe(admission, project.Name);
                    await _runRepo.FinishAsync(run.Id, "Skipped", skipReason, 0);
                    await Log(run.Id, "Warning", $"Run skipped: {skipReason}");
                    return run.Id;
                }
                ownsFlag = true;
            }
            await Log(run.Id, "Info", $"Run started by {triggeredBy} for project '{project.Name}'.");
            if (partition is not null)
                await Log(run.Id, "Info", $"{partition.Describe()}: this run reads one container of the project's scope; step cursors are not advanced"
                    + (partition.CarriesTombstones ? " and it carries the deleted-objects pass." : " and the deleted-objects pass is left to the partition that carries it."));

            // Register this run with the in-process cancellation registry so the
            // "Stop Sync" button can trip the SAME token the host-shutdown path
            // uses. The linked token combines the caller's token (host shutdown /
            // scheduler stop) with the registry's per-project cancel signal. We
            // unregister in a finally so a fast re-run gets a clean slot.
            var runToken = _cancellation.Register(project.Id, run.Id, cancellationToken);
            try
            {
                return await RunCoreAsync(project, run, runToken, partition);
            }
            finally
            {
                _cancellation.Unregister(project.Id, run.Id);
            }
        }
        catch (Exception ex)
        {
            // Early failure before/around run creation. Make sure the project is
            // unstuck so the next Run-Now isn't a permanent 409, and mark the run
            // Failed if it got created. RunCoreAsync owns its own success/failure
            // stamping, so this only fires for throws OUTSIDE that method.
            _logger.LogError(ex, "Sync project {ProjectId} failed before run execution", projectId);
            if (run is not null)
            {
                await _runRepo.FinishAsync(run.Id, "Failed", ex.Message, 0);
            }
            if (ownsFlag)
            {
                await _projectRepo.FinishRunAsync(projectId, runId, "Failed");
            }
            // Cleanup is fenced by runId. Startup never releases an unproven owner;
            // recovery requires this exact owner to have durably finished.
            throw;
        }
    }

    /// <summary>
    /// The run pass itself, once the project + run row + IsRunning flag are in
    /// place. Owns its own try/finally so IsRunning + run stats are stamped on
    /// EVERY outcome of the pass (success, cancel, mid-run throw).
    /// </summary>
    private async Task<Guid> RunCoreAsync(SyncProject project, SyncRun run, CancellationToken cancellationToken, SyncRunPartition? partition = null)
    {
        var sw = Stopwatch.StartNew();
        var totals = new SyncRunProgress { PartialRead = partition is not null };
        var checkpoints = new SyncCheckpointBuffer();
        string status = "Succeeded";
        string? errorMessage = null;
        SyncCursor? newCursor = null;
        bool wasIncremental = false;
        // UC017-F47: a container of a plan IdentityCenter queued (ParentJobId) records what its steps read, so the plan
        // can be delete-detected as a whole once every container has finished.
        PartitionGroupTracker? group = null;
        if (partition?.ParentJobId is { } groupId)
        {
            var settings = PartitionDeleteDetectionSettings.Read(_config);
            if (settings.Mode == PartitionDeleteDetectionMode.Off)
                await Log(run.Id, "Info", $"Delete detection across the plan is off ({PartitionDeleteDetectionSettings.ModeKey} = Off); this container is upsert-only.");
            else
            {
                group = new PartitionGroupTracker(groupId, partition, settings);
                await Log(run.Id, "Info", $"{partition.Describe()} belongs to plan {groupId:N}; delete detection is decided across the plan when all {partition.Count} containers finish (mode {settings.Mode}).");
            }
        }

        try
        {
            // Source & sink tenants → adapters via registry → instances.
            var sourceTenant = await _tenantRepo.GetByIdAsync(project.SourceTenantId)
                ?? throw new InvalidOperationException($"Source tenant {project.SourceTenantId} not found.");
            var sinkTenant = await _tenantRepo.GetByIdAsync(project.SinkTenantId)
                ?? throw new InvalidOperationException($"Sink tenant {project.SinkTenantId} not found.");

            var sourceAdapter = _connectors.Require(sourceTenant.SystemType);
            var sinkAdapter = _connectors.Require(sinkTenant.SystemType);

            // Phase 2 multi-cred UX: push the project's credential-name overrides
            // onto the AsyncLocal context so per-connector cred readers can honor
            // them via CredentialNameContext.Resolve(). Falls through to the
            // per-adapter default when the project leaves these null.
            CredentialNameContext.Source = project.SourceCredentialName;
            CredentialNameContext.Sink = project.SinkCredentialName;

            // V22: per-endpoint IdentityCenter table selection. Push the project's
            // SourceTable / SinkTable onto the ambient table context so the IC
            // connector reads the right table per side (Objects | Identities). Set
            // by string key (no compile-time dep on the connector enum) — the
            // IdentityCenter connector resolves it; other connectors ignore it.
            // Null/unset → the connector defaults to Objects (back-compat).
            IdentityCenterTableContext.Source = project.SourceTable;
            IdentityCenterTableContext.Sink = project.SinkTable;

            // Ambient per-run log appender for source connectors that produce
            // per-record findings (SQL Discovery's per-server scan outcomes).
            // AsyncLocal: flows into the source enumeration on this async chain,
            // never leaks outside this run.
            var runIdForSourceLog = run.Id;
            SourceRunLogContext.Append = (level, message) => Log(runIdForSourceLog, level, message);

            var source = sourceAdapter.CreateSource(sourceTenant.Id)
                ?? throw new InvalidOperationException($"Source tenant '{sourceTenant.Name}' ({sourceTenant.SystemType}) does not support source operations.");
            var sink = sinkAdapter.CreateSink(sinkTenant.Id)
                ?? throw new InvalidOperationException($"Sink tenant '{sinkTenant.Name}' ({sinkTenant.SystemType}) does not support sink operations.");
            if (group is not null)
            {
                group.Sink = sink as ITombstoneEmittingSink;
                group.SinkTenantId = sinkTenant.Id;
                // The same source name the tombstone paths below pass, so IC resolves the connection the upserts used.
                group.SourceName = !string.IsNullOrWhiteSpace(sourceTenant.Name) ? sourceTenant.Name : "Conduit";
            }

            // Self-register the source-connection → Conduit-tenant credential mapping
            // whenever we push to an IdentityCenter sink. IC auto-seeds a
            // DirectoryConnection named SanitizeSource(sourceTenant.Name) — the SAME
            // value used as the per-record upsert Source — so form-driven write-back can
            // resolve THIS source tenant's credential from that name alone. The
            // orchestrator's own SourceTenant is the only writer (the name is never taken
            // from IC). A collision (same name, different tenant) is logged and rejected.
            if (string.Equals(sinkAdapter.SystemType, "IdentityCenter", StringComparison.OrdinalIgnoreCase))
            {
                var mappedName = IdentityCenterSourceName.Sanitize(sourceTenant.Name);
                try
                {
                    await _routeRegistrar.EnsureForProjectAsync(project);
                }
                catch (SinkConnectionCredentialMapCollisionException ex)
                {
                    _logger.LogWarning(ex,
                        "Source-connection credential mapping NOT updated for '{Name}' — it already resolves to a different tenant. Write-back will continue using the existing mapping.",
                        mappedName);
                }
            }

            // Phase 7: load workflow tree. Backfill (V17) guarantees at least
            // one Default workflow + one Default Mapping step exists for every
            // project — the defensive fallback below only kicks in if a freshly
            // created project hasn't been persisted yet.
            var workflows = (await _workflowRepo.GetByProjectAsync(project.Id))
                .Where(w => w.Enabled)
                .OrderBy(w => w.Ordinal)
                .ToList();

            // REMOVAL-HOLD-01: a manual run on which an administrator accepted the removal the previous run held, for
            // exactly the classes that run held; any other class over the limit is held again.
            IReadOnlySet<string>? acceptedClasses = null;
            if (RemovalHold.Accepted(run.TriggeredBy))
            {
                acceptedClasses = RemovalHold.HeldClassesIn(await _runRepo.GetHeldLinesOfLatestRunAsync(project.Id, run.Id));
                await Log(run.Id, "Warning", acceptedClasses.Count == 0
                    ? $"Run started as accepting a held removal ({run.TriggeredBy}), but the previous run held nothing: nothing is accepted."
                    : $"Run started as accepting a held removal ({run.TriggeredBy}) for: {string.Join(", ", acceptedClasses.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))}.");
            }

            if (workflows.Count == 0)
            {
                await Log(run.Id, "Warning", "Project has no Workflows defined; falling back to legacy single-pass Mapping using project-level mappings + scope.");
                var ctx = new RunContext(project, run.Id, sourceAdapter, sinkAdapter, source, sink, sourceTenant, sinkTenant, checkpoints, partition, group, acceptedClasses);
                var legacyResult = await ExecuteLegacyMappingAsync(ctx, cancellationToken);
                totals.Add(legacyResult.Delta, true, legacyResult.WasIncremental,
                    $"Mapping pass reported {legacyResult.Delta.Failed} failure(s). See run logs for the reason.");
                newCursor = legacyResult.NewCursor;
                wasIncremental = legacyResult.WasIncremental;
            }
            else
            {
                var ctx = new RunContext(project, run.Id, sourceAdapter, sinkAdapter, source, sink, sourceTenant, sinkTenant, checkpoints, partition, group, acceptedClasses);

                foreach (var wf in workflows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Log(run.Id, "Info", $"Workflow '{wf.Name}' starting (ordinal {wf.Ordinal}).");

                    var steps = (await _workflowRepo.GetStepsAsync(wf.Id))
                        .Where(s => s.Enabled)
                        .OrderBy(s => s.Ordinal)
                        .ToList();

                    // The "last step's match results" — consumed by PersonCreate
                    // when it follows a PersonMatch step in the same workflow.
                    Dictionary<string, PersonMatchResult>? lastMatches = null;
                    // The "last step's emitted objects" — what the previous step
                    // produced. PersonMatch needs the source objects; PersonCreate
                    // needs the misses; AssignManager needs an objectExternalId.
                    List<ConnectorObject>? lastBatch = null;

                    for (int stepIndex = 0; stepIndex < steps.Count; stepIndex++)
                    {
                        var step = steps[stepIndex];
                        cancellationToken.ThrowIfCancellationRequested();
                        await Log(run.Id, "Info", $"  Step '{step.Name}' [{step.StepType}] starting (ordinal {step.Ordinal}).");

                        // Fix 6 (hot-loop memory): a Mapping step only needs to
                        // accumulate its full emitted batch when a LATER enabled
                        // step in this workflow consumes EmittedBatch. Otherwise
                        // the pump skips the per-record List.Add entirely.
                        bool needEmitted = false;
                        for (int j = stepIndex + 1; j < steps.Count; j++)
                        {
                            var t = steps[j].StepType;
                            if (t == WorkflowStepTypes.PersonMatch
                                || t == WorkflowStepTypes.PersonCreate
                                || t == WorkflowStepTypes.AssignManager
                                || t == WorkflowStepTypes.AssignGroupOwner
                                // Lookup (IC-parity relationship resolution) consumes the
                                // upstream Mapping batch to read each object's manager /
                                // managedBy reference, so the prior Mapping step must
                                // accumulate its emitted batch when a Lookup follows it.
                                || t == WorkflowStepTypes.Lookup)
                            {
                                needEmitted = true;
                                break;
                            }
                        }

                        StepResult stepResult;
                        // A failed Match step must leave a failed/missing-result gate, never
                        // the null that denotes an explicitly configured standalone Create.
                        if (step.StepType == WorkflowStepTypes.PersonMatch) lastMatches = new(StringComparer.Ordinal);
                        if (step.StepType == WorkflowStepTypes.Mapping) { lastMatches = null; lastBatch = null; }
                        try
                        {
                            stepResult = step.StepType switch
                            {
                                WorkflowStepTypes.Mapping            => await ExecuteMappingStepAsync(ctx, step, needEmitted, cancellationToken),
                                WorkflowStepTypes.PersonMatch        => await ExecutePersonMatchStepAsync(ctx, step, lastBatch, cancellationToken),
                                WorkflowStepTypes.PersonCreate       => await ExecutePersonCreateStepAsync(ctx, step, lastBatch, lastMatches, cancellationToken),
                                WorkflowStepTypes.AssignManager      => await ExecuteAssignManagerStepAsync(ctx, step, lastBatch, cancellationToken),
                                WorkflowStepTypes.AssignGroupOwner   => await ExecuteAssignGroupOwnerStepAsync(ctx, step, lastBatch, cancellationToken),
                                WorkflowStepTypes.Lookup             => await ExecuteLookupStepAsync(ctx, step, lastBatch, cancellationToken),
                                WorkflowStepTypes.Custom             => await ExecuteCustomStepAsync(ctx, step, cancellationToken),
                                // Phase 8 governance MARKER steps. The real ingest happens on
                                // the dedicated data-class Mapping workflows (license/signinlog/
                                // m365usage/approleassignment) and the membership second pass;
                                // these named steps mirror IC's dashed cards. They are a benign
                                // capability-skip — NOT an error and NOT a license block.
                                WorkflowStepTypes.LicenseSync        => await GovernanceMarkerSkipAsync(ctx, step, ctx.SinkAdapter.Capabilities.SupportsLicenseIngest,     "M365 license ingest",       cancellationToken),
                                WorkflowStepTypes.SignInLogSync      => await GovernanceMarkerSkipAsync(ctx, step, ctx.SinkAdapter.Capabilities.SupportsSignInLogIngest,   "sign-in log ingest",        cancellationToken),
                                WorkflowStepTypes.UsageReportSync    => await GovernanceMarkerSkipAsync(ctx, step, ctx.SinkAdapter.Capabilities.SupportsUsageReportIngest, "M365 usage report ingest",  cancellationToken),
                                WorkflowStepTypes.AppRoleSync        => await GovernanceMarkerSkipAsync(ctx, step, ctx.SinkAdapter.Capabilities.SupportsAppRoleIngest,     "app-role assignment ingest", cancellationToken),
                                WorkflowStepTypes.GroupMembership    => await GovernanceMarkerSkipAsync(ctx, step, ctx.SinkAdapter.Capabilities.SupportsGroupMembership,   "group membership ingest",   cancellationToken),
                                _                                    => StepResult.NotRunHere(step.Name, step.StepType)
                            };
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            await Log(run.Id, "Error", $"  Step '{step.Name}' threw: {ex.Message}");
                            stepResult = new StepResult
                            {
                                Delta = SyncStepDelta.Exception,
                                ErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message
                            };
                        }

                        totals.Add(stepResult.Delta, step.StepType == WorkflowStepTypes.Mapping, stepResult.WasIncremental,
                            stepResult.ErrorMessage ?? $"Step '{step.Name}' [{step.StepType}] reported {stepResult.Delta.Failed} failure(s). See run logs for the reason.");

                        // Candidates remain per-step, but commit only after all dependent work succeeds.
                        if (stepResult.WasIncremental)
                            wasIncremental = true;

                        // Forward inter-step state.
                        if (stepResult.EmittedBatch is not null) lastBatch = stepResult.EmittedBatch;
                        if (stepResult.PersonMatches is not null) lastMatches = stepResult.PersonMatches;

                        if (stepResult.SkipReason is { Length: > 0 } skipReason)
                            await Log(run.Id, "Info", $"  Step '{step.Name}' skipped: {skipReason}");
                        if (stepResult.Delta.Failed > 0 && stepResult.ErrorMessage is { Length: > 0 } stepError)
                            await Log(run.Id, "Error", $"  Step '{step.Name}': {stepError}");
                        await Log(run.Id, "Info",
                            $"  Step '{step.Name}' done. +Read={stepResult.Delta.Read} +Created={stepResult.Delta.Created} +Updated={stepResult.Delta.Updated} +Skipped={stepResult.Delta.Skipped} +Failed={stepResult.Delta.Failed}.");

                        await _runRepo.UpdateCountersAsync(run.Id, totals.Read, totals.Created, totals.Updated, totals.Skipped, totals.Failed);
                    }

                    await Log(run.Id, "Info", $"Workflow '{wf.Name}' done.");
                }
            }

            await Log(run.Id, "Info",
                $"Run finished. Read={totals.Read} Created={totals.Created} Updated={totals.Updated} Skipped={totals.Skipped} Failed={totals.Failed}.");

            var completion = totals.Complete();
            status = completion.Status;
            errorMessage = completion.ErrorMessage;
            if (errorMessage is not null) await Log(run.Id, "Error", errorMessage);

            // Losing these candidates on a crash replays from the prior durable cursor.
            await checkpoints.CommitAsync(status == "Succeeded",
                (stepId, cursor) => _workflowRepo.SetStepCursorAsync(stepId, project.Id, run.Id, cursor.Token), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            await Log(run.Id, status == "Succeeded" ? "Info" : "Warning",
                $"Run status rolled up to '{status}' (succeededSteps={totals.SucceededSteps}, failedSteps={totals.FailedSteps}, read={totals.Read}).");
        }
        catch (OperationCanceledException)
        {
            status = "Cancelled";
            errorMessage = "Cancelled by host.";
            await Log(run.Id, "Warning", "Run cancelled.");
        }
        catch (Exception ex)
        {
            status = "Failed";
            // ex.Message can be empty for some directory/bind failures; fall back
            // to the exception type name so the run never shows a blank reason.
            errorMessage = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            _logger.LogError(ex, "Sync project {ProjectId} failed", project.Id);
            await Log(run.Id, "Error", $"Run failed: {errorMessage}");
        }
        finally
        {
            sw.Stop();

            // Force ObjectsFailed >= 1 whenever the run did NOT succeed so the
            // counter agrees with the status (IC parity). Without this a Failed /
            // PartialSuccess run driven by a 0-record enumeration or a top-level
            // throw would show "0 failed", contradicting its own red status.
            int persistedFailed = totals.Failed;
            if (status is "Failed" or "PartialSuccess" && persistedFailed < 1)
                persistedFailed = 1;

            await _runRepo.UpdateCountersAsync(run.Id, totals.Read, totals.Created, totals.Updated, totals.Skipped, persistedFailed);
            // Persist the RUN-level cursor on success. Workflow candidates were committed
            // after all dependent steps above, so newCursor
            // is only non-null on the LEGACY single-pass path (no Workflows) — there it
            // still records the run's cursor on SyncRuns.[Cursor] for that path's resume
            // and for run history. Only persist on success so a failed run doesn't let
            // the next run silently skip data it never wrote downstream.
            if (status == "Succeeded" && newCursor is not null)
            {
                await _runRepo.SetCursorAsync(run.Id, project.Id, newCursor.Token, wasIncremental);
            }
            else if (status == "Succeeded")
            {
                await _runRepo.SetCursorAsync(run.Id, project.Id, null, wasIncremental);
            }
            if (group is not null)
                await FinishPartitionGroupAsync(project, run.Id, group, status, cancellationToken);
            await _runRepo.FinishAsync(run.Id, status, errorMessage, sw.ElapsedMilliseconds);
            await _projectRepo.FinishRunAsync(project.Id, run.Id, status);
        }

        return run.Id;
    }

    // ─── Run-scoped context ──────────────────────────────────────────────────

    private sealed record RunContext(
        SyncProject Project,
        Guid RunId,
        IConnectorAdapter SourceAdapter,
        IConnectorAdapter SinkAdapter,
        IConnectorSource Source,
        IConnectorSink Sink,
        Core.Models.Tenant SourceTenant,
        Core.Models.Tenant SinkTenant,
        SyncCheckpointBuffer Checkpoints,
        SyncRunPartition? Partition = null,
        PartitionGroupTracker? Group = null,
        IReadOnlySet<string>? AcceptedClasses = null);

    /// <summary>
    /// UC017-F47: what one container run of a plan contributes to delete detection across the plan. A step is armed
    /// once its complete read's ids are recorded; a delete-detected step that could not record a complete read makes
    /// the container incomplete, and an incomplete container stops the plan from being delete-detected.
    /// </summary>
    private sealed class PartitionGroupTracker
    {
        public PartitionGroupTracker(Guid groupId, SyncRunPartition partition, PartitionDeleteDetectionSettings settings)
        {
            GroupId = groupId;
            Partition = partition;
            Settings = settings;
        }

        public Guid GroupId { get; }
        public SyncRunPartition Partition { get; }
        public PartitionDeleteDetectionSettings Settings { get; }
        public HashSet<Guid> ArmedSteps { get; } = new();
        public Dictionary<Guid, string> StepNames { get; } = new();
        public bool AllStepsCompleteRead { get; set; } = true;
        public ITombstoneEmittingSink? Sink { get; set; }
        public Guid SinkTenantId { get; set; }
        public string SourceName { get; set; } = "Conduit";
    }

    /// <summary>
    /// UC017-F47: record how this container ended, then let the finalizer decide whether the plan is complete. Never
    /// fails the run: delete detection across the plan is best-effort, and every gate it misses leaves the sink untouched.
    /// </summary>
    private async Task FinishPartitionGroupAsync(SyncProject project, Guid runId, PartitionGroupTracker group, string status, CancellationToken ct)
    {
        try
        {
            await _partitionGroups.RecordResultAsync(new PartitionRunResult
            {
                GroupId = group.GroupId,
                PartitionIndex = group.Partition.Index,
                PartitionCount = group.Partition.Count,
                RunId = runId,
                ProjectId = project.Id,
                Succeeded = status == "Succeeded",
                AllStepsCompleteRead = group.AllStepsCompleteRead,
                ContainerKey = PartitionGroupFinalizer.ContainerKey(group.Partition),
                ArmedStepIds = string.Join(",", group.ArmedSteps.Select(id => id.ToString("N"))),
            });

            // The registry is the step's own key, the one a partial-scope step writes (HashScopeKey with the step id).
            var request = new PartitionGroupFinalizeRequest(
                project.Id,
                group.GroupId,
                group.Settings,
                group.Sink,
                group.SourceName,
                async stepId => (await _hashRepo.LoadMapAsync(project.Id, group.SinkTenantId, HashScopeKey(string.Empty, stepId))).Keys,
                (stepId, ids) => _hashRepo.DeleteManyAsync(project.Id, group.SinkTenantId, HashScopeKey(string.Empty, stepId), ids),
                (level, message) => Log(runId, level, message),
                group.StepNames);
            await new PartitionGroupFinalizer(_partitionGroups).FinalizeAsync(request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Delete detection across plan {GroupId} could not finish for run {RunId}", group.GroupId, runId);
            await Log(runId, "Warning", $"Delete detection across the plan could not finish: {ex.Message}. Upsert results stand; nothing was tombstoned.");
        }
    }

    /// <summary>
    /// REMOVAL-HOLD-01 for memberships: the catalog keeps the memberships of a group that would lose too many at once
    /// (IdentityCenter MembershipRemovalHold) and says how many groups it held. Written as a held line, so the Run dialog
    /// offers the accept; not counted as a failure, so a delta cursor still moves (the next whole read compares again).
    /// </summary>
    private async Task LogMembershipHoldAsync(Guid run, string objectClass, bool accepted, int groupsHeld, int percent)
    {
        if (accepted)
            await Log(run, "Warning",
                $"    Group memberships (class '{objectClass}'): an administrator accepted the membership removals the last run held; groups losing many members at once lose them on this run.");
        else if (groupsHeld > 0)
            await Log(run, "Error",
                $"    {RemovalHold.HeldLinePrefix}{RemovalHold.MembershipsOf(objectClass)}'): {groupsHeld} group(s) would lose more than {percent}% of their members (and more than {PartitionGroupFinalizer.MinimumDeleteCap}) at once. Their memberships were kept; the next run compares again, and members that come back are simply kept. If they really left those groups, run this project by hand and accept the held removal.");
    }

    /// <summary>
    /// REMOVAL-HOLD-01: true when this run must not report <paramref name="disappeared"/> gone, because more of the class
    /// went unseen at once than <see cref="RemovalHold.Limit"/> allows and no administrator accepted it on this run.
    /// <paramref name="priorCount"/> is the earlier records this read could have seen (those it did not ask for are
    /// left out), so the limit is a share of what was looked at.
    /// Says why in the run log either way.
    /// </summary>
    private async Task<bool> HoldLargeRemovalAsync(Guid run, string objectClass, IReadOnlyList<string> disappeared, int priorCount, bool accepted)
    {
        var percent = RemovalHold.RecordPercent(await ReadStoredRemovalSettingAsync(RemovalHold.StoredRecordPercentKey), _config);
        var limit = RemovalHold.Limit(priorCount, percent);
        if (disappeared.Count <= limit) return false;
        var sample = string.Join(", ", disappeared.OrderBy(id => id, StringComparer.Ordinal).Take(PartitionGroupFinalizer.SampleSize));
        if (accepted)
        {
            await Log(run, "Warning",
                $"    Tombstoning (class '{objectClass}'): {disappeared.Count} of {priorCount} earlier record(s) were not seen, over the limit of {limit} (max({PartitionGroupFinalizer.MinimumDeleteCap}, {percent}% of earlier)). An administrator accepted this held removal for this run: reporting them gone. Sample: {sample}");
            return false;
        }
        await Log(run, "Error",
            $"    Tombstoning HELD (class '{objectClass}'): {disappeared.Count} of {priorCount} earlier record(s) were not seen, over the limit of {limit} (max({PartitionGroupFinalizer.MinimumDeleteCap}, {percent}% of earlier)). Nothing was reported gone and nothing was forgotten; the comparison repeats on the next run, and records that come back are simply kept. If they really are gone, run this project by hand and accept the held removal. Sample: {sample}");
        return true;
    }

    /// <summary>What a single step returns. Most steps populate only Delta.</summary>
    private sealed class StepResult
    {
        public SyncStepDelta Delta { get; init; }
        public string? ErrorMessage { get; init; }
        public bool WasIncremental { get; init; }
        /// <summary>Source objects this step produced; consumed by the next step.</summary>
        public List<ConnectorObject>? EmittedBatch { get; init; }
        /// <summary>Match results keyed by ConnectorObject.SourceId. Set by PersonMatch.</summary>
        public Dictionary<string, PersonMatchResult>? PersonMatches { get; init; }

        /// <summary>Why the step was skipped, in words; written to the run's log (it was thrown away before).</summary>
        public string? SkipReason { get; init; }

        public static StepResult Skipped(string reason) => new() { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0), SkipReason = reason };

        /// <summary>
        /// UNRUNNABLE-STEP-01 (lab test 2026-12-19: an IdentityCenter HR import step sent here read nothing and the run said
        /// Succeeded): a step of a kind this job server does not run fails the run by name. It is never a quiet skip, because
        /// then a project whose only step cannot run here reports a green run that did nothing.
        /// </summary>
        public static StepResult NotRunHere(string stepName, string stepType) => new()
        {
            Delta = new SyncStepDelta(0, 0, 0, 0, 1, 0),
            ErrorMessage = $"Step '{stepName}' is a {stepType} step, which this job server does not run, so nothing was read or written. "
                + "Run this project where that step runs, or replace the step with one this job server runs.",
        };
    }

    // ─── Step executors ──────────────────────────────────────────────────────

    /// <summary>
    /// Phase 7 Mapping step: classic source→mapping→sink loop using the step's
    /// own per-step mappings + optional per-step scope. Falls through to the
    /// project-level scope when the step has none.
    /// </summary>
    private async Task<StepResult> ExecuteMappingStepAsync(RunContext ctx, WorkflowStep step, bool needEmitted, CancellationToken ct)
    {
        var stepMappings = await _workflowRepo.GetMappingsByStepAsync(step.Id);
        // Per-step scope first, then project scope, then default.
        var scope = await _workflowRepo.GetScopeByStepAsync(step.Id)
                 ?? await _projectRepo.GetProjectScopeAsync(ctx.Project.Id)
                 ?? new SyncProjectScope { SyncProjectId = ctx.Project.Id, PageSize = 1000 };
        if (ctx.Partition is { } partition)
        {
            scope = partition.ApplyTo(scope);
            await Log(ctx.RunId, "Info", $"    Step '{step.Name}' reads {partition.Describe()}.");
        }

        // V23: per-step object class, falling back to the project's class for legacy
        // single-class steps whose ObjectClass was backfilled (or for any step that
        // genuinely has none). This is the resolution the plan calls load-bearing.
        var objectClass = !string.IsNullOrWhiteSpace(step.ObjectClass)
            ? step.ObjectClass!
            : ctx.Project.ObjectClass;

        var projectMappings = stepMappings.Count == 0
            ? await _projectRepo.GetMappingsAsync(ctx.Project.Id)
            : new List<AttributeMapping>();
        var effective = EffectiveMappingResolver.Resolve(stepMappings, projectMappings,
            ctx.SourceTenant.SystemType, ctx.SinkTenant.SystemType, objectClass);
        var mappings = effective.Mappings;
        if (effective.Origin != EffectiveMappingOrigin.Step)
            await Log(ctx.RunId, "Info", $"    Step '{step.Name}' uses {mappings.Count} {effective.Origin.ToString().ToLowerInvariant()} mapping(s).");
        if (effective.DroppedAttributes is { Count: > 0 } dropped)
            await Log(ctx.RunId, "Warning", $"    Step '{step.Name}': template source attributes with no sink counterpart were dropped: " +
                string.Join(", ", dropped.Select(d => d.SourceAttribute + " (canonical " + d.Canonical + ")")) + ". They are neither read nor written.");

        var pump = await PumpAsync(ctx, mappings, scope, objectClass, step, needEmitted, ct);

        if (ctx.Partition is not null)
            await Log(ctx.RunId, "Info", $"    Step '{step.Name}' cursor not advanced: a partition reads part of the scope.");
        else if (ctx.Checkpoints.Offer(step.Id, pump.NewCursor, pump.ReadWasComplete, pump.Delta.Failed, pump.PendingEffects))
            await Log(ctx.RunId, "Info", $"    Step '{step.Name}' cursor is pending successful completion of all workflow effects.");
        else if (pump.NewCursor is not null)
            await Log(ctx.RunId, "Warning", $"    Step '{step.Name}' cursor retained: readComplete={pump.ReadWasComplete}, failed={pump.Delta.Failed}, pendingEffects={pump.PendingEffects}.");

        return new StepResult
        {
            Delta = pump.Delta,
            WasIncremental = pump.WasIncremental,
            EmittedBatch = needEmitted ? pump.EmittedBatch : null
        };
    }

    /// <summary>
    /// Legacy fallback when no Workflows exist (freshly created project not yet
    /// backfilled). Reads project-level mappings via the project repo and uses
    /// the project-level scope.
    /// </summary>
    private async Task<LegacyResult> ExecuteLegacyMappingAsync(RunContext ctx, CancellationToken ct)
    {
        var mappings = await _projectRepo.GetMappingsAsync(ctx.Project.Id);
        var scope = await _projectRepo.GetProjectScopeAsync(ctx.Project.Id)
                 ?? new SyncProjectScope { SyncProjectId = ctx.Project.Id, PageSize = 1000 };
        if (ctx.Partition is { } partition)
        {
            scope = partition.ApplyTo(scope);
            await Log(ctx.RunId, "Info", $"    Mapping pass reads {partition.Describe()}; the run cursor is not advanced.");
        }
        // Legacy path (no Workflows): there are no steps, so the class is the project's
        // and the cursor falls back to the project-level last-run cursor (step = null).
        // No later steps exist to consume EmittedBatch → needEmitted: false.
        var pump = await PumpAsync(ctx, mappings, scope, ctx.Project.ObjectClass, null, needEmitted: false, ct);
        return new LegacyResult(pump.Delta,
            ctx.Partition is null && SyncCheckpointBuffer.CanAdvance(pump.NewCursor, pump.ReadWasComplete, pump.Delta.Failed, pump.PendingEffects) ? pump.NewCursor : null,
            pump.WasIncremental);
    }

    private readonly record struct LegacyResult(SyncStepDelta Delta, SyncCursor? NewCursor, bool WasIncremental);

    /// <summary>
    /// NOTHING-UPSTREAM-01 (2027-01-01): a step that works on what the Mapping step before it read has nothing to
    /// work on in two different cases. No Mapping step before it is a fault in the workflow and a warning. A Mapping
    /// step that read nothing (an incremental read with no changes) is an ordinary run: the daily tenant sync warned
    /// "needs a Mapping step before it" every day that no group had changed, with the Mapping step right above it.
    /// </summary>
    private Task LogNothingUpstreamAsync(Guid runId, string step, List<ConnectorObject>? lastBatch) =>
        Log(runId, NothingUpstream.Level(lastBatch), "    " + NothingUpstream.Say(step, lastBatch));

    private async Task<StepResult> ExecutePersonMatchStepAsync(
        RunContext ctx, WorkflowStep step, List<ConnectorObject>? lastBatch, CancellationToken ct)
    {
        if (!ctx.SinkAdapter.Capabilities.SupportsPersonMatch)
        {
            await Log(ctx.RunId, "Warning", $"    Sink {ctx.SinkTenant.SystemType} does not implement PersonMatch — step skipped.");
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }
        if (lastBatch is null || lastBatch.Count == 0)
        {
            await LogNothingUpstreamAsync(ctx.RunId, "PersonMatch step", lastBatch);
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }

        var matches = new Dictionary<string, PersonMatchResult>(lastBatch.Count, StringComparer.Ordinal);
        int hits = 0, misses = 0, failures = 0;
        if (lastBatch.Any(o => string.IsNullOrWhiteSpace(o.SourceId)) || lastBatch.Select(o => o.SourceId).Distinct(StringComparer.Ordinal).Count() != lastBatch.Count)
            throw new InvalidOperationException("Matching requires unique, nonempty account source IDs. Creation was blocked.");
        var results = await ctx.Sink.MatchPeopleAsync(lastBatch, ct);
        if (results.Count != lastBatch.Count) throw new InvalidOperationException("The sink returned an incomplete matching batch. Creation was blocked.");
        for (var index = 0; index < lastBatch.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var obj = lastBatch[index];
            var r = results[index];
            matches[obj.SourceId] = r;
            if (r.ErrorMessage is not null)
            {
                failures++;
                await Log(ctx.RunId, "Error", $"    PersonMatch unresolved for SourceId={obj.SourceId}: {r.ErrorMessage}");
            }
            else if (r.MatchedIdentityId is not null) hits++;
            else if (r.CanCreate && r.Outcome == "Unmatched") misses++;
            else
            {
                failures++;
                matches[obj.SourceId] = PersonMatchResult.Fail($"Unresolved matching outcome '{r.Outcome}'. Creation was blocked.");
                await Log(ctx.RunId, "Error", $"    PersonMatch unresolved for SourceId={obj.SourceId}: {matches[obj.SourceId].ErrorMessage}");
            }
        }

        await Log(ctx.RunId, "Info", $"    PersonMatch: hits={hits} misses={misses} failures={failures}.");
        return new StepResult
        {
            Delta = new SyncStepDelta(0, 0, 0, hits + misses, failures, 0),
            EmittedBatch = lastBatch,
            PersonMatches = matches
        };
    }

    private async Task<StepResult> ExecutePersonCreateStepAsync(
        RunContext ctx, WorkflowStep step,
        List<ConnectorObject>? lastBatch,
        Dictionary<string, PersonMatchResult>? lastMatches,
        CancellationToken ct)
    {
        if (!ctx.SinkAdapter.Capabilities.SupportsPersonCreate)
        {
            await Log(ctx.RunId, "Warning", $"    Sink {ctx.SinkTenant.SystemType} does not implement PersonCreate — step skipped.");
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }
        if (lastBatch is null || lastBatch.Count == 0)
        {
            await LogNothingUpstreamAsync(ctx.RunId, "PersonCreate step", lastBatch);
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }

        int created = 0, failed = 0, skipped = 0;
        foreach (var obj in lastBatch)
        {
            ct.ThrowIfCancellationRequested();

            var outcome = await PersonCreationDispatch.ExecuteAsync(ctx.Sink, obj, lastMatches, ct);
            if (outcome.Created) created++;
            else if (outcome.Skipped) skipped++;
            else { failed++; await Log(ctx.RunId, "Error", $"    PersonCreate blocked/failed for SourceId={obj.SourceId}: {outcome.Error}"); }
        }

        await Log(ctx.RunId, "Info", $"    PersonCreate: created={created} skipped={skipped} failed={failed}.");
        return new StepResult
        {
            Delta = new SyncStepDelta(0, created, 0, skipped, failed, 0),
            EmittedBatch = lastBatch
        };
    }

    private async Task<StepResult> ExecuteAssignManagerStepAsync(
        RunContext ctx, WorkflowStep step,
        List<ConnectorObject>? lastBatch, CancellationToken ct)
    {
        if (!ctx.SinkAdapter.Capabilities.SupportsAssignManager)
        {
            await Log(ctx.RunId, "Warning", $"    Sink {ctx.SinkTenant.SystemType} does not implement AssignManager — step skipped.");
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }
        if (lastBatch is null || lastBatch.Count == 0)
        {
            await LogNothingUpstreamAsync(ctx.RunId, "AssignManager step", lastBatch);
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }

        int updated = 0, skipped = 0, failed = 0;
        foreach (var obj in lastBatch)
        {
            ct.ThrowIfCancellationRequested();

            // Resolve manager from common attribute keys. Source-stamped first,
            // mapped second. Sinks decide how to interpret the value (DN, UPN, GUID).
            string? managerRef = null;
            foreach (var key in new[] { "manager", "Manager", "managerId", "managerDN", "managerUpn", "ManagerSourceId" })
            {
                if (obj.Attributes.TryGetValue(key, out var v) && v is not null)
                {
                    managerRef = v.ToString();
                    if (!string.IsNullOrWhiteSpace(managerRef)) break;
                }
            }
            if (string.IsNullOrWhiteSpace(managerRef)) { skipped++; continue; }

            try
            {
                var r = await ctx.Sink.AssignManagerAsync(obj.SourceId, managerRef!, ct);
                switch (r.Outcome)
                {
                    case SinkWriteOutcome.Updated: updated++; break;
                    case SinkWriteOutcome.Created: updated++; break;
                    case SinkWriteOutcome.Skipped: skipped++; break;
                    case SinkWriteOutcome.Failed:  failed++;  await Log(ctx.RunId, "Error", $"    AssignManager failed for {obj.SourceId}: {r.ErrorMessage}"); break;
                }
            }
            catch (Exception ex)
            {
                failed++;
                await Log(ctx.RunId, "Error", $"    AssignManager threw for {obj.SourceId}: {ex.Message}");
            }
        }

        await Log(ctx.RunId, "Info", $"    AssignManager: updated={updated} skipped={skipped} failed={failed}.");
        return new StepResult
        {
            Delta = new SyncStepDelta(0, 0, updated, skipped, failed, 0),
            EmittedBatch = lastBatch
        };
    }

    private async Task<StepResult> ExecuteAssignGroupOwnerStepAsync(
        RunContext ctx, WorkflowStep step,
        List<ConnectorObject>? lastBatch, CancellationToken ct)
    {
        if (!ctx.SinkAdapter.Capabilities.SupportsAssignGroupOwner)
        {
            await Log(ctx.RunId, "Warning", $"    Sink {ctx.SinkTenant.SystemType} does not implement AssignGroupOwner — step skipped.");
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }
        if (lastBatch is null || lastBatch.Count == 0)
        {
            await LogNothingUpstreamAsync(ctx.RunId, "AssignGroupOwner step", lastBatch);
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }

        int updated = 0, skipped = 0, failed = 0;
        foreach (var obj in lastBatch)
        {
            ct.ThrowIfCancellationRequested();

            string? ownerRef = null;
            foreach (var key in new[] { "managedBy", "owner", "Owner", "ownerId", "ownerDN", "ownerUpn" })
            {
                if (obj.Attributes.TryGetValue(key, out var v) && v is not null)
                {
                    ownerRef = v.ToString();
                    if (!string.IsNullOrWhiteSpace(ownerRef)) break;
                }
            }
            if (string.IsNullOrWhiteSpace(ownerRef)) { skipped++; continue; }

            try
            {
                var r = await ctx.Sink.AssignGroupOwnerAsync(obj.SourceId, ownerRef!, ct);
                switch (r.Outcome)
                {
                    case SinkWriteOutcome.Updated:
                    case SinkWriteOutcome.Created: updated++; break;
                    case SinkWriteOutcome.Skipped: skipped++; break;
                    case SinkWriteOutcome.Failed:  failed++;  await Log(ctx.RunId, "Error", $"    AssignGroupOwner failed for {obj.SourceId}: {r.ErrorMessage}"); break;
                }
            }
            catch (Exception ex)
            {
                failed++;
                await Log(ctx.RunId, "Error", $"    AssignGroupOwner threw for {obj.SourceId}: {ex.Message}");
            }
        }

        await Log(ctx.RunId, "Info", $"    AssignGroupOwner: updated={updated} skipped={skipped} failed={failed}.");
        return new StepResult
        {
            Delta = new SyncStepDelta(0, 0, updated, skipped, failed, 0),
            EmittedBatch = lastBatch
        };
    }

    /// <summary>
    /// A sink <c>Failed</c> result that actually means "the reference could not be
    /// resolved on IC" (the manager/owner external id matched no IC row, or the object
    /// itself isn't synced yet) rather than a genuine transport/server error. These are
    /// benign for relationship resolution — counted as skipped, not failed.
    /// </summary>
    private static bool IsUnresolvedReference(string? error)
    {
        if (string.IsNullOrEmpty(error)) return false;
        return error.Contains("404", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Not Found", StringComparison.OrdinalIgnoreCase)
            || error.Contains("No IC Identity matches", StringComparison.OrdinalIgnoreCase)
            || error.Contains("No IC group", StringComparison.OrdinalIgnoreCase)
            || error.Contains("not found", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// IC-parity relationship-resolution step ("Resolve Manager Relationships" /
    /// "Resolve ManagedBy" / "Resolve Group Owner"). This is the FUNCTIONAL Lookup
    /// arm — it no longer falls through to the Skipped default.
    ///
    /// DESIGN — the canonical Conduit→IC governance-step pattern (settled here):
    ///   Conduit is a stateless pump; it has no Objects/Identities store and cannot
    ///   resolve a reference (manager DN → manager GUID) across batches the way IC can.
    ///   So a relationship-resolution step does NOT resolve locally. It (a) reads the
    ///   raw reference attribute that the upstream Mapping step already carried on each
    ///   object (manager / managedBy / owner) and (b) hands the (object, reference) pair
    ///   to IdentityCenter via the SINK's already-proven capability calls
    ///   (<c>AssignManagerAsync</c> / <c>AssignGroupOwnerAsync</c>) — IC owns the object
    ///   store + the resolution + this is an IC-licensed feature. The same transport the
    ///   <see cref="WorkflowStepTypes.AssignManager"/>/<see cref="WorkflowStepTypes.AssignGroupOwner"/>
    ///   steps use; Lookup is the IC-parity-named relationship resolver over it.
    ///
    /// GATING: functional only when the sink advertises the relevant capability — today
    ///   only the IdentityCenter sink does. A non-IC sink clean-skips (no crash, truthful
    ///   Skipped count). Same-source=target is harmless: the references are just pushed.
    ///
    /// IC OBJECTS-TABLE SINK (the common AD→IC case): SKIP the per-object calls entirely.
    ///   IdentityCenter resolves manager/managedBy/owner references ITSELF during bulk
    ///   ingest — its <c>/api/objects/bulk</c> path enqueues
    ///   <c>SyncRelationshipRepository.ResolveManagerRelationshipsAsync</c>, which resolves
    ///   each AD DN → ObjectId across the whole batch. The Conduit per-object calls would
    ///   target IC's PEOPLE endpoint (<c>PATCH /api/identities/{id}/manager</c>), which
    ///   resolves against <c>Identities.PrimaryEmail</c> and correctly REFUSES an AD DN —
    ///   so every call came back Skipped, making the step lie ("resolved=0 skipped=ALL"
    ///   while IC had really resolved them) and burning IC's 100/min rate budget. For this
    ///   sink the step is now a truthful MARKER (mirrors the GroupMembership marker): it
    ///   reports the count of objects carrying a manager/owner reference as the delegated
    ///   "resolved" number, skipped/failed = 0, and makes no IC calls.
    ///
    /// IC IDENTITIES-TABLE SINK + NON-IC SINKS: KEEP the real per-object resolution below.
    ///   For an IC Identities (people) sink, <c>PATCH /api/identities/{id}/manager</c> is
    ///   the correct endpoint and a UPN/email-keyed manager resolves fully. AD's DN-keyed
    ///   manager still comes back unresolved on IC and is counted as SKIPPED (never a fake
    ///   success). Group owner is stored as-is by IC (no resolution gate). Non-IC sinks
    ///   that advertise the capability run their own real resolution with honest counts.
    /// </summary>
    /// <summary>The IC Identities column an HR source names a manager in (its employee ID).</summary>
    private const string IcManagerEmployeeIdKey = "ManagerEmployeeId";

    private async Task<StepResult> ExecuteLookupStepAsync(
        RunContext ctx, WorkflowStep step,
        List<ConnectorObject>? lastBatch, CancellationToken ct)
    {
        // The class this Lookup resolves: prefer the step's own class, fall back to the
        // project's. group/team → owner resolution; everything else → manager resolution.
        var objectClass = !string.IsNullOrWhiteSpace(step.ObjectClass)
            ? step.ObjectClass!
            : ctx.Project.ObjectClass;
        var isGroupClass =
            string.Equals(objectClass, "group", StringComparison.OrdinalIgnoreCase)
            || string.Equals(objectClass, "team", StringComparison.OrdinalIgnoreCase);

        // Capability gate — only a sink that absorbs the relationship can run this.
        // Non-IC sinks (and an IC sink that doesn't advertise the cap) clean-skip.
        var capable = isGroupClass
            ? ctx.SinkAdapter.Capabilities.SupportsAssignGroupOwner
            : ctx.SinkAdapter.Capabilities.SupportsAssignManager;
        if (!capable)
        {
            await Log(ctx.RunId, "Warning",
                $"    Lookup step '{step.Name}': sink {ctx.SinkTenant.SystemType} does not implement " +
                $"{(isGroupClass ? "AssignGroupOwner" : "AssignManager")} relationship resolution — step skipped (no-op).");
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }

        if (lastBatch is null || lastBatch.Count == 0)
        {
            await LogNothingUpstreamAsync(ctx.RunId, $"Lookup step '{step.Name}'", lastBatch);
            return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
        }

        var refKeys = isGroupClass
            ? new[] { "managedBy", "owner", "Owner", "ownerId", "ownerDN", "ownerUpn" }
            : new[] { "manager", "Manager", "managerId", "managerDN", "managerUpn", "ManagerSourceId" };

        // IC Objects-table sink: relationship resolution (manager / managedBy / owner)
        // is performed by IdentityCenter ITSELF during bulk ingest — its /api/objects/bulk
        // path enqueues SyncRelationshipRepository.ResolveManagerRelationshipsAsync, which
        // resolves each AD manager/owner DN → ObjectId across the whole batch. The Conduit
        // per-object resolution calls hit IC's PEOPLE endpoint (/api/identities/{id}/manager),
        // which correctly refuses an AD DN → every call comes back Skipped. That made the
        // step report "resolved=0 skipped=ALL" while IC had in fact resolved the references,
        // AND burned the IC API's 100/min rate budget on calls that can never succeed.
        // So for an Objects-table IC sink this is a truthful MARKER (mirroring the
        // GroupMembership marker): no per-object calls, and we report the meaningful number
        // — how many objects in the batch actually carry a manager/managedBy/owner reference
        // for IC to resolve — as a delegated count, with skipped/failed = 0.
        var sinkIsIdentityCenter =
            string.Equals(ctx.SinkAdapter.SystemType, "IdentityCenter", StringComparison.OrdinalIgnoreCase);
        var sinkTableIsObjects =
            string.IsNullOrWhiteSpace(ctx.Project.SinkTable)
            || string.Equals(ctx.Project.SinkTable, "Objects", StringComparison.OrdinalIgnoreCase);
        if (sinkIsIdentityCenter && sinkTableIsObjects)
        {
            int delegatedRefs = 0;
            foreach (var obj in lastBatch)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var key in refKeys)
                {
                    if (obj.Attributes.TryGetValue(key, out var v) && v is not null
                        && !string.IsNullOrWhiteSpace(v.ToString()))
                    {
                        delegatedRefs++;
                        break;
                    }
                }
            }

            var relationshipLabel = isGroupClass ? "owner" : "manager";
            await Log(ctx.RunId, "Info",
                $"    Lookup step '{step.Name}': {relationshipLabel} resolution for Objects-table IdentityCenter syncs " +
                $"is performed by IdentityCenter during bulk ingest (DN → ObjectId) — marker step delegated (no-op). " +
                $"{delegatedRefs} object(s) carried a {relationshipLabel} reference for IC to resolve.");

            // SYNC-COUNT-01: the delegated references are reported in the line above, not as
            // Updated. Counted as Updated they were added to the run's written-object total
            // (lab: 444 + 16 of 1,370 "updated" a run were these, for no write). No per-object
            // IC calls were made, so nothing was updated, skipped or failed by this step.
            return new StepResult
            {
                Delta = new SyncStepDelta(0, 0, 0, 0, 0, 0),
                EmittedBatch = lastBatch
            };
        }

        // HR-MANAGER-01 (the Granite walk, 2026-11-04: an HR file's 42 managers, resolved=0): an IC
        // Identities-table sink links a manager named by EMPLOYEE ID itself, after each bulk batch
        // (ManagerEmployeeId -> the person carrying that EmployeeId), so a manager later in the file
        // than their report still resolves. Per-object calls for those rows would only race that and
        // spend the IC API's rate budget; they are counted as delegated, like the Objects marker above.
        var sinkTableIsIdentities = sinkIsIdentityCenter
            && string.Equals(ctx.Project.SinkTable, "Identities", StringComparison.OrdinalIgnoreCase);
        int resolved = 0, skipped = 0, failed = 0, delegatedToIc = 0;
        foreach (var obj in lastBatch)
        {
            ct.ThrowIfCancellationRequested();

            if (sinkTableIsIdentities && !isGroupClass
                && obj.Attributes.TryGetValue(IcManagerEmployeeIdKey, out var hrManager)
                && hrManager is not null && !string.IsNullOrWhiteSpace(hrManager.ToString()))
            {
                delegatedToIc++;
                continue;
            }

            string? reference = null;
            foreach (var key in refKeys)
            {
                if (obj.Attributes.TryGetValue(key, out var v) && v is not null)
                {
                    reference = v.ToString();
                    if (!string.IsNullOrWhiteSpace(reference)) break;
                }
            }
            // No reference on this object (most objects have no manager/owner) — not an
            // error; just nothing to resolve.
            if (string.IsNullOrWhiteSpace(reference)) { skipped++; continue; }

            try
            {
                var r = isGroupClass
                    ? await ctx.Sink.AssignGroupOwnerAsync(obj.SourceId, reference!, ct)
                    : await ctx.Sink.AssignManagerAsync(obj.SourceId, reference!, ct);
                switch (r.Outcome)
                {
                    case SinkWriteOutcome.Updated:
                    case SinkWriteOutcome.Created:
                        resolved++;
                        break;
                    case SinkWriteOutcome.Skipped:
                        // IC could not resolve the reference (e.g. AD manager DN vs IC's
                        // PrimaryEmail match) — truthfully a skip, not a success.
                        skipped++;
                        break;
                    case SinkWriteOutcome.Failed:
                        // Distinguish an UNRESOLVED reference from a genuine failure.
                        // IC returns 404 when the manager external id (an AD manager DN)
                        // doesn't match Identities.PrimaryEmail, and the sink returns a
                        // "No IC Identity matches" fail when the object/group itself isn't
                        // synced yet. Both are benign "nothing to resolve" outcomes — count
                        // them as SKIPPED, not failed, so an AD source (DN-keyed managers)
                        // doesn't paint the step/run red. Reserve `failed` for real errors
                        // (5xx, transport, unexpected).
                        if (IsUnresolvedReference(r.ErrorMessage))
                        {
                            skipped++;
                        }
                        else
                        {
                            failed++;
                            await Log(ctx.RunId, "Error",
                                $"    Lookup resolve failed for {obj.SourceId}: {r.ErrorMessage}");
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                failed++;
                await Log(ctx.RunId, "Error", $"    Lookup resolve threw for {obj.SourceId}: {ex.Message}");
            }
        }

        await Log(ctx.RunId, "Info",
            $"    Lookup ({(isGroupClass ? "group owner" : "manager")} resolution): resolved={resolved} skipped={skipped} failed={failed}"
            + (delegatedToIc > 0 ? $"; {delegatedToIc} named by manager employee ID, linked by IdentityCenter after each batch." : "."));

        // Updated = links actually resolved on IC. Skipped covers both "no reference"
        // and "IC could not resolve" — the log line above disambiguates. EmittedBatch
        // is passed through so a later step in the same workflow can still consume it.
        return new StepResult
        {
            Delta = new SyncStepDelta(0, 0, resolved, skipped, failed, 0),
            EmittedBatch = lastBatch
        };
    }

    private async Task<StepResult> ExecuteCustomStepAsync(RunContext ctx, WorkflowStep step, CancellationToken ct)
    {
        // Reserved for future plugin extensibility. Log + no-op.
        await Log(ctx.RunId, "Info", $"    Custom step '{step.Name}' is a no-op placeholder.");
        return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
    }

    /// <summary>
    /// Phase 8. Router arm for the named governance MARKER steps (LicenseSync /
    /// SignInLogSync / UsageReportSync / AppRoleSync / GroupMembership). The ACTUAL
    /// data movement is done elsewhere (the dedicated data-class Mapping workflows for
    /// the four cloud streams; the membership second pass inside the group Mapping
    /// step). These named steps exist for IC-parity visibility, so this arm just logs
    /// a clean, capability-aware Skip — benign, never a failure, never a license block.
    /// The message distinguishes "this sink can absorb X (handled on its data-class /
    /// membership pass)" from "this sink does not support X" so the run log reads as a
    /// capability statement, not an error.
    /// </summary>
    private async Task<StepResult> GovernanceMarkerSkipAsync(
        RunContext ctx, WorkflowStep step, bool sinkSupports, string capabilityLabel, CancellationToken ct)
    {
        if (sinkSupports)
        {
            await Log(ctx.RunId, "Info",
                $"    Step '{step.Name}': {capabilityLabel} is performed on this sink's dedicated " +
                $"data-class/membership pass — marker step skipped (no-op).");
        }
        else
        {
            await Log(ctx.RunId, "Info",
                $"    Step '{step.Name}': sink {ctx.SinkTenant.SystemType} does not support {capabilityLabel} — " +
                $"step skipped (capability not available; not an error, not a license block).");
        }
        return new StepResult { Delta = new SyncStepDelta(0, 0, 0, 1, 0, 0) };
    }

    // ─── Mapping-step pump (the Phase-2 source→mapping→sink loop) ────────────

    private readonly record struct PumpResult(
        SyncStepDelta Delta,
        SyncCursor? NewCursor,
        bool WasIncremental,
        bool ReadWasComplete,
        int PendingEffects,
        List<ConnectorObject> EmittedBatch);

    private async Task<PumpResult> PumpAsync(
        RunContext ctx,
        IReadOnlyList<AttributeMapping> mappings,
        SyncProjectScope scope,
        string objectClass,
        WorkflowStep? step,
        bool needEmitted,
        CancellationToken ct)
    {
        var run = ctx.RunId;
        var project = ctx.Project;
        var source = ctx.Source;
        var sink = ctx.Sink;
        var sourceAdapter = ctx.SourceAdapter;
        var sinkAdapter = ctx.SinkAdapter;
        var sinkTenant = ctx.SinkTenant;

        // Per-step tag names (ASSIGN-EXISTING-ONLY). Parsed once from THIS step's
        // free-form Configuration JSON. When set, each emitted object is stamped with a
        // "_tags" pseudo-attribute (comma-joined) that the IC sink lifts into the typed
        // Tags[] on the bulk-upsert item. IC then resolves the names to EXISTING Tag
        // rows and applies ObjectTags — unknown names are skipped server-side, never
        // created. Empty/missing config = no tagging (back-compat).
        var stepTagNames = ParseStepTagNames(step?.Configuration);
        var stepTagsCsv = stepTagNames.Count > 0 ? string.Join(",", stepTagNames) : null;
        // UC009-F4: say what was parsed, so a step whose tags never reach IC is visible in
        // the run log instead of silently reporting "updated". Pinned by SyncStepTagLogTests.
        if (step is not null)
            await Log(run, "Info", stepTagNames.Count > 0
                ? $"    Step '{step.Name}': tags = {string.Join(", ", stepTagNames)}"
                : $"    Step '{step.Name}': no tags");

        // Recover the prior incremental cursor if the source supports it.
        //
        // V25 per-STEP cursor: each per-class Mapping step owns its OWN high-water
        // mark. When a step is supplied (the Workflow path) we read THIS step's
        // IncrementalCursor — never the project-level/last-run value — so the user
        // step's cursor can never be clobbered by the group step's, and vice-versa.
        //
        // The legacy single-pass path (no Workflows yet) has no step; it falls back to
        // the last successful RUN's cursor (SyncRuns.[Cursor]) exactly as before, so
        // that back-compat behavior is unchanged.
        SyncCursor? priorCursor = null;
        if (sourceAdapter.Capabilities.SupportsIncremental)
        {
            if (step is not null)
            {
                if (!string.IsNullOrEmpty(step.IncrementalCursor))
                {
                    priorCursor = new SyncCursor
                    {
                        Token = step.IncrementalCursor!,
                        IssuedAt = step.CursorUpdatedAt ?? DateTime.UtcNow
                    };
                    await Log(run, "Info", $"    Incremental: resuming step '{step.Name}' from its own cursor (updated {(step.CursorUpdatedAt?.ToString("o") ?? "unknown")}).");
                }
                else
                {
                    await Log(run, "Info", $"    Incremental: step '{step.Name}' has no prior cursor — running full enumeration for this class.");
                }
            }
            else
            {
                var last = await _runRepo.GetLastSuccessfulAsync(project.Id);
                if (last is not null && !string.IsNullOrEmpty(last.Cursor))
                {
                    priorCursor = new SyncCursor { Token = last.Cursor!, IssuedAt = last.StartedAt };
                    await Log(run, "Info", $"    Incremental: resuming from last-run cursor issued {last.StartedAt:o} (legacy project-level path).");
                }
                else
                {
                    await Log(run, "Info", "    Incremental: no prior cursor — running full enumeration.");
                }
            }
        }

        var sinkCaps = sinkAdapter.Capabilities;
        var batchSize = sinkCaps.SupportsBulk && sinkCaps.MaxBatchSize > 1 ? sinkCaps.MaxBatchSize : 1;

        // Sink-side skip-unchanged. Opt-in per project. Load-once: pull the whole
        // (project, sink) content-hash map at run start and reuse it across the hot
        // loop — no per-record SELECT. Records whose mapped payload hashes to the
        // stored value are skipped instead of re-pushed.
        //
        // Correctness: an empty map (first run, or a record never seen before)
        // means every record is treated as changed and written normally. Failed
        // writes never get a stored hash, so a retry re-writes them. Records with
        // no stable SourceId are never skipped. When in doubt, write.
        //
        // The "license" class is EXEMPT: IC's stale-deactivate pass treats any
        // assignment the run did not re-assert as revoked, so a hash-skipped (but
        // still present) license row would be falsely deactivated. Every license
        // row must reach the sink every run. Row counts are small (per-user,
        // per-SKU); the hourly re-POST is cheap and kills hash-suppression as a
        // fake-pass source.
        var isLicenseClass = string.Equals(objectClass, "license", StringComparison.OrdinalIgnoreCase);
        bool skipUnchanged = project.SkipUnchanged && !isLicenseClass;
        // Partial scope = BaseDN-scoped or include/exclude DN lists: the read is a slice of the
        // class, not its population (see the delete-detection gate below for what that rules out).
        var scopeIsPartial =
            !string.IsNullOrWhiteSpace(scope.BaseDN)
            || !string.IsNullOrWhiteSpace(scope.IncludedBaseDNs)
            || !string.IsNullOrWhiteSpace(scope.ExcludedBaseDNs);
        // SYNC-HASH-01: the skip-unchanged memory of a partial-scope step is its OWN, keyed by the
        // step. With one slot per (class, record), a full "user" step and a scoped "Contractor" step
        // that stamps _tags each found the other's hash for the same 448 contractors and rewrote
        // them every run (896 writes an hour on the lab, nothing changed in AD). The class key stays
        // the class-population registry delete-detection diffs against; a partial step never
        // tombstones, so it never needs that registry.
        var hashKey = HashScopeKey(objectClass, scopeIsPartial ? step?.Id : null);
        Dictionary<string, SinkHashEntry> priorHashes = skipUnchanged
            ? await _hashRepo.LoadMapAsync(project.Id, sinkTenant.Id, hashKey)
            : new Dictionary<string, SinkHashEntry>(StringComparer.Ordinal);
        if (skipUnchanged)
            await Log(run, "Info", hashKey == objectClass
                ? $"    Skip-unchanged ON; loaded {priorHashes.Count} prior sink hash(es) for class '{objectClass}'."
                : $"    Skip-unchanged ON; loaded {priorHashes.Count} prior sink hash(es) for this step (partial scope keeps its own, apart from class '{objectClass}').");
        else if (project.SkipUnchanged && isLicenseClass)
            await Log(run, "Info", "    Skip-unchanged EXEMPT for class 'license': every row is re-asserted each run so IC's stale-deactivate pass stays truthful.");
        var writtenHashes = new List<KeyValuePair<string, string>>(256);

        // Source-declared volatile attributes (per-attempt timestamps) are excluded
        // from the content hash so they alone never force a re-ingest. Empty for
        // every connector that doesn't declare any — hash values are bit-identical
        // to before in that case.
        var hashVolatile = sourceAdapter.Capabilities.HashVolatileAttributes.Count > 0
            ? new HashSet<string>(sourceAdapter.Capabilities.HashVolatileAttributes, StringComparer.OrdinalIgnoreCase)
            : null;

        // Bounded refresh — ONLY for sources that declare HashVolatileAttributes.
        // Excluding volatile freshness attributes (sqlLastScannedAt etc.) means a
        // stable healthy record can stay hash-identical forever, so the sink-side
        // freshness column ages and the sink falsely reports it Stale (IC flips
        // IsOnline after a 7-day window). Fix: a hash-matched record is skipped
        // ONLY if it was last actually sent within the TTL; past that it re-ingests
        // so the volatile attributes refresh. 3 days = half IC's staleness window,
        // so a healthy server always refreshes well before flipping Stale. Sources
        // with no volatile attributes keep the exact prior semantics: hash match =
        // skip, regardless of age.
        var refreshCutoff = hashVolatile is not null
            ? DateTime.UtcNow - SinkHashRefreshTtl
            : (DateTime?)null;

        // ── Phase 2.2 delete-detection setup ────────────────────────────────────
        // Tombstoning is opt-in by SINK CAPABILITY (only IC implements the reversible
        // soft-delete contract). It runs INDEPENDENTLY of skip-unchanged, so we load
        // the prior-synced id set even when skip-unchanged is off — otherwise a
        // project that doesn't opt into skip-unchanged could never detect leavers.
        //
        // V26 per-CLASS scope: the prior set is the SinkRecordHashes keys for THIS
        // (project, sink, objectClass). Before V26 the registry was shared by every
        // class in the project, so a two-class project's user step diffed the WHOLE
        // registry against user-only seen ids and tombstoned every group record
        // (and vice versa). Scoping the load, diff, prune, and registry write to
        // this pump's class is the fix — plus the existing per-connection scoping.
        var tombstoneSink = sink as ITombstoneEmittingSink;
        // SOURCE-side veto: a discovery-style source (SQL Discovery) declares that
        // a missing record is NOT evidence of deletion — a failed scan and a
        // decommission look identical from the read. Nulling the sink handle here
        // disables BOTH tombstone paths (diff-based and source-emitted) and the
        // prior-id registry maintenance for this pump, by construction.
        if (tombstoneSink is not null && sourceAdapter.Capabilities.SuppressDeleteDetection)
        {
            await Log(run, "Info",
                $"    Delete-detection DISABLED: source connector {sourceAdapter.SystemType} declares SuppressDeleteDetection (a missing record is not evidence of deletion). Upsert-only.");
            tombstoneSink = null;
        }
        // EVENT records (sign-ins, directory audit) are append-only and read over a window
        // of days, so an event "disappearing" from a read is the window moving on, NOT a
        // deletion. Never tombstone them. EVENT-LOG-NO-REMOVAL-01 (2027-01-01): the audit
        // log was missing here, so every daily run held its removals (881 of 992 "gone")
        // and ended partial; accepting that hold would have removed the audit trail.
        if (tombstoneSink is not null && EventLogClasses.AgesOutAtSource(objectClass))
        {
            await Log(run, "Info",
                $"    Delete-detection DISABLED for class '{objectClass}': its events are append-only and age out of the source's window — a missing event is expiry, not deletion. Upsert-only.");
            tombstoneSink = null;
        }
        // License rows are not directory objects: their SourceIds ("{userId}:{skuId}")
        // match nothing in IC's Objects table, and revocation is handled by the sink's
        // SyncStartedAt stale-deactivate pass. Tombstone-diffing this class would only
        // emit mis-keyed soft-deletes at the objects endpoint.
        if (tombstoneSink is not null && isLicenseClass)
        {
            await Log(run, "Info",
                "    Delete-detection DISABLED for class 'license': revocation is handled by IC's SyncStartedAt stale-deactivate pass, and license SourceIds are not object ids. Upsert-only.");
            tombstoneSink = null;
        }
        var deleteDetectionOn = tombstoneSink is not null;
        HashSet<string> priorIdsForDelete;
        if (deleteDetectionOn && (!skipUnchanged || hashKey != objectClass))
        {
            var map = await _hashRepo.LoadMapAsync(project.Id, sinkTenant.Id, objectClass);
            priorIdsForDelete = new HashSet<string>(map.Keys, StringComparer.Ordinal);
        }
        else
        {
            // Reuse the already-loaded skip-unchanged map keys when both are on.
            priorIdsForDelete = new HashSet<string>(priorHashes.Keys, StringComparer.Ordinal);
        }
        // Every stable SourceId seen this run — INCLUDING skipped-unchanged records,
        // which are still present in the source and must NOT be tombstoned.
        var seenSourceIds = deleteDetectionOn
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;
        if (deleteDetectionOn)
            await Log(run, "Info", $"    Delete-detection ARMED (sink supports tombstones); loaded {priorIdsForDelete.Count} prior id(s) for class '{objectClass}'. Emission gated on a COMPLETE source read.");

        // Fix 2: source-emitted tombstones (Attributes["_deleted"] == true; AD
        // recycle-bin pass on incremental runs, Entra delta @removed). These are
        // NOT live objects: they must never be mapped/upserted, never hashed,
        // never counted as seen, never enter the emitted batch. Their SourceIds
        // are collected here and forwarded through the sink's tombstone contract
        // after the read (same safety gates as the diff path).
        var sourceTombstoneIds = new List<string>();

        await Log(run, "Info",
            $"    Source={ctx.SourceTenant.Name} ({ctx.SourceTenant.SystemType}) → Sink={sinkTenant.Name} ({sinkTenant.SystemType}); ObjectClass={objectClass}; Mappings={mappings.Count}; BatchSize={batchSize}; Incremental={sourceAdapter.Capabilities.SupportsIncremental}; SkipUnchanged={skipUnchanged}.");

        // Attribute projection hint. We know EXACTLY which source attributes this
        // step maps, so stamp them onto the scope (in-memory, not persisted). A
        // source connector that honors the hint (AD does) then requests only those
        // attributes + its own structural floor instead of every attribute — the
        // dominant cost in a large directory read. Sources that ignore the hint are
        // unaffected. We only set it when there's at least one mapped attribute; an
        // empty list would (correctly) read nothing useful, so leave null = read-all
        // in that degenerate case. The connector always re-adds its structural set,
        // so a mapped attribute that the connector also needs is never double-trouble.
        var mappedSourceAttrs = mappings
            .SelectMany(m => Conduit.Mapping.MappingRowExpression.SourceAttributesOf(m.SourceAttribute, m.TransformExpr))
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        scope.RequestedAttributes = mappedSourceAttrs.Count > 0 ? mappedSourceAttrs : null;
        // GRAPH-COLLECTION-01: hand the step's own settings to the source (in-memory, not persisted), so a
        // per-step source option such as a Graph collection's path reaches the read.
        scope.StepConfiguration = step?.Configuration;

        // V23: read THIS step's object class (resolved by the caller as
        // step.ObjectClass ?? project.ObjectClass), not the project-level one. Each
        // Mapping step is its own complete per-class read — its own cursor, its own
        // scope, its own skip-unchanged / tombstone diff — so threading the class here
        // is the whole behavioural change: one project, N per-class pumps.
        var enumeration = await source.EnumerateAsync(objectClass, scope, priorCursor, ct);
        var wasIncremental = enumeration.IsIncremental;

        var buffer = new List<ConnectorObject>(Math.Min(batchSize, 256));
        // Parallel to buffer: the content hash of each buffered record (null when
        // not computable). FlushAsync caches the hash only for records the sink
        // actually accepted, so failures don't poison the cache.
        var bufferHashes = new List<string?>(Math.Min(batchSize, 256));
        var emitted = new List<ConnectorObject>(256);
        // Group-membership second pass: when this step is a group class, capture each
        // group's source id + its member ids here and push them to the sink AFTER the
        // object upserts drain (groups + members must already exist sink-side). Only
        // populated for the "group" class + a sink that absorbs membership; otherwise
        // it stays empty and the second pass is a no-op.
        var groupMembershipBuffer = new List<GroupMembership>();
        // SYNC-MEMBERS-01: AD member edges to well-known-SID foreign security principals
        // (Authenticated Users, Interactive, ...) left out of the push; see IsWellKnownForeignPrincipal.
        var wellKnownPrincipalEdges = 0;
        var sourceIsActiveDirectory = string.Equals(sourceAdapter.SystemType, "ActiveDirectory", StringComparison.OrdinalIgnoreCase);
        var protectionFactsTravel = sourceIsActiveDirectory
            && string.Equals(sinkAdapter.SystemType, "IdentityCenter", StringComparison.OrdinalIgnoreCase);
        // Capture membership only on a group-like step into a sink that absorbs it.
        // Conduit native class names are lowercase; compare case-insensitively.
        // "team" and "site" carry member edges in Attributes["members"] exactly like
        // "group" (a site's members are its backing M365 group's members).
        // "directoryrole" carries its holders in Attributes["members"] the same way a group does, and
        // the IC membership endpoint resolves the container by SourceUniqueId regardless of class — so
        // a directory role persists role -> holder edges through the identical second pass.
        var captureGroupMembership =
            (string.Equals(objectClass, "group", StringComparison.OrdinalIgnoreCase)
             || string.Equals(objectClass, "team", StringComparison.OrdinalIgnoreCase)
             || string.Equals(objectClass, "site", StringComparison.OrdinalIgnoreCase)
             || string.Equals(objectClass, "directoryrole", StringComparison.OrdinalIgnoreCase))
            && sink is IGroupMembershipEmittingSink;
        int read = 0, created = 0, updated = 0, skipped = 0, failed = 0, pendingEffects = 0, ttlRefreshed = 0;

        var mappingPlan = new ConnectorMappingPlan(mappings);
        var progress = Stopwatch.StartNew();

        await foreach (var sourceObj in enumeration.Objects.WithCancellation(ct))
        {
            read++;

            // Fix 2: divert source-emitted tombstone records BEFORE mapping. A
            // tombstone is not a live object — upserting it would resurrect an
            // AD recycle-bin entry as a live sink record. Collect its id for the
            // post-read tombstone emission and skip everything else (mapping,
            // seenSourceIds, skip-unchanged hashing, the emitted batch).
            if (sourceObj.Attributes.TryGetValue("_deleted", out var deletedFlag)
                && deletedFlag is bool isDeleted && isDeleted)
            {
                if (!string.IsNullOrEmpty(sourceObj.SourceId))
                    sourceTombstoneIds.Add(sourceObj.SourceId);
                continue;
            }

            if (!sourceObj.Attributes.ContainsKey("_source"))
                sourceObj.Attributes["_source"] = sourceAdapter.SystemType;

            var sinkObj = mappingPlan.Apply(sourceObj);

            if (!sinkObj.Attributes.ContainsKey("_source"))
                sinkObj.Attributes["_source"] = sourceAdapter.SystemType;

            // PROTECTED-MARKS-01: before skip-unchanged, so an object whose only news is its protection is rewritten.
            if (protectionFactsTravel)
                MemberScopeRule.CarryProtectionFacts(sourceObj.Attributes, sinkObj.Attributes);

            // Capture group membership BEFORE skip-unchanged: members can change
            // without the group's mapped attributes changing, so unchanged groups must
            // still emit their current member set. Read from the RAW sourceObj bag, not
            // sinkObj: ConnectorMappingPlan only keeps mapped attributes, and the member
            // attribute is intentionally NOT in most templates — the cloud sources
            // (Entra/GWS/AWS) emit "members" (member GUIDs/ids) unconditionally; AD
            // emits "member" (DNs) only when the group step maps it. Key the edge on
            // sinkObj.SourceId (== sourceObj.SourceId, the SourceUniqueId the upsert used).
            if (captureGroupMembership && !string.IsNullOrEmpty(sinkObj.SourceId))
            {
                if (!sourceObj.Attributes.TryGetValue("members", out var memberVal))
                    sourceObj.Attributes.TryGetValue("member", out memberVal);
                var memberIds = CoerceToStringList(memberVal);
                if (sourceIsActiveDirectory)
                    wellKnownPrincipalEdges += memberIds.RemoveAll(IsWellKnownForeignPrincipal);
                // EMPTY-GROUP-RECONCILE-01 (UC040-F59): a group read with no members is named to the sink too, so the
                // members it lost are reconciled away and its count says zero. It was left out, and a group whose
                // last member left kept that member on the sink side for good.
                if (MemberScopeRule.MemberListGoesToSink(memberIds.Count, sourceIsActiveDirectory))
                    groupMembershipBuffer.Add(new GroupMembership(sinkObj.SourceId, memberIds));
            }

            // Stamp the source CONNECTION name (the domain, e.g. "domain.local2")
            // onto every record so the IC sink can use it as the upsert Source.
            // IC auto-seeds a DirectoryConnection named exactly this value and
            // groups the objects under a domain node — matching IC's native
            // domain nodes instead of a literal "Conduit" node. Mirrors how
            // "_source" carries the SystemType (→ IC's OriginalSource); this
            // internal "_" key is lifted out by the sink, never written as a
            // real ObjectAttribute. ConnectorMappingPlan returns a fresh object that
            // doesn't carry "_"-prefixed keys, so stamp it on sinkObj here.
            // SOURCE-CONNECTION-STAMP-01 (2026-12-21): a source may name the connection a record belongs to (SQL
            // Discovery stamps the AD connection on a host AD already holds, so the scan enriches that computer). The
            // mapping plan drops "_" keys, so that stamp was lost and every scanned host became a second object under
            // the discovery project's own name. The source's stamp wins; the project's source name is the fallback.
            if (!sinkObj.Attributes.ContainsKey("_sourceConnection")
                && SourceConnectionStamp(sourceObj, ctx.SourceTenant.Name) is { } sourceConnection)
                sinkObj.Attributes["_sourceConnection"] = sourceConnection;

            // Stamp this step's tag names so the IC sink can apply them as ObjectTags.
            // Mirrors "_sourceConnection": an internal "_"-key the sink lifts out and
            // never writes as a real ObjectAttribute. ConnectorMappingPlan returns a fresh
            // object without "_"-keys, so stamp on sinkObj here.
            if (stepTagsCsv is not null && !sinkObj.Attributes.ContainsKey("_tags"))
                sinkObj.Attributes["_tags"] = stepTagsCsv;

            if (!string.IsNullOrWhiteSpace(project.TargetContainer) && !sinkObj.Attributes.ContainsKey("targetOU"))
                sinkObj.Attributes["targetOU"] = project.TargetContainer;

            // Fix 6: only accumulate the full emitted list when a later step in
            // this workflow actually consumes it — otherwise this is pure memory
            // growth proportional to the directory size.
            if (needEmitted)
                emitted.Add(sinkObj);

            // Delete-detection: record EVERY stable id seen this run, BEFORE the
            // skip-unchanged gate below. A skipped-unchanged record is still present
            // in the source — it must count as "seen" so it is never tombstoned.
            if (seenSourceIds is not null && !string.IsNullOrEmpty(sinkObj.SourceId))
                seenSourceIds.Add(sinkObj.SourceId);

            // Skip-unchanged gate. Only applies when opt-in AND the record carries
            // a stable external id. Compute the hash once; reuse it on write.
            string? hash = null;
            if (skipUnchanged && !string.IsNullOrEmpty(sinkObj.SourceId))
            {
                hash = ComputeContentHash(sinkObj, hashVolatile);
                if (priorHashes.TryGetValue(sinkObj.SourceId, out var prev) && prev.ContentHash == hash)
                {
                    if (refreshCutoff is null || prev.UpdatedAt >= refreshCutoff.Value)
                    {
                        skipped++;
                        continue;
                    }
                    // Hash-stable but past the refresh TTL: force a re-ingest so the
                    // sink's volatile freshness attributes update. The successful
                    // write refreshes UpdatedAt via the end-of-run hash upsert.
                    ttlRefreshed++;
                }
            }

            buffer.Add(sinkObj);
            bufferHashes.Add(hash);

            if (buffer.Count >= batchSize)
            {
                var delta = await FlushAsync(sink, buffer, bufferHashes, writtenHashes, run, project.Id, sinkTenant.Id, sinkAdapter.SystemType, ct);
                created += delta.Created; updated += delta.Updated; skipped += delta.Skipped; failed += delta.Failed; pendingEffects += delta.Pending;
                buffer.Clear();
                bufferHashes.Clear();
            }

            // Throttle UI counter writes to ~every 2.5s rather than every N records.
            if (progress.ElapsedMilliseconds >= 2500)
            {
                await _runRepo.UpdateCountersAsync(run, read, created, updated, skipped, failed);
                progress.Restart();
            }
        }

        if (buffer.Count > 0)
        {
            var delta = await FlushAsync(sink, buffer, bufferHashes, writtenHashes, run, project.Id, sinkTenant.Id, sinkAdapter.SystemType, ct);
            created += delta.Created; updated += delta.Updated; skipped += delta.Skipped; failed += delta.Failed; pendingEffects += delta.Pending;
            buffer.Clear();
            bufferHashes.Clear();
        }

        if (ttlRefreshed > 0)
            await Log(run, "Info", $"    Bounded refresh: {ttlRefreshed} hash-unchanged record(s) re-ingested anyway (last sent > {SinkHashRefreshTtl.TotalDays:0} days ago) to keep volatile freshness attributes current.");

        // Persist hashes for records the sink accepted this run. Done once at the
        // end (bounded by the change set) so the next run can skip them. V26:
        // scoped to this pump's class.
        if (skipUnchanged && writtenHashes.Count > 0)
        {
            try { await _hashRepo.UpsertManyAsync(project.Id, sinkTenant.Id, hashKey, writtenHashes); }
            catch (Exception ex) { await Log(run, "Warning", $"    Could not persist sink hashes: {ex.Message}"); }
        }

        // Complete-read sentinel. Computed unconditionally because three consumers
        // need it: the diff-based tombstone gate, the source-emitted tombstone gate,
        // and the caller's cursor-seeding gate (Fix 2). Sources that don't implement
        // it report false (the safe default).
        bool readWasComplete;
        try { readWasComplete = enumeration.WasCompleteRead(); }
        catch { readWasComplete = false; }
        // The source's proof that an empty read is the real answer; worth nothing without a complete read.
        bool emptyIsTheAnswer;
        try { emptyIsTheAnswer = readWasComplete && enumeration.EmptyIsTheAnswer(); }
        catch { emptyIsTheAnswer = false; }

        // ── Phase 2.2 delete-detection + tombstone emission ─────────────────────
        // SAFETY GATE: the linchpin. We emit tombstones ONLY when EVERY one of these
        // holds. Any failure leaves the sink untouched (upsert-only this run):
        //   (1) the sink supports the reversible soft-delete contract;
        //   (2) the source proved a COMPLETE read (WasCompleteRead() == true) — a
        //       partial/failed/cancelled/truncated read is indistinguishable from a
        //       clean drain by the stream alone, so this sentinel is mandatory;
        //   (3) the run is not being torn down (no cancellation requested);
        //   (4) we have a non-empty prior id set to diff against;
        //   (5) the current read returned a plausible (non-zero) population — a
        //       "complete" read that returned ZERO live objects while we hold a
        //       non-empty prior set is treated as SUSPECT and is NOT emitted (it is
        //       almost always a silently-empty bind, not a real full depopulation);
        //   (6) Fix 2: the read was a FULL enumeration. An INCREMENTAL pass only
        //       sees records changed since the cursor, so its seen-set is partial
        //       by design — diffing the prior registry against it would tombstone
        //       every unchanged record. On incremental passes, deletes come ONLY
        //       from source-emitted tombstone records (handled below).
        // A step whose scope is PARTIAL (BaseDN-scoped, or with include/exclude DN lists) reads
        // only a SLICE of the class — diffing the whole class registry against that slice marks
        // everything outside the slice "gone from source". Observed live 2026-08-03: a dedicated
        // admin-OU user step (45 reads) tombstoned the other ~1,733 user records. A scoped read
        // is never class-complete, so diff-based delete-detection is structurally invalid for it.
        if (deleteDetectionOn && scopeIsPartial && tombstoneSink is not null && ctx.Group is { } group && step is not null && seenSourceIds is not null)
        {
            // UC017-F47: a container of a plan never tombstones on its own; it holds what it read for the plan.
            if (!readWasComplete || wasIncremental || ct.IsCancellationRequested)
            {
                group.AllStepsCompleteRead = false;
                var why = wasIncremental
                    ? "incremental (the step resumes from its cursor, so only changed records were read)"
                    : ct.IsCancellationRequested ? "cancelled" : "not complete (partial/failed/truncated)";
                await Log(run, "Warning",
                    $"    Delete-detection for class '{objectClass}' is decided across the plan, but this container's read was {why}. The plan will not be delete-detected this time. Upsert-only.");
            }
            else
            {
                try
                {
                    await _partitionGroups.RecordSeenAsync(project.Id, group.GroupId, step.Id, seenSourceIds);
                    group.ArmedSteps.Add(step.Id);
                    group.StepNames[step.Id] = step.Name;
                    await Log(run, "Info",
                        $"    Delete-detection for class '{objectClass}' is decided across the plan: this container's {seenSourceIds.Count} id(s) are held until all {group.Partition.Count} containers finish.");
                }
                catch (Exception ex)
                {
                    group.AllStepsCompleteRead = false;
                    await Log(run, "Warning", $"    Could not hold this container's ids for delete detection across the plan: {ex.Message}. The plan will not be delete-detected this time.");
                }
            }
        }
        else if (deleteDetectionOn && scopeIsPartial && tombstoneSink is not null)
        {
            await Log(run, "Info",
                $"    Delete-detection SKIPPED for class '{objectClass}': this step's scope is partial (BaseDN/include/exclude set) — its read is a slice, not the class population. Upsert-only.");
        }
        else if (deleteDetectionOn && seenSourceIds is not null && tombstoneSink is not null && !wasIncremental)
        {
            var complete = readWasComplete;

            if (!complete)
            {
                await Log(run, "Warning",
                    "    Tombstoning SKIPPED: source read was NOT complete (partial/failed/truncated). Upsert-only this run — no deletes computed.");
            }
            else if (ct.IsCancellationRequested)
            {
                await Log(run, "Warning", "    Tombstoning SKIPPED: run cancellation requested.");
            }
            else if (priorIdsForDelete.Count == 0)
            {
                await Log(run, "Info", "    Tombstoning: no prior id set (first run for this sink) — nothing to delete-detect.");
            }
            // The source's proof is about a read that returned nothing. Rows that came back and were not counted
            // as seen (no usable id) are a different fault, and are refused as before.
            else if ((read == 0 || seenSourceIds.Count == 0) && !(emptyIsTheAnswer && read == 0))
            {
                // Suspicious: a "complete" read that saw nothing, yet we have prior
                // records. Refuse to wipe the population on a likely-empty bind.
                await Log(run, "Error",
                    $"    Tombstoning REFUSED: read reported complete but saw 0 objects while {priorIdsForDelete.Count} prior id(s) exist. Treating as a suspect read — NO tombstones emitted. Investigate the source bind/filter.");
            }
            else
            {
                if (seenSourceIds.Count == 0)
                    await Log(run, "Warning",
                        $"    Tombstoning (class '{objectClass}'): the read saw nothing, and the source has shown that nothing is the answer (it read what these records hang off and found none). The {priorIdsForDelete.Count} prior record(s) are treated as gone.");
                // The delta: prior-synced ids NOT seen in this complete read = leavers.
                var disappeared = new List<string>();
                var notSpokenFor = 0;
                foreach (var priorId in priorIdsForDelete)
                {
                    if (seenSourceIds.Contains(priorId)) continue;
                    // The source says which earlier records this read could have returned. One it could not is
                    // left exactly as it is; a source that throws here has spoken for nothing.
                    bool spokenFor;
                    try { spokenFor = enumeration.SpeaksFor(priorId); }
                    catch { spokenFor = false; }
                    if (spokenFor) disappeared.Add(priorId);
                    else notSpokenFor++;
                }
                if (notSpokenFor > 0)
                    await Log(run, "Info",
                        $"    Tombstoning (class '{objectClass}'): {notSpokenFor} earlier record(s) were not seen and are left as they are: this read did not ask for that part of the class.");

                if (disappeared.Count == 0)
                {
                    // Per-class proof (V26): a multi-class project's steps each diff
                    // ONLY their own class registry, so a stable two-class run logs
                    // this line once per class with zero tombstones.
                    await Log(run, "Info", $"    Tombstoning (class '{objectClass}'): complete read, no disappeared records. Nothing to delete.");
                }
                else if (await HoldLargeRemovalAsync(run, objectClass, disappeared, priorIdsForDelete.Count - notSpokenFor,
                             ctx.AcceptedClasses?.Contains(objectClass) == true))
                {
                    // REMOVAL-HOLD-01: held, not failed: but the run says it did not finish its work, so it is seen.
                    failed++;
                }
                else
                {
                    // IC keys the soft-delete on the SAME Source string the IC sink
                    // stamps on its upserts. The sink now derives Source per-record
                    // from "_sourceConnection" (the source connection / domain name,
                    // e.g. "domain.local2"), which the orchestrator stamps above from
                    // ctx.SourceTenant.Name — with a "Conduit" fallback in the sink if
                    // the attribute is ever missing. Pass that SAME source connection
                    // name here so IC resolves the SAME auto-seeded SourceConnectionId
                    // (plus IC's SourceConnectionId SQL guard) and the delete is scoped
                    // to this connection. These two MUST agree or tombstones mis-target.
                    var icUpsertSource = !string.IsNullOrWhiteSpace(ctx.SourceTenant.Name)
                        ? ctx.SourceTenant.Name
                        : "Conduit";

                    await Log(run, "Warning",
                        $"    Tombstoning (class '{objectClass}'): complete read detected {disappeared.Count} disappeared record(s) of {priorIdsForDelete.Count} prior; emitting to sink (IC enforces a 50% cap as the backstop).");

                    try
                    {
                        // REMOVAL-HOLD-01: an administrator accepted this class's held removal on this run, so the sink's
                        // own share cap is told to let it pass (that cap is a second hold no one could lift).
                        var acceptedHere = ctx.AcceptedClasses?.Contains(objectClass) == true;
                        var emit = acceptedHere && tombstoneSink is IAcceptedRemovalTombstoneSink acceptingSink
                            ? await acceptingSink.EmitAcceptedTombstonesAsync(icUpsertSource, disappeared, ct)
                            : await tombstoneSink.EmitTombstonesAsync(icUpsertSource, disappeared, ct);
                        if (!emit.Succeeded)
                        {
                            failed++;
                            await Log(run, "Error", $"    Tombstone emission FAILED: {emit.ErrorMessage}. No prune; will retry next complete run.");
                        }
                        else if (emit.Aborted)
                        {
                            failed++;
                            await Log(run, "Error",
                                $"    Tombstone emission ABORTED by sink safety cap: {emit.AbortReason} (requested={emit.Requested}, matched={emit.Matched}). Records NOT deleted; NOT pruned.");
                        }
                        else
                        {
                            await Log(run, "Info",
                                $"    Tombstones applied: requested={emit.Requested}, matched={emit.Matched}, softDeleted={emit.SoftDeleted}.");
                        }

                        // Prune ONLY the ids the sink durably actioned, so they aren't
                        // re-emitted every run. If one reappears in the source later,
                        // a normal upsert revives it on the IC side (DeletedAt cleared)
                        // and re-registers its hash. Aborted/failed ids are NOT pruned.
                        if (emit.PrunableIds.Count > 0)
                        {
                            try
                            {
                                await _hashRepo.DeleteManyAsync(project.Id, sinkTenant.Id, objectClass, emit.PrunableIds);
                                await Log(run, "Info", $"    Pruned {emit.PrunableIds.Count} tombstoned id(s) from the sink hash registry (class '{objectClass}').");
                            }
                            catch (Exception ex)
                            {
                                await Log(run, "Warning", $"    Could not prune tombstoned ids from hash registry: {ex.Message}");
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        await Log(run, "Error", $"    Tombstone emission threw: {ex.Message}. Upsert results stand; no deletes pruned.");
                    }
                }
            }
        }

        // ── Fix 2: source-emitted tombstone forwarding ──────────────────────────
        // Records the SOURCE itself flagged deleted (AD recycle-bin pass on an
        // incremental read, Entra delta @removed). These were diverted out of the
        // upsert loop above; forward them through the sink's reversible soft-delete
        // contract under the SAME safety gates as the diff path: tombstone-capable
        // sink, complete read, no teardown. Sinks without the contract get a
        // Warning and the records are skipped entirely (never upserted as live).
        if (sourceTombstoneIds.Count > 0)
        {
            if (tombstoneSink is null)
            {
                await Log(run, "Warning",
                    $"    Source emitted {sourceTombstoneIds.Count} tombstone record(s) (class '{objectClass}') but the sink does not support the soft-delete contract — skipped (not upserted, not deleted).");
            }
            else if (!readWasComplete)
            {
                await Log(run, "Warning",
                    $"    Source-emitted tombstones SKIPPED: source read was NOT complete (partial/failed/truncated). {sourceTombstoneIds.Count} candidate(s) will be re-evaluated next run.");
            }
            else if (ct.IsCancellationRequested)
            {
                await Log(run, "Warning", "    Source-emitted tombstones SKIPPED: run cancellation requested.");
            }
            else
            {
                var icUpsertSource = !string.IsNullOrWhiteSpace(ctx.SourceTenant.Name)
                    ? ctx.SourceTenant.Name
                    : "Conduit";
                await Log(run, "Warning",
                    $"    Source emitted {sourceTombstoneIds.Count} tombstone record(s) (class '{objectClass}'); emitting to sink (sink-side safety cap still applies).");
                try
                {
                    var emit = await tombstoneSink.EmitTombstonesAsync(icUpsertSource, sourceTombstoneIds, ct);
                    if (!emit.Succeeded)
                    {
                        failed++;
                        await Log(run, "Error", $"    Source-tombstone emission FAILED: {emit.ErrorMessage}. Will retry next run.");
                    }
                    else if (emit.Aborted)
                    {
                        failed++;
                        await Log(run, "Error",
                            $"    Source-tombstone emission ABORTED by sink safety cap: {emit.AbortReason} (requested={emit.Requested}, matched={emit.Matched}).");
                    }
                    else
                    {
                        await Log(run, "Info",
                            $"    Source tombstones applied: requested={emit.Requested}, matched={emit.Matched}, softDeleted={emit.SoftDeleted}.");
                    }

                    if (emit.PrunableIds.Count > 0)
                    {
                        try
                        {
                            await _hashRepo.DeleteManyAsync(project.Id, sinkTenant.Id, objectClass, emit.PrunableIds);
                            await Log(run, "Info", $"    Pruned {emit.PrunableIds.Count} source-tombstoned id(s) from the sink hash registry (class '{objectClass}').");
                        }
                        catch (Exception ex)
                        {
                            await Log(run, "Warning", $"    Could not prune source-tombstoned ids from hash registry: {ex.Message}");
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    await Log(run, "Error", $"    Source-tombstone emission threw: {ex.Message}. Upsert results stand.");
                }
            }
        }

        // ── Group-membership second pass ────────────────────────────────────────
        // After the object upserts have drained (groups + their members now exist on
        // the sink side), push the captured group→member edges. NOT gated on
        // readWasComplete (unlike tombstones): IC's /api/objects/group-memberships/bulk
        // UPSERTS edges and never prunes absent ones, so a partial read only adds FEWER
        // edges — it can never look like a delete or a membership shrink. Membership is
        // additive; tombstones are destructive, so tombstones keep the complete-read
        // gate and this does not. Best-effort — failures are logged and the run proceeds.
        // EMPTY-GROUP-RECONCILE-01: every group empty is what an account that may not read member lists is told.
        var emptyGroupsRead = groupMembershipBuffer.Count(g => g.MemberSourceIds.Count == 0);
        if (MemberScopeRule.AllEmptyIsSuspect(groupMembershipBuffer.Count, emptyGroupsRead))
        {
            await Log(run, "Warning", MemberScopeRule.AllEmptyHeldLine(emptyGroupsRead));
            groupMembershipBuffer.Clear();
        }
        if (groupMembershipBuffer.Count > 0
            && sink is IGroupMembershipEmittingSink memSink
            && !ct.IsCancellationRequested)
        {
            // Same expression the upsert + tombstone paths use so IC resolves the
            // SAME connection the group/member objects landed under.
            var icUpsertSource = !string.IsNullOrWhiteSpace(ctx.SourceTenant.Name)
                ? ctx.SourceTenant.Name
                : "Conduit";

            // AD member values are DNs, not objectGUIDs. IC keys members by objectGUID
            // (Objects.SourceUniqueId) BUT its /api/objects/group-memberships/bulk
            // endpoint already falls back to resolving member ids against Objects.DN
            // (connection-scoped) for any id that didn't match a SourceUniqueId. That
            // DN fallback only works when the member's directory Object actually carries
            // a DN — which it now does: ConnectorMappingPlan carries distinguishedName forward
            // as "DN" for every AD object regardless of the project's mapped set (see the
            // structural DN carry-through in ConnectorMappingPlan). So AD memberships resolve
            // the same way cloud (GUID-keyed) memberships do. Cloud sources still emit
            // GUID-keyed member ids and resolve on the SourceUniqueId fast-path.
            if (string.Equals(sourceAdapter.SystemType, "ActiveDirectory", StringComparison.OrdinalIgnoreCase))
            {
                await Log(run, "Info",
                    $"    Group memberships (class '{objectClass}'): source is ActiveDirectory — member values are DNs. IC resolves them via its Objects.DN fallback (the member objects are upserted with their DN this same run). Memberships resolve like cloud sources.");
            }

            var membershipPercent = RemovalHold.DefaultMaxPercent;
            try
            {
                // A project that reads some classes from chosen containers only (accounts from two OUs, groups
                // from the whole domain) has groups naming members it never reads. Those pairs are left out and
                // counted, not failed; with nothing narrowed, a member the sink does not hold stays a failure.
                int edges;
                var membersNotHeld = 0;
                if (memSink is IScopeAwareGroupMembershipEmittingSink scopeAwareSink)
                {
                    var otherNarrowedScopes = step is null ? 0 : await _workflowRepo.CountOtherNarrowedScopesAsync(project.Id, step.Id);
                    var membershipsKey = RemovalHold.MembershipsOf(objectClass);
                    var acceptMemberships = ctx.AcceptedClasses?.Contains(membershipsKey) == true;
                    membershipPercent = RemovalHold.MembershipPercent(await ReadStoredRemovalSettingAsync(RemovalHold.StoredMembershipPercentKey));
                    var outcome = await scopeAwareSink.EmitGroupMembershipsAsync(
                        icUpsertSource, groupMembershipBuffer, MemberScopeRule.MembersOutsideReadScopeExpected(otherNarrowedScopes), ct,
                        acceptLargeRemoval: acceptMemberships, membershipRemovalPercent: membershipPercent);
                    edges = outcome.EdgesPersisted;
                    membersNotHeld = outcome.MembersNotHeld;
                    await LogMembershipHoldAsync(run, objectClass, acceptMemberships, outcome.GroupsHeld, membershipPercent);
                }
                else
                {
                    edges = await memSink.EmitGroupMembershipsAsync(icUpsertSource, groupMembershipBuffer, ct);
                }
                await Log(run, "Info",
                    $"    Group memberships: pushed {edges} edge(s) across {groupMembershipBuffer.Count} group(s){(emptyGroupsRead > 0 ? $", {emptyGroupsRead} of them read with no members" : string.Empty)}.");
                if (MemberScopeRule.LeftOutLine(membersNotHeld) is string leftOut)
                    await Log(run, "Warning", leftOut);
                if (wellKnownPrincipalEdges > 0)
                    await Log(run, "Info",
                        $"    Group memberships: left out {wellKnownPrincipalEdges} edge(s) to well-known security principals (e.g. Authenticated Users). They are built-in Windows identities, not accounts, so there is no object for them to resolve to.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                await Log(run, "Error", $"    Group-membership emission threw: {ex.Message}. Upsert results stand.");
                // The reconcile may have run before the push was found incomplete: what it held is still said.
                if (ex.Data[GroupMembershipOutcome.GroupsHeldDataKey] is int heldOnThrow)
                    await LogMembershipHoldAsync(run, objectClass, ctx.AcceptedClasses?.Contains(RemovalHold.MembershipsOf(objectClass)) == true, heldOnThrow, membershipPercent);
            }
        }

        // Maintain the per-connection, per-class prior-synced id REGISTRY.
        // Delete-detection diffs against SinkRecordHashes keys, so those keys must
        // reflect "what we last successfully synced to this sink" — INDEPENDENT of
        // skip-unchanged. When skip-unchanged is OFF we still register the ids the
        // sink accepted this run (with a sentinel hash) so the NEXT complete run can
        // detect their absence. When skip-unchanged is ON the writtenHashes above
        // already did this.
        //
        // ONLY register on a COMPLETE read. A partial read holds a partial seen-set;
        // registering it would silently drop real ids from the prior set, degrading
        // delete-detection over repeated partial runs. Skipping registration on a
        // partial read keeps the last complete registry intact (safe-leaning: a real
        // leaver may go undetected for a cycle, but a present record is never wiped).
        // Incremental passes are additive here by construction (UpsertMany never
        // removes keys), so registering their partial seen-set is safe and keeps
        // newly created records delete-detectable.
        //
        // UC017-F47: a complete, full container read of a plan also registers, under its step's own key (step:{id}), the
        // registry delete detection across the plan intersects with, so a plan is delete-detected with skip-unchanged off.
        var registersHere = !scopeIsPartial || (ctx.Group is not null && step is not null && !wasIncremental);
        if (deleteDetectionOn && registersHere && readWasComplete && !skipUnchanged && seenSourceIds is not null && seenSourceIds.Count > 0)
        {
            // Register every id seen this run (present in source). Use a sentinel
            // hash — the value is irrelevant for delete-detection (only the key is),
            // and skip-unchanged is off so no one reads it back as a content hash.
            const string registryHash = "TOMBSTONE-REGISTRY-NO-CONTENT-HASH--------00";
            var registry = new List<KeyValuePair<string, string>>(seenSourceIds.Count);
            foreach (var id in seenSourceIds)
                registry.Add(new KeyValuePair<string, string>(id, registryHash));
            try { await _hashRepo.UpsertManyAsync(project.Id, sinkTenant.Id, hashKey, registry); }
            catch (Exception ex) { await Log(run, "Warning", $"    Could not update prior-synced id registry: {ex.Message}"); }
        }

        SyncCursor? newCursor = null;
        try { newCursor = enumeration.ResolveNewCursor(); }
        catch (Exception ex)
        {
            await Log(run, "Warning", $"    Could not resolve cursor: {ex.Message}");
        }

        if (newCursor is not null && !readWasComplete)
        {
            failed++;
            await Log(run, "Error", "    Source read was incomplete; its prior checkpoint and dependent workflow checkpoints are retained for replay.");
        }

        return new PumpResult(
            new SyncStepDelta(read, created, updated, skipped, failed, 0),
            newCursor,
            wasIncremental,
            readWasComplete,
            pendingEffects,
            emitted);
    }

    // Bounded-refresh TTL for the skip-unchanged path on volatile-hash sources:
    // a hash-matched record last sent more than this long ago re-ingests anyway,
    // refreshing sink-side volatile freshness attributes (sqlLastScannedAt etc.)
    // before IC's 7-day staleness window can falsely flip the record Stale.
    private static readonly TimeSpan SinkHashRefreshTtl = TimeSpan.FromDays(3);

    // Field/unit separators for the hash canonical form (ASCII FS/US control
    // chars) — chosen so they can't collide with attribute keys or values.
    private const char HashFieldSep = '\x1f';
    private const char HashUnitSep = '\x1e';

    /// <summary>
    /// Stable SHA-256 of a mapped sink record. Attributes are sorted by key
    /// (ordinal) and serialized so the hash is order-independent. The transient
    /// "_source"/"targetOU" routing hints are included because changing the target
    /// OU IS a real change the sink must see. Base64 of the 32-byte digest = 44
    /// chars, matching SinkRecordHashes.ContentHash CHAR(44).
    /// <paramref name="volatileAttributes"/> (source-declared, usually null) names
    /// attributes excluded from the canonical form — per-attempt timestamps that
    /// would otherwise defeat skip-unchanged.
    /// </summary>
    private static string ComputeContentHash(ConnectorObject obj, HashSet<string>? volatileAttributes = null)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(obj.ObjectClass).Append(HashUnitSep);
        foreach (var key in obj.Attributes.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (volatileAttributes is not null && volatileAttributes.Contains(key))
                continue;
            sb.Append(key).Append(HashFieldSep);
            AppendHashValue(sb, obj.Attributes[key]);
            sb.Append(HashUnitSep);
        }
        var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
        var digest = System.Security.Cryptography.SHA256.HashData(bytes);
        return System.Convert.ToBase64String(digest);
    }

    /// <summary>
    /// SYNC-HASH-01: one attribute value in the canonical form. Before this a multi-valued value
    /// (AD hands every one over as a List&lt;string&gt;) and a byte[] went through Convert.ToString,
    /// which writes the TYPE NAME, so a change to proxyAddresses or a photo never moved the hash and
    /// the record was skipped as unchanged. Values are now written out, sorted ordinally (directory
    /// multi-values are unordered, so a re-ordered read is not a change); bytes as Base64.
    /// </summary>
    private static void AppendHashValue(System.Text.StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append('\x00');
                return;
            case string text:
                sb.Append(text);
                return;
            case byte[] bytes:
                sb.Append(System.Convert.ToBase64String(bytes));
                return;
            case System.Collections.IEnumerable values:
                var parts = new List<string>();
                foreach (var item in values)
                {
                    var one = new System.Text.StringBuilder();
                    AppendHashValue(one, item);
                    parts.Add(one.ToString());
                }
                parts.Sort(StringComparer.Ordinal);
                sb.Append('[').Append(string.Join(HashFieldSep, parts)).Append(']');
                return;
            default:
                sb.Append(System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
        }
    }

    /// <summary>
    /// Phase 2: flush an accumulated batch through the sink. Uses UpsertBatchAsync
    /// when the sink advertises SupportsBulk (single batch network call), else
    /// the default loops over UpsertAsync per record (identical to Phase 1).
    /// </summary>
    private readonly record struct FlushDelta(int Created, int Updated, int Skipped, int Failed, int Pending = 0);

    private async Task<FlushDelta> FlushAsync(
        IConnectorSink sink,
        List<ConnectorObject> buffer,
        List<string?> bufferHashes,
        List<KeyValuePair<string, string>> writtenHashes,
        Guid runId,
        Guid projectId,
        Guid sinkTenantId,
        string sinkSystemType,
        CancellationToken ct)
    {
        IReadOnlyList<SinkWriteResult> results;
        try
        {
            results = await sink.UpsertBatchAsync(buffer, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await Log(runId, "Error", $"    Sink bulk upsert threw for {buffer.Count} records: {ex.Message}");
            return new FlushDelta(0, 0, 0, buffer.Count);
        }

        int c = 0, u = 0, s = 0, f = 0;
        int asyncSubmitted = 0, pending = 0;
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.AsyncJob is not null)
            {
                pending++;
                var srcObj = i < buffer.Count ? buffer[i] : null;
                try
                {
                    await _asyncJobRepo.InsertAsync(new Core.SyncModels.SyncRunAsyncJob
                    {
                        SyncRunId = runId,
                        SyncProjectId = projectId,
                        TenantId = sinkTenantId,
                        SystemType = sinkSystemType,
                        JobType = r.AsyncJob.JobType,
                        JobId = r.AsyncJob.JobId,
                        ObjectExternalId = string.IsNullOrEmpty(r.AsyncJob.ObjectExternalId) ? srcObj?.SourceId : r.AsyncJob.ObjectExternalId,
                        PayloadJson = r.AsyncJob.PayloadJson,
                        State = "Pending",
                        SubmittedAt = DateTime.UtcNow
                    });
                    asyncSubmitted++;
                }
                catch (Exception ex)
                {
                    f++;
                    await Log(runId, "Warning", $"    Could not persist async job submission ({r.AsyncJob.JobType} / {r.AsyncJob.JobId}): {ex.Message}");
                }
            }

            // Cache the content hash only for records the sink durably accepted
            // (Created/Updated) AND that carried a computable hash (skip-unchanged
            // on + stable SourceId). Async-job submissions surface as Skipped with
            // an AsyncJob descriptor — the write isn't durable until the poller
            // confirms it, so they (and plain Skipped/Failed) are never cached.
            if ((r.Outcome == SinkWriteOutcome.Created || r.Outcome == SinkWriteOutcome.Updated)
                && r.AsyncJob is null
                && i < bufferHashes.Count && bufferHashes[i] is { } h
                && i < buffer.Count && !string.IsNullOrEmpty(buffer[i].SourceId))
            {
                writtenHashes.Add(new KeyValuePair<string, string>(buffer[i].SourceId, h));
            }

            switch (r.Outcome)
            {
                case SinkWriteOutcome.Created: c++; break;
                case SinkWriteOutcome.Updated: u++; break;
                case SinkWriteOutcome.Skipped: s++; break;
                case SinkWriteOutcome.Failed:
                    f++;
                    var srcId = i < buffer.Count ? buffer[i].SourceId : "<?>";
                    await Log(runId, "Error", $"    Sink upsert failed for SourceId={srcId}: {r.ErrorMessage}");
                    break;
            }
        }
        if (asyncSubmitted > 0)
            await Log(runId, "Info", $"    Submitted {asyncSubmitted} async job(s); poller will advance them out-of-band.");
        return new FlushDelta(c, u, s, f, pending);
    }

    /// <summary>
    /// SYNC-HASH-01: the SinkRecordHashes scope for one step's skip-unchanged memory. The class name
    /// for a step that reads the whole class (that set doubles as the delete-detection registry);
    /// <c>step:{id:N}</c> for a partial-scope step (37 chars, inside ObjectClass NVARCHAR(50)).
    /// </summary>
    public static string HashScopeKey(string objectClass, Guid? partialStepId) =>
        partialStepId is { } id ? $"step:{id:N}" : objectClass;

    /// <summary>
    /// SYNC-MEMBERS-01: an AD member DN that names a well-known-SID foreign security principal,
    /// e.g. <c>CN=S-1-5-11,CN=ForeignSecurityPrincipals,DC=Domain,DC=Local</c> (Authenticated Users).
    /// Built-in groups hold these; they are not accounts, no sync reads them as objects, so the sink
    /// could never resolve them and every run reported them unresolved and kept its checkpoint.
    /// A trusted-domain principal (<c>S-1-5-21-…</c>) is a real account and is NOT matched: an outside
    /// account in a local group stays visible as unresolved.
    /// </summary>
    public static bool IsWellKnownForeignPrincipal(string memberDn)
    {
        const string container = ",CN=ForeignSecurityPrincipals,";
        if (!memberDn.StartsWith("CN=S-1-", StringComparison.OrdinalIgnoreCase)) return false;
        var at = memberDn.IndexOf(container, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        var sid = memberDn[3..at];
        return !sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) && sid.IndexOf(',') < 0;
    }

    /// <summary>
    /// Coerce a member-attribute value into a clean string list. Sources hand back
    /// different shapes: a single string, a List&lt;string&gt;, a List&lt;object?&gt;,
    /// or an object[] (AD multi-valued attributes arrive as object[]). Empties are
    /// dropped. Anything unparseable yields an empty list.
    /// </summary>
    /// <summary>
    /// SOURCE-CONNECTION-STAMP-01: the connection a record is written under. A source that names one on the record
    /// ("_sourceConnection") is obeyed; otherwise the project's source connection name. Null when neither is known.
    /// </summary>
    public static string? SourceConnectionStamp(ConnectorObject sourceObj, string? sourceTenantName) =>
        sourceObj.Attributes.TryGetValue("_sourceConnection", out var stamped) && stamped is string named && !string.IsNullOrWhiteSpace(named)
            ? named
            : string.IsNullOrWhiteSpace(sourceTenantName) ? null : sourceTenantName;

    private static List<string> CoerceToStringList(object? value)
    {
        var result = new List<string>();
        if (value is null) return result;

        if (value is string single)
        {
            if (!string.IsNullOrWhiteSpace(single)) result.Add(single);
            return result;
        }

        if (value is System.Collections.IEnumerable e && value is not byte[])
        {
            foreach (var item in e)
            {
                if (item is null) continue;
                var s = item as string ?? item.ToString();
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s!);
            }
            return result;
        }

        var scalar = value.ToString();
        if (!string.IsNullOrWhiteSpace(scalar)) result.Add(scalar!);
        return result;
    }

    /// <summary>
    /// Parse a Mapping step's per-step tag NAMES from its free-form Configuration JSON.
    /// Accepts a "tags" property that is EITHER a JSON array of strings
    /// (<c>{"tags":["Contractor","SOX"]}</c>) OR a comma-separated string
    /// (<c>{"tags":"Contractor, SOX"}</c>). Names are trimmed, de-duplicated
    /// (case-insensitive), and empty entries dropped. Any parse failure or absent
    /// property yields an empty list (no tagging) — never throws into the run.
    /// ASSIGN-EXISTING-ONLY is enforced downstream by IC, not here.
    /// </summary>
    private static List<string> ParseStepTagNames(string? configurationJson)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(configurationJson)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            var t = s.Trim();
            if (t.Length > 0 && seen.Add(t)) result.Add(t);
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(configurationJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return result;
            if (!doc.RootElement.TryGetProperty("tags", out var tagsEl)) return result;

            switch (tagsEl.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Array:
                    foreach (var el in tagsEl.EnumerateArray())
                        if (el.ValueKind == System.Text.Json.JsonValueKind.String) Add(el.GetString());
                    break;
                case System.Text.Json.JsonValueKind.String:
                    foreach (var part in (tagsEl.GetString() ?? string.Empty)
                             .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        Add(part);
                    break;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Malformed config is not fatal — treat as "no tags".
        }
        return result;
    }

    private Task Log(Guid runId, string level, string message) =>
        _runRepo.AppendLogAsync(runId, level, message);
}
