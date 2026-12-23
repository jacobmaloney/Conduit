using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Security;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory;

namespace Conduit.Web.Services;

/// <summary>
/// ENTRA-ATTRIBUTES-01: the READ-ONLY "ReadEntraObjectAttributes" verb. One Microsoft Entra object, named by its id,
/// its class and the connection's server-trusted name, is read from Microsoft Graph with every property this job
/// server's own credential can read, and handed back as text (<see cref="CloudObjectAttributesReading"/>). Nothing is
/// written, and it does not ask the switch that guards Entra changes: it is a read by the credential the sync already
/// reads with. The request carries no address, no filter and no property list; the class picks them here. The answer
/// is kept under the size IdentityCenter takes: the largest properties give up their values first and the answer says so.
/// </summary>
public sealed class EntraAgentObjectAttributesExecutor
{
    private const int MaxPayloadBytes = 16 * 1024;
    public const int MaxResultBytes = AdAgentDynamicGroupExecutor.MaxResultBytes;

    private readonly CredentialProtector _protector;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    private readonly ILogger<EntraAgentObjectAttributesExecutor> _logger;

    public EntraAgentObjectAttributesExecutor(CredentialProtector protector, SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants, ILogger<EntraAgentObjectAttributesExecutor> logger)
    {
        _protector = protector;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _logger = logger;
    }

    public async Task<(bool Success, string Message, string? ResultJson)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(payloadJson)) return Fail("empty payload.");
            if (Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes) return Fail("payload is too large.");
            Payload? p;
            try { p = JsonSerializer.Deserialize<Payload>(payloadJson, StrictJson); }
            catch (JsonException) { return Fail("malformed payload JSON."); }
            if (p is null) return Fail("payload deserialized to null.");
            if (p.SchemaVersion != 1) return Fail($"unsupported schemaVersion {p.SchemaVersion}.");
            if (!string.Equals(p.Operation?.Trim(), CloudObjectAttributesReading.Operation, StringComparison.Ordinal))
                return Fail($"operation '{p.Operation}' is not allowed.");
            if (p.Unexpected is { Count: > 0 } && p.Unexpected.Keys.Any(k => !string.Equals(k, "connectionId", StringComparison.OrdinalIgnoreCase)))
                return Fail("the request carries a field this read does not take.");
            var sourceConnectionName = p.SourceConnectionName?.Trim();
            if (string.IsNullOrEmpty(sourceConnectionName)) return Fail("sourceConnectionName is missing.");
            if (!Guid.TryParse(p.ObjectGuid, out var objectId) || objectId == Guid.Empty) return Fail("objectGuid is missing or not a GUID.");
            if (!CloudObjectAttributesReading.Supports(p.ObjectClass)) return Fail("this kind of object is not read this way.");

            // The credential comes from the connection's name, resolved here; nothing in the request selects it.
            var tenantId = await _credentialMap.GetTenantIdByNameAsync(sourceConnectionName);
            var tenant = tenantId is null || tenantId.Value == Guid.Empty ? null : await _tenants.GetByIdAsync(tenantId.Value);
            if (tenant is null || !tenant.IsActive)
                return Fail($"No Conduit credential mapping for source connection '{sourceConnectionName}'. Run a sync from this connection to register it.");
            if (!string.Equals(tenant.SystemType, "EntraID", StringComparison.OrdinalIgnoreCase))
                return Fail($"source connection '{sourceConnectionName}' is not a Microsoft Entra connection.");
            // Both addresses are built here from the class and the id; the request supplies neither.
            var named = CloudObjectAttributesReading.UrlOf(p.ObjectClass, objectId)!;
            var plain = CloudObjectAttributesReading.SelectedProperties(p.ObjectClass).Count > 0 ? CloudObjectAttributesReading.UrlOf(p.ObjectClass, objectId, named: false) : null;
            var read = await EntraObjectReader.ReadAsync(_protector, tenantId!.Value, named, plain, ct);
            if (read is null) return Fail("could not read the Entra credential for this connection.");
            if (read.Failure is not null || read.Object is null) return Fail(read.Failure ?? "Microsoft Entra gave no answer for the object.");

            var reading = new ObjectAttributesReading { Incomplete = read.Incomplete };
            reading.Attributes.AddRange(CloudObjectAttributesReading.Rows(read.Object.Value));

            var json = JsonSerializer.Serialize(reading);
            while (Encoding.UTF8.GetByteCount(json) > MaxResultBytes)
            {
                var largest = reading.Attributes.Where(a => a.Values.Count > 0).OrderByDescending(a => a.Values.Sum(v => v.Length)).FirstOrDefault();
                if (largest is null) return Fail("the object's properties do not fit in one answer.");
                largest.Values.Clear();
                reading.Incomplete = true;
                json = JsonSerializer.Serialize(reading);
            }
            return (true, $"Read {reading.Attributes.Count} propert{(reading.Attributes.Count == 1 ? "y" : "ies")}.", json);
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled before the object was read.");
        }
        catch (Exception ex)
        {
            // The exception's own text can carry a tenant's address or a token's detail; the log has it, the answer does not.
            _logger.LogError(ex, "{Operation} {CommandId} threw.", CloudObjectAttributesReading.Operation, commandId);
            return Fail("the read failed (see the Conduit agent log).");
        }
    }

    private static (bool, string, string?) Fail(string message)
    {
        var text = string.Concat(CloudObjectAttributesReading.Operation, ": ", message);
        return (false, text, JsonSerializer.Serialize(new ObjectAttributesReading { LdapError = text }));
    }

    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    public sealed class Payload
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("operation")] public string? Operation { get; set; }
        [JsonPropertyName("sourceConnectionName")] public string? SourceConnectionName { get; set; }
        [JsonPropertyName("objectGuid")] public string? ObjectGuid { get; set; }
        [JsonPropertyName("objectClass")] public string? ObjectClass { get; set; }
        /// <summary>Every other field of the payload. Only IdentityCenter's own connectionId (for its records; ignored here) is tolerated.</summary>
        [JsonExtensionData] public Dictionary<string, JsonElement>? Unexpected { get; set; }
    }
}
