using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.EntraID;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Security;

namespace Conduit.Web.Services;

/// <summary>
/// INTUNE-ACTIONS-01: executes an IdentityCenter "ApplyIntuneAction" agent command, one Intune device action routed
/// through this Conduit job server, which holds the Entra connection's credential. All Graph calls live in
/// <see cref="IntuneDeviceWriter"/>; this class owns the trust boundary. IdentityCenter is a separate trust domain:
/// nothing in the payload is taken on faith, and no credential or tenant id is ever carried in it.
///
///   1  Strict typed parse; over 16 KB fails; schemaVersion must be 1.
///   2  Closed operation list: SyncDevice, RestartDevice, RetireDevice, WipeDevice, SetAutopilotGroupTag.
///   3  Retire and wipe cannot be undone. They need privileged == true, a marker IdentityCenter sets only after its own
///      approval and step-up; the executor requires the marker, it never trusts the client for the gate itself.
///   4  Credentials are Conduit's: sourceConnectionName -> Conduit tenant -> 'entraid' credential. Fail closed.
///   5  Target check, read live from Intune before retire or wipe (<see cref="IntuneActionGate.CheckTarget"/>): the
///      device's serial number must equal expectedSerialNumber, so a stale or wrong device id cannot erase another
///      machine; and a personally owned device is never wiped (retire removes only the company's data from it).
///   6  Never throws to the caller; never logs the payload; Graph error text never crosses back.
/// </summary>
public sealed class IntuneAgentActionExecutor
{
    private readonly CredentialProtector _protector;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    private readonly ILogger<IntuneAgentActionExecutor> _logger;

    public IntuneAgentActionExecutor(
        CredentialProtector protector,
        SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants,
        ILogger<IntuneAgentActionExecutor> logger)
    {
        _protector = protector;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _logger = logger;
    }

    public async Task<(bool Success, string Message)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        // (1)-(3): everything that needs no database or Graph call.
        var (payload, refusal) = IntuneActionGate.Parse(payloadJson);
        if (payload is null) return (false, refusal!);
        var op = payload.Operation!;

        // (4) Conduit resolves the credential from the connection name; nothing in the payload selects it.
        var connection = payload.SourceConnectionName!.Trim();
        var noMapping = $"ApplyIntuneAction: No Conduit credential mapping for source connection '{connection}'. Run a sync from this connection to register it.";
        var tenantId = await _credentialMap.GetTenantIdByNameAsync(connection);
        if (tenantId is null || tenantId.Value == Guid.Empty) return (false, noMapping);
        var tenant = await _tenants.GetByIdAsync(tenantId.Value);
        if (tenant is null || !tenant.IsActive) return (false, noMapping);

