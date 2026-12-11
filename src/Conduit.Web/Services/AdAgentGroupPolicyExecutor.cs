using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit.Connectors.ActiveDirectory;
using Conduit.DataAccess.Repositories;
using Conduit.Readers.ActiveDirectory.GroupPolicy;
using Conduit.Sync.Connectors;

namespace Conduit.Web.Services;

/// <summary>
/// UC041 slice 1: executes an IdentityCenter "ReadGroupPolicySettings" agent command, READ-ONLY. The agent, which
/// holds the directory bind and sits on a domain machine, reads one Group Policy object: its directory object by
/// objectGUID, then the files of its folder on the domain's policies share, and reports what the policy sets
/// (<see cref="GroupPolicySettings"/>). Nothing is written, in the directory or on the share.
///
/// Same trust boundary as the other verbs: strict size-bounded parse, operation check, the tenant resolved from the
/// server-trusted sourceConnectionName (never from a caller id), the object re-read by objectGUID. The payload
/// carries NO path: the folder is the object's own gPCFileSysPath as the directory gave it, accepted only by
/// <see cref="GroupPolicyPath"/> (the policies share of the policy's own domain, the folder named by the policy's
/// own identifier). File content and the stored sign-in are never logged. Never throws.
/// </summary>
public sealed class AdAgentGroupPolicyExecutor
{
    private const int MaxPayloadBytes = 64 * 1024;
    public const string Operation = "ReadGroupPolicySettings";
    /// <summary>The largest ResultJson the agent sends, in UTF-8 bytes: IdentityCenter refuses a larger one (the same bound the dynamic-group verbs keep).</summary>
    public const int MaxResultBytes = AdAgentDynamicGroupExecutor.MaxResultBytes;
    /// <summary>What is read off the policy's directory object. First value as text.</summary>
    /// <summary>
    /// The longest the whole file read of one policy may take. The command poller runs one command at a time, so a
    /// host that accepts the connection and then stalls must not hold every other command behind it.
    /// </summary>
    public static readonly TimeSpan FileReadTimeout = TimeSpan.FromSeconds(30);
    public const string FileReadTimeoutText = "the policy's files were not read in time: the domain's policies share did not answer. Nothing was changed. Try again in a moment.";
    public static readonly string[] PolicyAttributes = { "displayName", "gPCFileSysPath", "versionNumber", "flags", "gPCMachineExtensionNames", "gPCUserExtensionNames" };

    private readonly IEnumerable<IConnectorAdapter> _adapters;
    private readonly SinkConnectionCredentialMapRepository _credentialMap;
    private readonly TenantRepository _tenants;
    private readonly IGroupPolicyFileAccess _files;
    private readonly ILogger<AdAgentGroupPolicyExecutor> _logger;

    public AdAgentGroupPolicyExecutor(
        IEnumerable<IConnectorAdapter> adapters,
        SinkConnectionCredentialMapRepository credentialMap,
        TenantRepository tenants,
        IGroupPolicyFileAccess files,
        ILogger<AdAgentGroupPolicyExecutor> logger)
    {
        _adapters = adapters;
        _credentialMap = credentialMap;
        _tenants = tenants;
        _files = files;
        _logger = logger;
    }

