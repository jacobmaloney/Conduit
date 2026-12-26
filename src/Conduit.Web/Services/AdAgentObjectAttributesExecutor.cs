using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.ActiveDirectory;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory;
using Conduit.Sync.Connectors;

namespace Conduit.Web.Services;

/// <summary>
/// ATTRIBUTE-EDITOR-01 (Jacob 2026-12-22: "the attributes page for any object ... every single possible attribute"):
/// the READ-ONLY "ReadObjectAttributes" verb. One Active Directory object, named by its objectGUID and the
/// connection's server-trusted name, is read with every attribute it carries and handed back as text
/// (<see cref="ObjectAttributesReading"/>). Nothing is written. An attribute that holds a secret is named with its
/// count and never read out (<see cref="ObjectAttributesReading.IsWithheld"/>); bytes are given as their size. The
/// answer is kept under the size IdentityCenter takes: the largest attributes are left out first and the answer says so.
/// </summary>
public sealed class AdAgentObjectAttributesExecutor
{
    private const int MaxPayloadBytes = 16 * 1024;
    public const int MaxResultBytes = AdAgentDynamicGroupExecutor.MaxResultBytes;

    private readonly IEnumerable<IConnectorAdapter> _adapters;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    private readonly ILogger<AdAgentObjectAttributesExecutor> _logger;
    private readonly DirectoryExtensionAttributes? _extensionAttributes;

    public AdAgentObjectAttributesExecutor(IEnumerable<IConnectorAdapter> adapters, SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants, ILogger<AdAgentObjectAttributesExecutor> logger, DirectoryExtensionAttributes? extensionAttributes = null)
    {
        _adapters = adapters;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _logger = logger;
        _extensionAttributes = extensionAttributes;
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
            if (!string.Equals(p.Operation?.Trim(), ObjectAttributesReading.Operation, StringComparison.Ordinal))
                return Fail($"operation '{p.Operation}' is not allowed.");
            // The object's objectGuid and the connection's name, and nothing else: no filter, no base, no attribute list.
            if (p.Unexpected is { Count: > 0 } && p.Unexpected.Keys.Any(k => !string.Equals(k, "connectionId", StringComparison.OrdinalIgnoreCase)))
                return Fail("the request carries a field this read does not take.");
            var sourceConnectionName = p.SourceConnectionName?.Trim();
            if (string.IsNullOrEmpty(sourceConnectionName)) return Fail("sourceConnectionName is missing.");
            if (!Guid.TryParse(p.ObjectGuid, out var objectGuid) || objectGuid == Guid.Empty) return Fail("objectGuid is missing or not a GUID.");

            var tenantId = await _credentialMap.GetTenantIdByNameAsync(sourceConnectionName);
            var tenant = tenantId is null || tenantId.Value == Guid.Empty ? null : await _tenants.GetByIdAsync(tenantId.Value);
            if (tenant is null || !tenant.IsActive)
                return Fail($"No Conduit credential mapping for source connection '{sourceConnectionName}'. Run a sync from this connection to register it.");
            var adapter = _adapters.FirstOrDefault(a => string.Equals(a.SystemType, "ActiveDirectory", StringComparison.OrdinalIgnoreCase));
            if (adapter is null) return Fail("Active Directory connector is not available on this agent.");
            if (adapter.CreateSink(tenantId!.Value) is not ActiveDirectorySink sink) return Fail("could not open the directory for the requested connection.");

            var read = await sink.ReadAllAttributesByGuidAsync(objectGuid.ToString(), ct);
            if (read is null) return Fail("the object could not be read from the directory.");

            var reading = new ObjectAttributesReading { DistinguishedName = read.Value.DistinguishedName };
            foreach (var (name, raw) in read.Value.Attributes.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
                reading.Attributes.Add(ObjectAttributesReading.Row(name, raw));
            reading.ExtensionsRefused = await ExtensionsRefusedAsync(adapter, tenantId.Value, reading, ct);

            // Within the size IdentityCenter takes: the attribute with the most text gives up its values first.
            var json = JsonSerializer.Serialize(reading);
            while (Encoding.UTF8.GetByteCount(json) > MaxResultBytes)
            {
                var largest = reading.Attributes.Where(a => a.Values.Count > 0).OrderByDescending(a => a.Values.Sum(v => v.Length)).FirstOrDefault();
                if (largest is null) return Fail("the object's attributes do not fit in one answer.");
                largest.Values.Clear();
                reading.Incomplete = true;
                json = JsonSerializer.Serialize(reading);
            }
            return (true, $"Read {reading.Attributes.Count} attribute(s).", json);
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled before the object was read.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Operation} {CommandId} threw.", ObjectAttributesReading.Operation, commandId);
            return Fail(AdAgentCreateExecutor.SanitizeLdapError(ex.Message));
        }
    }

    /// <summary>
    /// EXTENSION-PENCIL-01: the attributes of the object's own class that a change would be refused on now, by the
    /// one rule the write applies (<see cref="DirectoryAttributeWriteRule.RefusedExtensions"/>) with the list as it is
    /// stored now. Null when the class or its schema cannot be read: the read still answers, and the write still refuses.
    /// </summary>
    private async Task<List<string>?> ExtensionsRefusedAsync(IConnectorAdapter adapter, Guid tenantId, ObjectAttributesReading reading, CancellationToken ct)
    {
        var objectClass = reading.Attributes.FirstOrDefault(a => string.Equals(a.Name, "objectClass", StringComparison.OrdinalIgnoreCase))?.Values.LastOrDefault();
        var reader = adapter.CreateSchemaReader(tenantId);
        if (string.IsNullOrWhiteSpace(objectClass) || reader is null) return null;
        try
        {
            var ofClass = (await reader.ReadAsync(new[] { objectClass }, ct))?.FirstOrDefault();
            if (ofClass is null || ofClass.Attributes.Count == 0) return null;
            var named = _extensionAttributes is null ? Array.Empty<string>() : await _extensionAttributes.ReadNamedAsync();
            return DirectoryAttributeWriteRule.RefusedExtensions(ofClass.Attributes.Select(a => (a.Name, a.Shipped)), named);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Operation}: the schema of class {ObjectClass} could not be read; the read does not say which extension attributes are refused.", ObjectAttributesReading.Operation, objectClass);
            return null;
        }
    }

    private static (bool, string, string?) Fail(string message)
    {
        var sanitized = AdAgentCreateExecutor.SanitizeLdapError(string.Concat(ObjectAttributesReading.Operation, ": ", message));
        return (false, sanitized, JsonSerializer.Serialize(new ObjectAttributesReading { LdapError = sanitized }));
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
        /// <summary>Every other field of the payload. Only IdentityCenter's own connectionId (for its records; ignored here) is tolerated.</summary>
        [JsonExtensionData] public Dictionary<string, JsonElement>? Unexpected { get; set; }
    }
}