        IntuneDeviceWriter? writer;
        try
        {
            writer = await IntuneDeviceWriter.CreateAsync(_protector, tenantId.Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyIntuneAction {CommandId}: failed reading the Entra credential.", commandId);
            return (false, "ApplyIntuneAction: could not read the Entra credential for this connection.");
        }
        if (writer is null) return (false, noMapping);

        try
        {
            switch (op)
            {
                case IntuneActionGate.OpSync:
                    await writer.SyncAsync(payload.ManagedDeviceId!, ct);
                    return (true, $"Asked Intune device [{payload.ManagedDeviceId}] to check in now.");
                case IntuneActionGate.OpRestart:
                    await writer.RestartAsync(payload.ManagedDeviceId!, ct);
                    return (true, $"Asked Intune device [{payload.ManagedDeviceId}] to restart.");
                case IntuneActionGate.OpRetire:
                case IntuneActionGate.OpWipe:
                {
                    // (5) Read the device live and check it is the one the person approved.
                    var facts = await writer.GetDeviceFactsAsync(payload.ManagedDeviceId!, ct);
                    var targetRefusal = IntuneActionGate.CheckTarget(op, payload.ExpectedSerialNumber, facts);
                    if (targetRefusal is not null) return (false, targetRefusal);
                    if (op == IntuneActionGate.OpRetire)
                    {
                        await writer.RetireAsync(payload.ManagedDeviceId!, ct);
                        return (true, $"Retired Intune device [{facts!.DeviceName}] (serial {facts.SerialNumber}): company data removed, device unenrolled. [PRIVILEGED ACTION]");
                    }
                    await writer.WipeAsync(payload.ManagedDeviceId!, ct);
                    return (true, $"Wiped Intune device [{facts!.DeviceName}] (serial {facts.SerialNumber}): factory reset sent. [PRIVILEGED ACTION]");
                }
                case IntuneActionGate.OpSetGroupTag:
                    await writer.SetAutopilotGroupTagAsync(payload.AutopilotDeviceId!, payload.GroupTag!, ct);
                    return (true, $"Set the Autopilot group tag of [{payload.AutopilotDeviceId}] to [{payload.GroupTag}].");
                default:
                    return (false, $"ApplyIntuneAction: operation '{op}' is not allowed.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            // Our own validation text from the writer, never Graph's.
            return (false, $"ApplyIntuneAction: {op} rejected: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Graph error text can carry tenant and principal detail: it stays in the local log.
            _logger.LogError(ex, "ApplyIntuneAction {CommandId} ({Operation}) threw.", commandId, op);
            return (false, $"ApplyIntuneAction: {op} failed (see Conduit agent log).");
        }
    }
}

/// <summary>
/// The checks of <see cref="IntuneAgentActionExecutor"/> that need neither a database nor Graph, kept apart so each
/// refusal is proven by a test with its reason.
/// </summary>
public static class IntuneActionGate
{
    public const string OpSync = "SyncDevice";
    public const string OpRestart = "RestartDevice";
    public const string OpRetire = "RetireDevice";
    public const string OpWipe = "WipeDevice";
    public const string OpSetGroupTag = "SetAutopilotGroupTag";

    private const int MaxPayloadBytes = 16 * 1024;

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { OpSync, OpRestart, OpRetire, OpWipe, OpSetGroupTag };

    /// <summary>Retire and wipe cannot be undone.</summary>
    public static bool IsIrreversible(string operation) => operation is OpRetire or OpWipe;

    /// <summary>Parses and checks a payload. Returns the payload, or null and the reason it was refused.</summary>
    public static (ApplyIntuneActionPayload? Payload, string? Refusal) Parse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return (null, "ApplyIntuneAction: empty payload.");
        if (System.Text.Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
            return (null, $"ApplyIntuneAction: payload exceeds {MaxPayloadBytes / 1024} KB cap.");

        ApplyIntuneActionPayload? p;
        try { p = JsonSerializer.Deserialize<ApplyIntuneActionPayload>(payloadJson, StrictJson); }
        catch (JsonException) { return (null, "ApplyIntuneAction: malformed payload JSON."); }
        if (p is null) return (null, "ApplyIntuneAction: payload deserialized to null.");
        if (p.SchemaVersion != 1) return (null, $"ApplyIntuneAction: unsupported schemaVersion {p.SchemaVersion}.");

        var op = p.Operation?.Trim();
        if (string.IsNullOrEmpty(op) || !Allowed.Contains(op))
            return (null, $"ApplyIntuneAction: operation '{p.Operation}' is not allowed.");
        p.Operation = op;

        if (string.IsNullOrWhiteSpace(p.SourceConnectionName))
            return (null, "ApplyIntuneAction: sourceConnectionName is missing.");

        if (op == OpSetGroupTag)
        {
            if (!IntuneDeviceWriter.IsValidId(p.AutopilotDeviceId)) return (null, "ApplyIntuneAction: autopilotDeviceId is not a valid id.");
            if (!IntuneDeviceWriter.IsValidGroupTag(p.GroupTag))
                return (null, "ApplyIntuneAction: groupTag must be 1 to 64 letters, digits, spaces, dots, dashes or underscores.");
            return (p, null);
        }

        if (!IntuneDeviceWriter.IsValidId(p.ManagedDeviceId)) return (null, "ApplyIntuneAction: managedDeviceId is not a valid id.");
        if (IsIrreversible(op))
        {
            if (p.Privileged != true)
                return (null, $"ApplyIntuneAction: {op} cannot be undone and requires an approved, privileged (step-up) command.");
            if (string.IsNullOrWhiteSpace(p.ExpectedSerialNumber))
                return (null, $"ApplyIntuneAction: {op} requires expectedSerialNumber, the serial number of the device that was approved.");
        }
        return (p, null);
    }

    /// <summary>
    /// The live target check before retire or wipe. Null when the device may proceed; otherwise the refusal.
    /// </summary>
    public static string? CheckTarget(string operation, string? expectedSerialNumber, IntuneDeviceWriter.DeviceFacts? live)
    {
        if (!IsIrreversible(operation)) return null;
        if (live is null) return $"ApplyIntuneAction: {operation} refused: the device was not found in Intune.";
        if (string.IsNullOrWhiteSpace(live.SerialNumber))
            return $"ApplyIntuneAction: {operation} refused: Intune reports no serial number for this device, so it cannot be confirmed as the approved one.";
        if (!string.Equals(live.SerialNumber.Trim(), expectedSerialNumber?.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"ApplyIntuneAction: {operation} refused: the device's serial number does not match the approved device.";
        if (operation == OpWipe && string.Equals(live.OwnerType, "personal", StringComparison.OrdinalIgnoreCase))
            return "ApplyIntuneAction: WipeDevice refused: the device is personally owned. Retire it instead; that removes only the company's data.";
        return null;
    }

    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };
}

/// <summary>
/// The ApplyIntuneAction payload, schemaVersion 1. No credential, token or tenant id exists here by design.
/// </summary>
public sealed class ApplyIntuneActionPayload
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("sourceConnectionName")] public string? SourceConnectionName { get; set; }
    [JsonPropertyName("operation")] public string? Operation { get; set; }
    [JsonPropertyName("managedDeviceId")] public string? ManagedDeviceId { get; set; }
    [JsonPropertyName("autopilotDeviceId")] public string? AutopilotDeviceId { get; set; }
    [JsonPropertyName("groupTag")] public string? GroupTag { get; set; }
    /// <summary>The serial number of the device the approver saw; retire and wipe refuse any other device.</summary>
    [JsonPropertyName("expectedSerialNumber")] public string? ExpectedSerialNumber { get; set; }
    /// <summary>Set true only by IdentityCenter's privileged path after approval and step-up.</summary>
    [JsonPropertyName("privileged")] public bool? Privileged { get; set; }
}
