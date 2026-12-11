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
/// UC041: executes the two Group Policy agent commands of IdentityCenter, both READ-ONLY toward the directory and the
/// share. "ReadGroupPolicySettings" reads one Group Policy object (its directory object by objectGUID, then the files
/// of its folder on the domain's policies share) and reports what the policy sets (<see cref="GroupPolicySettings"/>).
/// "CaptureGroupPolicy" reads the same object and folder for a stored version: every file is hashed as it is read,
/// its bytes are handed to IdentityCenter one file at a time within the bounds, and the answer is the list of files
/// with the object's attributes (<see cref="GroupPolicyCapture"/>). Nothing is written, in the directory or on the share.
///
/// Same trust boundary as the other verbs: strict size-bounded parse, operation check, the tenant resolved from the
/// server-trusted sourceConnectionName (never from a caller id), the object re-read by objectGUID. The payload
/// carries NO path: the folder is the object's own gPCFileSysPath as the directory gave it, accepted only by
/// <see cref="GroupPolicyPath"/> (the policies share of the policy's own domain, the folder named by the policy's
/// own identifier). Both commands resolve the policy through the one <see cref="ResolveAsync"/> and read under the one
/// gate and clock (<see cref="RunWithinAsync"/>). File content and the stored sign-in are never logged. Never throws.
/// </summary>
public sealed class AdAgentGroupPolicyExecutor
{
    private const int MaxPayloadBytes = 64 * 1024;
    public const string Operation = "ReadGroupPolicySettings";
    /// <summary>The record of a policy as found, for a stored version.</summary>
    public const string CaptureOperation = "CaptureGroupPolicy";
    /// <summary>The largest ResultJson the agent sends, in UTF-8 bytes: IdentityCenter refuses a larger one (the same bound the dynamic-group verbs keep).</summary>
    public const int MaxResultBytes = AdAgentDynamicGroupExecutor.MaxResultBytes;
    /// <summary>
    /// The longest the whole file read of one policy may take. The command poller runs one command at a time, so a
    /// host that accepts the connection and then stalls must not hold every other command behind it.
    /// </summary>
    public static readonly TimeSpan FileReadTimeout = TimeSpan.FromSeconds(30);
    /// <summary>
    /// The longest a record of one policy may take: it reads every file through and hands over up to the whole
    /// record's bound of bytes, paced under IdentityCenter's request limit (GroupPolicyBlobUploader). Well inside the
    /// time IdentityCenter lets a claimed command sit before it gives it up.
    /// </summary>
    public static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(300);
    public const string FileReadTimeoutText = "the policy's files were not read in time: the domain's policies share did not answer. Nothing was changed. Try again in a moment.";
    /// <summary>What is read off the policy's directory object, for both commands. First value as text.</summary>
    public static readonly string[] PolicyAttributes = { "displayName", "gPCFileSysPath", "versionNumber", "flags", "gPCMachineExtensionNames", "gPCUserExtensionNames", "gPCFunctionalityVersion", "gPCWQLFilter" };
    /// <summary>The payload fields besides the four required ones that IdentityCenter adds for its own records; ignored here. Anything else is refused.</summary>
    private static readonly string[] ReadTolerated = { "connectionId" };
    private static readonly string[] CaptureTolerated = { "connectionId", "requestedByName" };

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

    /// <summary>A policy both commands may read: its accepted folder, the sign-in to fall back on, its directory attributes and its distinguished name.</summary>
    private sealed record ResolvedPolicy(string Root, AdLogonCredential? Credential, IReadOnlyDictionary<string, string?> Attributes, string DistinguishedName);

    /// <summary>
    /// THE resolution of a Group Policy command, for the read and the record alike: the strict parse, the operation
    /// check, the tenant by the server-trusted connection name, the object re-read by objectGUID, and the path rule.
    /// Answers the policy, or the reason it is not read. Touches no file.
    /// </summary>
    private async Task<(ResolvedPolicy? Policy, string? Refusal)> ResolveAsync(string operation, string[] tolerated, Guid commandId, string? payloadJson, CancellationToken ct)
    {
        static (ResolvedPolicy?, string?) Fail(string message) => (null, message);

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
        if (!string.Equals(p.Operation?.Trim(), operation, StringComparison.Ordinal))
            return Fail($"operation '{p.Operation}' is not allowed.");
        if (p.Unexpected is { Count: > 0 } && p.Unexpected.Keys.Any(k => !tolerated.Contains(k, StringComparer.OrdinalIgnoreCase)))
            return Fail("the request carries a field this read does not take. The policy's folder is read from the directory, never from a request.");

        var sourceConnectionName = p.SourceConnectionName?.Trim();
        if (string.IsNullOrEmpty(sourceConnectionName))
            return Fail("sourceConnectionName is missing.");
        if (!Guid.TryParse(p.ObjectGuid, out var policyObjectGuid) || policyObjectGuid == Guid.Empty)
            return Fail("objectGuid is missing or not a GUID.");

        // ── (3) Resolve the tenant, re-read the object, accept its folder. ──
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
            _logger.LogWarning("{Operation} {CommandId}: the policy's folder path was refused by the path rule.", operation, commandId);
            return Fail(refusal);
        }