    public async Task<(bool Success, string Message, string? ResultJson)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        // ── (1) Strict, size-bounded parse ───────────────────────────────────
        if (string.IsNullOrWhiteSpace(payloadJson))
            return Fail("empty payload.");
        if (Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
            return Fail($"payload exceeds {MaxPayloadBytes / 1024} KB cap.");

        ReadGroupPolicyPayload? p;
        try
        {
            p = JsonSerializer.Deserialize<ReadGroupPolicyPayload>(payloadJson, StrictJson);
        }
        catch (JsonException)
        {
            return Fail("malformed payload JSON.");
        }
        if (p is null)
            return Fail("payload deserialized to null.");
        if (p.SchemaVersion != 1)
            return Fail($"unsupported schemaVersion {p.SchemaVersion}.");

        // ── (2) operation + required fields: the policy's objectGuid and the connection's name, and nothing else.
        //         A payload that tries to name a folder is refused outright, not ignored. ──
        if (!string.Equals(p.Operation?.Trim(), Operation, StringComparison.Ordinal))
            return Fail($"operation '{p.Operation}' is not allowed.");
        if (p.Unexpected is { Count: > 0 } && p.Unexpected.Keys.Any(k => !string.Equals(k, "connectionId", StringComparison.OrdinalIgnoreCase)))
            return Fail("the request carries a field this read does not take. The policy's folder is read from the directory, never from a request.");

        var sourceConnectionName = p.SourceConnectionName?.Trim();
        if (string.IsNullOrEmpty(sourceConnectionName))
            return Fail("sourceConnectionName is missing.");
        if (!Guid.TryParse(p.ObjectGuid, out var policyObjectGuid) || policyObjectGuid == Guid.Empty)
            return Fail("objectGuid is missing or not a GUID.");

        // ── (3) Resolve the tenant, re-read the object, accept its folder, read. Never throws to the caller. ──
        try
        {
            var resolvedTenantId = await _credentialMap.GetTenantIdByNameAsync(sourceConnectionName);
            if (resolvedTenantId is null || resolvedTenantId.Value == Guid.Empty)
                return Fail($"No Conduit credential mapping for source connection '{sourceConnectionName}'. Run a sync from this connection to register it.");
            var tenant = await _tenants.GetByIdAsync(resolvedTenantId.Value);
            if (tenant is null || !tenant.IsActive)
                return Fail($"No Conduit credential mapping for source connection '{sourceConnectionName}'. Run a sync from this connection to register it.");

            var adapter = _adapters.FirstOrDefault(a => string.Equals(a.SystemType, "ActiveDirectory", StringComparison.OrdinalIgnoreCase));
            if (adapter is null)
                return Fail("Active Directory connector is not available on this agent.");
            if (adapter.CreateSink(resolvedTenantId.Value) is not ActiveDirectorySink sink)
                return Fail("could not open the directory for the requested connection.");

            var target = await sink.ResolveByGuidAsync(policyObjectGuid.ToString(), ct);
            if (target is null)
                return Fail($"objectGuid {policyObjectGuid} resolved to no AD object.");
            if (!target.IsClass("groupPolicyContainer"))
                return Fail("the object is not a Group Policy object.");

            var attributes = await sink.ReadAttributesByGuidAsync(policyObjectGuid.ToString(), PolicyAttributes, ct);
            if (attributes is null)
                return Fail("the policy's directory object could not be read.");

            // ★ THE path rule: the folder comes from the directory and is accepted only as the policy's own folder.
            if (!GroupPolicyPath.TryAccept(Value(attributes, "gPCFileSysPath"), target.DistinguishedName, new[] { HostOf(tenant.Domain) }, out var root, out var refusal))
            {
                _logger.LogWarning("ReadGroupPolicySettings {CommandId}: the policy's folder path was refused by the path rule.", commandId);
                return Fail(refusal);
            }

            var credential = await sink.ReadLogonCredentialAsync();
            GroupPolicySettings settings;
            try
            {
                settings = await ReadWithinAsync(_files, credential, root, FileReadTimeout, ct);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("ReadGroupPolicySettings {CommandId}: the policy's files were not read within {Seconds} seconds.", commandId, FileReadTimeout.TotalSeconds);
                return Fail(FileReadTimeoutText);
            }
            catch (OperationCanceledException)
            {
                return Fail("cancelled before the policy's files were read.");
            }
            catch (GroupPolicyReadRefusedException refused)
            {
                // The reason is this product's own sentence; it names no path.
                return Fail(refused.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The exception's own message can carry the path; the type and the reason in words are enough.
                _logger.LogWarning("ReadGroupPolicySettings {CommandId}: the policy's folder could not be read ({Kind}).", commandId, ex.GetType().Name);
                return Fail(ex is UnauthorizedAccessException or System.Security.SecurityException
                    ? "the policy's folder could not be read: the job server's account and the connection's directory account were both refused by the domain's policies share. The job server must run on a computer of the domain."
                    : "the policy's folder could not be reached on the domain's policies share. The job server must run on a computer of the domain.");
            }

            settings.DisplayName = Value(attributes, "displayName");
            settings.PolicyGuid = GpLink.PolicyGuidOf(target.DistinguishedName)?.ToString("B").ToUpperInvariant();
            settings.Flags = int.TryParse(Value(attributes, "flags"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags) ? flags : null;
            settings.DirectoryVersion = long.TryParse(Value(attributes, "versionNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;
            settings.ComputerExtensionNames = Value(attributes, "gPCMachineExtensionNames");
            settings.UserExtensionNames = Value(attributes, "gPCUserExtensionNames");

            var resultJson = GroupPolicySettingsJson.Serialize(settings, MaxResultBytes);
            return (true, Describe(settings), resultJson);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReadGroupPolicySettings {CommandId} threw.", commandId);
            return Fail(AdAgentCreateExecutor.SanitizeLdapError(ex.Message));
        }
    }

    /// <summary>
    /// THE file read of one policy, bounded by the clock: the walk under <paramref name="root"/> (as the service, then
    /// as the stored sign-in when the share refuses the service), given up with a <see cref="TimeoutException"/> after
    /// <paramref name="timeout"/>. A read that is given up is left to end on its own; its answer is never used.
    /// </summary>
    /// <param name="gate">
    /// One read at a time for the whole process (<see cref="GroupPolicyReadGate.Shared"/> unless a test hands in its
    /// own). The gate is held until the read itself has RETURNED, not until its caller stopped waiting: while a read
    /// that was given up is still finishing, a new one is refused with <see cref="BusyText"/>, so stalled reads cannot
    /// pile up threads and sign-ins.
    /// </param>
    public static async Task<GroupPolicySettings> ReadWithinAsync(IGroupPolicyFileAccess files, AdLogonCredential? credential, string root, TimeSpan timeout, CancellationToken ct, GroupPolicyReadGate? gate = null)
    {
        gate ??= GroupPolicyReadGate.Shared;
        if (!gate.TryEnter())
            throw new GroupPolicyReadRefusedException(BusyText);

        // Cancelled at the deadline (and with the caller): the walk checks it before every listing, entry and file.
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop = deadline.Token;
        Task<GroupPolicySettings> read;
        try
        {
            read = Task.Run(() => files.Run(credential, () => GroupPolicyFolderReader.Read(files, root, null, stop)), CancellationToken.None);
        }
        catch
        {
            deadline.Dispose();
            gate.Exit();
            throw;
        }
        // The gate opens when the read has returned, however the wait for it ended; its end is always observed.
        _ = read.ContinueWith(t =>
        {
            _ = t.Exception;
            deadline.Dispose();
            gate.Exit();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return await read.WaitAsync(timeout, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            try { deadline.Cancel(); }
            catch (ObjectDisposedException) { /* the read returned in the same moment */ }
            throw;
        }
    }

    public const string BusyText = "The job server is still finishing an earlier read of a policy. Try again in a moment.";

    /// <summary>One sentence for the command's completion message; counts, never a setting's content.</summary>
    public static string Describe(GroupPolicySettings s)
    {
        var security = s.SecuritySections.Sum(x => x.Rows.Count + x.RawLines.Count);
        var failed = s.Errors.Count > 0 ? $" {s.Errors.Count} part(s) could not be read." : "";
        var cut = s.Truncated ? " The answer was cut to fit." : "";
        return $"'{s.DisplayName ?? s.PolicyGuid}': {s.Computer.RegistryCount} computer and {s.User.RegistryCount} user registry policy entries, {security} security settings, {s.OtherContentCount} other file(s).{failed}{cut}";
    }

    /// <summary>The host of a connection's "host" or "host:port" setting; null when there is none.</summary>
    public static string? HostOf(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return null;
        var host = domain.Trim();
        var colon = host.IndexOf(':');
        return colon > 0 ? host[..colon] : host;
    }

    private static string? Value(IReadOnlyDictionary<string, string?> attributes, string name) =>
        attributes.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private (bool, string, string?) Fail(string message)
    {
        var sanitized = AdAgentCreateExecutor.SanitizeLdapError(string.Concat(Operation, ": ", message));
        return (false, sanitized, JsonSerializer.Serialize(new { schemaVersion = 1, ldapError = sanitized }));
    }

    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    public sealed class ReadGroupPolicyPayload
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("operation")] public string? Operation { get; set; }
        [JsonPropertyName("sourceConnectionName")] public string? SourceConnectionName { get; set; }
        [JsonPropertyName("objectGuid")] public string? ObjectGuid { get; set; }
        /// <summary>Every other field of the payload. Only IdentityCenter's own connectionId (for its records; ignored here) is tolerated.</summary>
        [JsonExtensionData] public Dictionary<string, JsonElement>? Unexpected { get; set; }
    }
}

/// <summary>
/// UC041: one Group Policy file read at a time. Held from the moment a read starts until that read has returned.
/// </summary>
public sealed class GroupPolicyReadGate
{
    /// <summary>The gate every command of this process shares.</summary>
    public static readonly GroupPolicyReadGate Shared = new();

    private int _held;

    public bool IsHeld => Volatile.Read(ref _held) == 1;

    /// <summary>True when the gate was free and is now held by the caller.</summary>
    public bool TryEnter() => Interlocked.CompareExchange(ref _held, 1, 0) == 0;

    public void Exit() => Volatile.Write(ref _held, 0);
}
