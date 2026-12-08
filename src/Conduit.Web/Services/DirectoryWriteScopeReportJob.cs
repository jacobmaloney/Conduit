using System.Text.Json;
using Conduit.Scheduling;

namespace Conduit.Web.Services;

/// <summary>
/// IdentityCenter learns where this job server will write: per Active Directory connection the permitted base DNs and
/// the blocked containers, exactly as <see cref="ICreationBaseDnPolicy.GetScopeAsync"/> enforces them, reported as one
/// completed DirectoryWriteScope command. Read on every tick; reported the first time and whenever it differs from
/// what was last recorded, so a change on the settings page reaches the portal within a tick; and again every
/// <see cref="ResendEvery"/> whatever was recorded, so a report IdentityCenter accepted but did not keep is made good. The report is advice
/// for the portal's pages only: every write is still decided here, by the same rule, when it arrives.
/// A connection with no permitted base reports an empty list, which is the truth: nothing is written there. Lists
/// that could not be read report nothing: a failed read is not "nothing is permitted".
/// Never throws out of a tick.
/// </summary>
public sealed class DirectoryWriteScopeReportJob : IScheduledJob
{
    public const string OpScope = "DirectoryWriteScope";
    /// <summary>The most entries of either list a report carries; a longer list is not reported at all.</summary>
    public const int MaxEntries = 500;
    public static readonly TimeSpan ResendEvery = TimeSpan.FromHours(1);

    private readonly IDirectorySchemaWork _work;
    private readonly ICreationBaseDnPolicy _policy;
    private readonly IAgentWriteReporter _reporter;
    private readonly DirectoryWriteScopeReportState _state;
    private readonly ILogger<DirectoryWriteScopeReportJob> _logger;

    public DirectoryWriteScopeReportJob(IDirectorySchemaWork work, ICreationBaseDnPolicy policy, IAgentWriteReporter reporter,
        ILogger<DirectoryWriteScopeReportJob> logger, DirectoryWriteScopeReportState? state = null)
    {
        _work = work;
        _policy = policy;
        _reporter = reporter;
        _logger = logger;
        _state = state ?? new DirectoryWriteScopeReportState();
    }

    public string JobName => "DirectoryWriteScopeReport";
    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public Task ExecuteAsync(CancellationToken cancellationToken) => RunAsync(DateTime.UtcNow, cancellationToken);

    public async Task RunAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        IReadOnlyList<DynamicGroupClockTenant> tenants;
        try { tenants = await _work.ActiveDirectoryTenantsAsync(); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Write scope report: the connections could not be listed this tick.");
            return;
        }

        foreach (var tenant in tenants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await ReportAsync(tenant, nowUtc, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Write scope report: {Connection} could not be reported; it is tried again next tick.", tenant.Name);
            }
        }
    }

    private async Task ReportAsync(DynamicGroupClockTenant tenant, DateTime nowUtc, CancellationToken ct)
    {
        var connectionName = await _work.SourceConnectionNameAsync(tenant.Id);
        if (connectionName is null) return;   // no IdentityCenter connection to report under yet; asked again next tick

        if (await _policy.GetScopeIfReadAsync(connectionName) is not { } scope)
        {
            _logger.LogWarning("Write scope report: the containers of {Connection} could not be read; nothing is reported and it is read again next tick.", tenant.Name);
            return;
        }
        var permitted = scope.Permitted ?? Array.Empty<string>();
        var blocked = scope.Blocked ?? Array.Empty<string>();
        if (permitted.Count > MaxEntries || blocked.Count > MaxEntries)
        {
            _logger.LogWarning("Write scope report: {Connection} lists more than {Max} containers; nothing is reported.", tenant.Name, MaxEntries);
            return;
        }

        var payload = ScopePayload(connectionName, permitted, blocked);
        var fingerprint = DirectorySchemaReportJob.Fingerprint(payload);
        if (_state.IsRecorded(tenant.Id, fingerprint, nowUtc, ResendEvery)) return;

        var reported = await _reporter.ReportAsync(OpScope, payload, JsonSerializer.Serialize(new { schemaVersion = 1, permitted = permitted.Count, blocked = blocked.Count }), true,
            string.Concat(permitted.Count.ToString(), " permitted base(s), ", blocked.Count.ToString(), " blocked container(s) on the connection."), ct);
        if (!reported)
        {
            _logger.LogDebug("Write scope report: the scope of {Connection} was not recorded by IdentityCenter; it is tried again next tick.", tenant.Name);
            return;
        }
        _state.Recorded(tenant.Id, fingerprint, nowUtc);
        _logger.LogInformation("Write scope report: {Connection} reported {Permitted} permitted base(s), {Blocked} blocked container(s).", tenant.Name, permitted.Count, blocked.Count);
    }

    /// <summary>The payload of a write scope report. The server adds its connection id.</summary>
    public static string ScopePayload(string sourceConnectionName, IReadOnlyList<string> permitted, IReadOnlyList<string> blocked) =>
        JsonSerializer.Serialize(new { schemaVersion = 1, operation = OpScope, sourceConnectionName, permitted, blocked });
}

/// <summary>Per connection since this service started: the fingerprint of the scope IdentityCenter last recorded, and when. One instance for the service.</summary>
public sealed class DirectoryWriteScopeReportState
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (string Fingerprint, DateTime AtUtc)> _byTenant = new();

    public bool IsRecorded(Guid tenantId, string fingerprint, DateTime nowUtc, TimeSpan resendEvery) { lock (_gate) return _byTenant.TryGetValue(tenantId, out var s) && string.Equals(s.Fingerprint, fingerprint, StringComparison.Ordinal) && nowUtc - s.AtUtc < resendEvery; }
    public void Recorded(Guid tenantId, string fingerprint, DateTime nowUtc) { lock (_gate) _byTenant[tenantId] = (fingerprint, nowUtc); }
}
