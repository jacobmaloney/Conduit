using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Conduit.Scheduling;
using Conduit.Sync.Connectors;

namespace Conduit.Web.Services;

/// <summary>
/// IdentityCenter learns a directory's schema from the agent that holds the bind: per Active Directory connection the
/// classes people manage, each with every attribute the directory allows on it, extensions included, reported as one
/// completed DirectorySchemaCensus command. Read on the first tick of this service's run and again every
/// <see cref="RereadEvery"/>; reported the first time and whenever it differs from what was last recorded, so an
/// extended schema arrives without anyone asking. A read that fails, or that comes back without attributes for any
/// class, reports nothing: the schema IdentityCenter holds stays as it was. Never throws out of a tick.
/// </summary>
public sealed class DirectorySchemaReportJob : IScheduledJob
{
    public const string OpCensus = "DirectorySchemaCensus";
    /// <summary>The classes a schema is read for: the ones the object pages, the rules and the definitions work with.</summary>
    public static readonly IReadOnlyList<string> Classes = new[]
    {
        "user", "group", "contact", "computer", "organizationalUnit",
        // ATTRIBUTE-EDITOR-01: the other classes the catalog holds objects of, so their attribute page lists every attribute too.
        "container", "groupPolicyContainer", "serviceConnectionPoint", "msDS-PasswordSettings", "domainDNS", "inetOrgPerson", "printQueue", "volume",
    };
    public static readonly TimeSpan RereadEvery = TimeSpan.FromHours(6);

    private readonly IDirectorySchemaWork _work;
    private readonly IAgentWriteReporter _reporter;
    private readonly DirectorySchemaReportState _state;
    private readonly ILogger<DirectorySchemaReportJob> _logger;

    public DirectorySchemaReportJob(IDirectorySchemaWork work, IAgentWriteReporter reporter, ILogger<DirectorySchemaReportJob> logger, DirectorySchemaReportState? state = null)
    {
        _work = work;
        _reporter = reporter;
        _logger = logger;
        _state = state ?? new DirectorySchemaReportState();
    }

    public string JobName => "DirectorySchemaReport";
    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public Task ExecuteAsync(CancellationToken cancellationToken) => RunAsync(DateTime.UtcNow, cancellationToken);

    public async Task RunAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        IReadOnlyList<DynamicGroupClockTenant> tenants;
        try { tenants = await _work.ActiveDirectoryTenantsAsync(); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Directory schema report: the connections could not be listed this tick.");
            return;
        }

        foreach (var tenant in tenants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_state.IsDue(tenant.Id, nowUtc, RereadEvery)) continue;
            try { await ReportAsync(tenant, nowUtc, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Directory schema report: {Connection} could not be read; it is tried again next tick.", tenant.Name);
            }
        }
    }

    private async Task ReportAsync(DynamicGroupClockTenant tenant, DateTime nowUtc, CancellationToken ct)
    {
        var connectionName = await _work.SourceConnectionNameAsync(tenant.Id);
        if (connectionName is null) return;   // no IdentityCenter connection to report under yet; asked again next tick

        var schema = await _work.ReadSchemaAsync(tenant.Id, Classes, ct);
        if (schema is null || schema.Count == 0 || schema.Any(c => c.Attributes.Count == 0))
        {
            _logger.LogWarning("Directory schema report: the schema of {Connection} came back incomplete; nothing is reported and it is read again next tick.", tenant.Name);
            return;
        }

        var payload = CensusPayload(connectionName, schema);
        var fingerprint = Fingerprint(payload);
        if (_state.IsRecorded(tenant.Id, fingerprint))
        {
            _state.Read(tenant.Id, nowUtc);
            return;
        }
        var total = schema.Sum(c => c.Attributes.Count);
        var reported = await _reporter.ReportAsync(OpCensus, payload, JsonSerializer.Serialize(new { schemaVersion = 1, classes = schema.Count, attributes = total }), true,
            string.Concat(schema.Count.ToString(), " class(es), ", total.ToString(), " attribute(s) on the connection."), ct);
        if (!reported)
        {
            _logger.LogDebug("Directory schema report: the schema of {Connection} was not recorded by IdentityCenter; it is tried again next tick.", tenant.Name);
            return;
        }
        _state.Recorded(tenant.Id, fingerprint, nowUtc);
        _logger.LogInformation("Directory schema report: {Connection} reported {Classes} class(es), {Attributes} attribute(s).", tenant.Name, schema.Count, total);
    }

    /// <summary>The payload of a schema census. The server adds its connection id.</summary>
    public static string CensusPayload(string sourceConnectionName, IReadOnlyList<DirectorySchemaClass> schema) =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            operation = OpCensus,
            sourceConnectionName,
            classes = schema.Select(c => new
            {
                objectClass = c.ObjectClass,
                attributes = c.Attributes.Select(a => new { name = a.Name, syntax = a.Syntax, single = a.SingleValued, constructed = a.Constructed }),
            }),
        });

    public static string Fingerprint(string payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
}

/// <summary>What the schema report asks of a connection, behind the executor that holds the adapters.</summary>
public interface IDirectorySchemaWork
{
    Task<IReadOnlyList<DynamicGroupClockTenant>> ActiveDirectoryTenantsAsync();
    Task<string?> SourceConnectionNameAsync(Guid tenantId);
    /// <summary>The classes with their attributes; null when the connector has no schema reader. Throws when the directory cannot be read.</summary>
    Task<IReadOnlyList<DirectorySchemaClass>?> ReadSchemaAsync(Guid tenantId, IReadOnlyList<string> objectClasses, CancellationToken ct);
}

/// <summary>Per connection since this service started: when the schema was last read and the fingerprint IdentityCenter last recorded. One instance for the service.</summary>
public sealed class DirectorySchemaReportState
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (DateTime ReadUtc, string? Fingerprint)> _byTenant = new();

    public bool IsDue(Guid tenantId, DateTime nowUtc, TimeSpan every) { lock (_gate) return !_byTenant.TryGetValue(tenantId, out var s) || s.Fingerprint is null || nowUtc - s.ReadUtc >= every; }
    public bool IsRecorded(Guid tenantId, string fingerprint) { lock (_gate) return _byTenant.TryGetValue(tenantId, out var s) && string.Equals(s.Fingerprint, fingerprint, StringComparison.Ordinal); }
    public void Read(Guid tenantId, DateTime nowUtc) { lock (_gate) _byTenant[tenantId] = (nowUtc, _byTenant.TryGetValue(tenantId, out var s) ? s.Fingerprint : null); }
    public void Recorded(Guid tenantId, string fingerprint, DateTime nowUtc) { lock (_gate) _byTenant[tenantId] = (nowUtc, fingerprint); }
}