        return (new ResolvedPolicy(root, await sink.ReadLogonCredentialAsync(), attributes, target.DistinguishedName), null);
    }

    /// <summary>
    /// One Group Policy command from its payload to its answer: resolved by <see cref="ResolveAsync"/>, then
    /// <paramref name="work"/> reads the files. Every way the read can end badly becomes a failed answer in this
    /// product's own words; nothing is thrown to the caller.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> RunAsync(string operation, string[] tolerated, Guid commandId, string? payloadJson, CancellationToken ct,
        Func<ResolvedPolicy, Task<(bool Success, string Message, string? ResultJson)>> work)
    {
        try
        {
            var (policy, refusal) = await ResolveAsync(operation, tolerated, commandId, payloadJson, ct);
            if (policy is null)
                return Fail(operation, refusal ?? "the policy could not be resolved.");
            try
            {
                return await work(policy);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("{Operation} {CommandId}: the policy's files were not read in time.", operation, commandId);
                return Fail(operation, FileReadTimeoutText);
            }
            catch (OperationCanceledException)
            {
                return Fail(operation, "cancelled before the policy's files were read.");
            }
            catch (GroupPolicyReadRefusedException refused)
            {
                // The reason is this product's own sentence; it names no path.
                return Fail(operation, refused.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The exception's own message can carry the path; the type and the reason in words are enough.
                _logger.LogWarning("{Operation} {CommandId}: the policy's folder could not be read ({Kind}).", operation, commandId, ex.GetType().Name);
                return Fail(operation, ex is UnauthorizedAccessException or System.Security.SecurityException
                    ? "the policy's folder could not be read: the job server's account and the connection's directory account were both refused by the domain's policies share. The job server must run on a computer of the domain."
                    : "the policy's folder could not be reached on the domain's policies share. The job server must run on a computer of the domain.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Operation} {CommandId} threw.", operation, commandId);
            return Fail(operation, AdAgentCreateExecutor.SanitizeLdapError(ex.Message));
        }
    }

    public Task<(bool Success, string Message, string? ResultJson)> ExecuteAsync(Guid commandId, string? payloadJson, CancellationToken ct) =>
        RunAsync(Operation, ReadTolerated, commandId, payloadJson, ct, async policy =>
        {
            var (root, credential, attributes, distinguishedName) = policy;
            var settings = await ReadWithinAsync(_files, credential, root, FileReadTimeout, ct);

            settings.DisplayName = Value(attributes, "displayName");
            settings.PolicyGuid = GpLink.PolicyGuidOf(distinguishedName)?.ToString("B").ToUpperInvariant();
            settings.Flags = int.TryParse(Value(attributes, "flags"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags) ? flags : null;
            settings.DirectoryVersion = long.TryParse(Value(attributes, "versionNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;
            settings.ComputerExtensionNames = Value(attributes, "gPCMachineExtensionNames");
            settings.UserExtensionNames = Value(attributes, "gPCUserExtensionNames");

            var resultJson = GroupPolicySettingsJson.Serialize(settings, MaxResultBytes);
            return (true, Describe(settings), (string?)resultJson);
        });

    /// <summary>
    /// UC041 (record and list versions): the policy as found, for a stored version. Resolved exactly as the read is;
    /// every file of the folder is read through once (hashed as it is read) and, within the bounds, its bytes are
    /// handed to <paramref name="upload"/> one file at a time. The answer lists every file with its size, hash and
    /// whether its bytes were kept, the directory attributes and a hash of the whole. READ ONLY.
    /// </summary>
    /// <param name="upload">
    /// Hands one file's bytes to IdentityCenter by their SHA-256. Answers null when they were taken, or the reason in
    /// words. It is called one file at a time, between reads and never inside the sign-in the files are read under.
    /// </param>
    public Task<(bool Success, string Message, string? ResultJson)> CaptureAsync(Guid commandId, string? payloadJson, Func<string, byte[], CancellationToken, Task<string?>> upload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(upload);
        return RunAsync(CaptureOperation, CaptureTolerated, commandId, payloadJson, ct, async policy =>
        {
            var (root, credential, attributes, distinguishedName) = policy;
            var capture = await CaptureWithinAsync(_files, credential, root, upload, CaptureTimeout, ct);

            capture.PolicyGuid = GpLink.PolicyGuidOf(distinguishedName)?.ToString("B").ToUpperInvariant();
            foreach (var name in PolicyAttributes)
                capture.Attributes[name] = Value(attributes, name);
            capture.ContentHash = GroupPolicyCapture.ComputeContentHash(capture.Attributes, capture.Files);

            var resultJson = GroupPolicyCaptureJson.Serialize(capture, MaxResultBytes);
            return (true, DescribeCapture(capture), (string?)resultJson);
        });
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
    public static Task<GroupPolicySettings> ReadWithinAsync(IGroupPolicyFileAccess files, AdLogonCredential? credential, string root, TimeSpan timeout, CancellationToken ct, GroupPolicyReadGate? gate = null) =>
        RunWithinAsync(files, credential, stop => GroupPolicyFolderReader.Read(files, root, null, stop), timeout, ct, gate);

    /// <summary>
    /// THE record of one policy's folder, under the read's gate and clock. READING and HANDING OVER are kept apart:
    /// the walk and each file's read run inside <see cref="IGroupPolicyFileAccess.Run"/> (the service's identity,
    /// then the stored sign-in when the share refuses it); the bytes of one file are then handed to
    /// <paramref name="upload"/> after that call has returned, so no request to IdentityCenter is ever made under the
    /// connection's directory account. One file's bytes are held at a time.
    /// </summary>
    public static Task<GroupPolicyCapture> CaptureWithinAsync(IGroupPolicyFileAccess files, AdLogonCredential? credential, string root,
        Func<string, byte[], CancellationToken, Task<string?>> upload, TimeSpan timeout, CancellationToken ct,
        GroupPolicyReadGate? gate = null, GroupPolicyCaptureLimits? limits = null, GroupPolicyReadLimits? walkLimits = null)
    {
        ArgumentNullException.ThrowIfNull(upload);
        return HoldWithinAsync(async stop =>
        {
            var session = new GroupPolicyCaptureSession(files, root, limits);
            files.Run(credential, () => { session.List(walkLimits, stop); return true; });
            while (GroupPolicyFolderCapture.Next(session, read => files.Run(credential, read), stop) is { } pending)
            {
                string? refused;
                try
                {
                    refused = await upload(pending.Sha256, pending.Content, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
                {
                    refused = GroupPolicyFolderCapture.HandOverFailedText;
                }
                session.Handed(pending, refused);
            }
            return session.Finish();
        }, timeout, ct, gate);
    }

    /// <summary>
    /// A Group Policy file read whose every step is on the share: <paramref name="work"/> runs as the service, then
    /// as the stored sign-in when the share refuses the service, under <see cref="HoldWithinAsync"/>.
    /// </summary>
    public static Task<T> RunWithinAsync<T>(IGroupPolicyFileAccess files, AdLogonCredential? credential, Func<CancellationToken, T> work, TimeSpan timeout, CancellationToken ct, GroupPolicyReadGate? gate = null) =>
        HoldWithinAsync(stop => Task.FromResult(files.Run(credential, () => work(stop))), timeout, ct, gate);

    /// <summary>
    /// THE gate and the clock of every Group Policy file read (the settings read and the record of a version): one
    /// at a time for the whole process; given up with a <see cref="TimeoutException"/> after
    /// <paramref name="timeout"/>, its token cancelled so the walk stops at its next step. The gate is held until
    /// <paramref name="work"/> itself has ended, not until its caller stopped waiting.
    /// </summary>
    public static async Task<T> HoldWithinAsync<T>(Func<CancellationToken, Task<T>> work, TimeSpan timeout, CancellationToken ct, GroupPolicyReadGate? gate = null)
    {
        gate ??= GroupPolicyReadGate.Shared;
        if (!gate.TryEnter())
            throw new GroupPolicyReadRefusedException(BusyText);

        // Cancelled at the deadline (and with the caller): the walk checks it before every listing, entry and file.
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop = deadline.Token;
        Task<T> read;
        try
        {
            read = Task.Run(() => work(stop), CancellationToken.None);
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

    /// <summary>One sentence for a record's completion message; counts, never a file's content.</summary>
    public static string DescribeCapture(GroupPolicyCapture c)
    {
        var kept = c.Files.Count(f => f.Kept);
        var whole = c.Complete ? "" : " Not everything was kept.";
        return $"'{Value(c.Attributes, "displayName") ?? c.PolicyGuid}': {c.FileCount} file(s), {c.TotalBytes} byte(s) in all; the bytes of {kept} of the {c.Files.Count} listed were kept.{whole}";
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

    private static (bool, string, string?) Fail(string operation, string message)
    {
        var sanitized = AdAgentCreateExecutor.SanitizeLdapError(string.Concat(operation, ": ", message));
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
