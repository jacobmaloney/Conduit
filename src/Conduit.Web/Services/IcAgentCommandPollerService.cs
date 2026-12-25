using System.Text;
using System.Text.Json;
using Conduit.Connectors.IdentityCenter;
using Conduit.DataAccess.Repositories;
using Conduit.Sync.Orchestration;

namespace Conduit.Web.Services;

/// <summary>
/// Outbound-only "Scan now" command poller + agent heartbeat. When an
/// IdentityCenter sink connection (BaseUrl + X-API-Key credential) is configured,
/// this polls IC's agent-command API every ~15s.
///
/// Key selection: the credential blob's OPTIONAL AgentApiKey (per-agent key) is
/// preferred for claim + heartbeat; ApiKey is the fallback (legacy mode) and is
/// ALWAYS what the sync source/sink and the legacy pending/ack path use — IC's
/// TenantDataPolicy denies per-agent keys on the data endpoints, so one key
/// cannot serve both channels.
///
/// Preferred (V140, per-agent key carrying an agent_id claim):
///   POST /api/agent/commands/claim              → atomically claims this agent's commands
///   POST /api/agent/commands/{id}/complete      → { success, message }
///   POST /api/agent/heartbeat (every ~60s)      → { version, capabilities[] };
///                                                 response echoes the server-assigned
///                                                 identity { agentId, name, location }
///
/// Fallback (older IC server, or a shared key without agent_id — claim answers
/// 404/405 for the former, 401/403 for the latter):
///   GET  /api/agent/commands/pending            → untargeted commands only
///   POST /api/agent/commands/{id}/ack           → legacy claim
///   POST /api/agent/commands/{id}/complete
///
/// For commandType "RunSqlDiscovery" it triggers Run-Now of the first (or the
/// payload-named) enabled Sync Project whose SOURCE is the SQL Discovery
/// connector, using the same IsRunning CAS + preClaimed orchestrator path the
/// manual Run-Now API uses.
///
/// 404 on the legacy pending endpoint means "feature not deployed" — logged ONCE
/// per endpoint at Debug, then polled quietly. Nothing in here may ever crash the host.
/// </summary>
public sealed class IcAgentCommandPollerService : BackgroundService
{
    private const string CommandRunSqlDiscovery = "RunSqlDiscovery";
    private const string CommandApplyObjectWrite = "ApplyObjectWrite";
    private const string CommandApplySqlWrite = "ApplySqlWrite";
    private const string CommandStopSqlService = "StopSqlService";
    private const string CommandApplyAwsWrite = "ApplyAwsWrite";
    private const string CommandApplyIntuneAction = "ApplyIntuneAction";
    private const string CommandApplyScimWrite = "ApplyScimWrite";
    private const string CommandApplyEntraWrite = "ApplyEntraWrite";
    // EXCHANGE-ONLINE-WRITE-01: a change to an Exchange Online mailbox, behind this job server's own switch.
    private const string CommandApplyExchangeWrite = ExchangeWriteGate.CommandType;
    private const string CommandCreateAdAccount = "CreateAdAccount";
    private const string CommandBrowseContainers = "BrowseContainers";
    private const string CommandEvaluateDynamicGroup = "EvaluateDynamicGroup";
    private const string CommandRebuildDynamicGroup = "RebuildDynamicGroup";
    private const string CommandSetDynamicGroupRules = "SetDynamicGroupRules";
    private const string CommandConvertDynamicGroupToStatic = "ConvertDynamicGroupToStatic";
    private const string CommandPreviewDynamicGroupRule = "PreviewDynamicGroupRule";
    private const string CommandReadGroupPolicySettings = "ReadGroupPolicySettings";
    private const string CommandCaptureGroupPolicy = "CaptureGroupPolicy";
    private const string CommandRunScript = "RunScript";
    private const string SqlDiscoverySystemType = "SqlDiscovery";

    private static readonly string[] DefaultCapabilities = { "AdIdentitySync", "SqlDiscovery", "AdDynamicGroups" };
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);
    /// <summary>How often the heartbeat loop looks whether an endpoint's <see cref="HeartbeatInterval"/> has passed.</summary>
    private static readonly TimeSpan HeartbeatTick = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ClaimReprobeInterval = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly IcEndpointDirectory _endpoints;
    private readonly IcAgentStatusService _status;
    private readonly SqlDiscoveryRunner _discoveryRunner;
    private readonly ILogger<IcAgentCommandPollerService> _logger;

    /// <summary>BaseUrls whose pending endpoint returned 404 (feature not deployed) — log once each.</summary>
    private readonly HashSet<string> _notDeployedLogged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>BaseUrls where /claim is unusable (older server or shared key) + when we last probed it.</summary>
    private readonly Dictionary<string, DateTime> _legacyModeSince = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Last heartbeat attempt per BaseUrl (UTC).</summary>
    private readonly Dictionary<string, DateTime> _lastHeartbeatAttempt = new(StringComparer.OrdinalIgnoreCase);

    public IcAgentCommandPollerService(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IcEndpointDirectory endpoints,
        IcAgentStatusService status,
        SqlDiscoveryRunner discoveryRunner,
        ILogger<IcAgentCommandPollerService> logger)
    {
        _scopeFactory = scopeFactory;
        _httpFactory = httpFactory;
        _config = config;
        _endpoints = endpoints;
        _status = status;
        _discoveryRunner = discoveryRunner;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue("AgentCommands:Enabled", true))
        {
            _logger.LogInformation("IC agent command poller disabled via AgentCommands:Enabled=false.");
            return;
        }

        var intervalSeconds = Math.Clamp(_config.GetValue("AgentCommands:PollIntervalSeconds", 15), 5, 3600);
        _logger.LogInformation("IC agent command poller started (interval {Interval}s, heartbeat {Heartbeat}s).",
            intervalSeconds, (int)HeartbeatInterval.TotalSeconds);

        // Initial delay lets the app finish booting (DB init, setup checks).
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
        catch (OperationCanceledException) { return; }

        // The heartbeat runs on its own loop: commands are claimed in batches and run one after another, and a long
        // one (a script may run for an hour) must not make this job server look offline. The first pass is awaited,
        // so the enrolled identity is known before the first command is claimed, as it was when one loop did both.
        await HeartbeatPassAsync(stoppingToken);
        var heartbeats = HeartbeatLoopAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never crash the host. Whatever went wrong this tick, try again next tick.
                _logger.LogDebug(ex, "IC agent command poll tick failed; retrying next interval.");
            }

            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) break; }
            catch (OperationCanceledException) { break; }
        }

        await heartbeats;
    }

    /// <summary>Every <see cref="HeartbeatTick"/>: a heartbeat to each endpoint whose minute has passed. Never throws.</summary>
    private async Task HeartbeatLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(HeartbeatTick);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) break; }
            catch (OperationCanceledException) { break; }
            await HeartbeatPassAsync(stoppingToken);
        }
    }

    /// <summary>One pass over the endpoints. Only this pass touches <see cref="_lastHeartbeatAttempt"/>, and passes never overlap.</summary>
    private async Task HeartbeatPassAsync(CancellationToken ct)
    {
        try
        {
            foreach (var endpoint in await _endpoints.DiscoverAsync())
            {
                ct.ThrowIfCancellationRequested();
                await HeartbeatIfDueAsync(endpoint.BaseUrl, endpoint.ChannelKey, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Never crash the host; the next pass tries again.
            _logger.LogDebug(ex, "IC agent heartbeat pass failed; retrying on the next one.");
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        // Endpoint discovery and key selection live in IcEndpointDirectory, shared with
        // the job-queue executor (SYNC-SERVICE-06); this service consumes the result.
        // Outcomes IdentityCenter has not taken yet go first: they are work already done.
        await ReportParkedAsync(ct);
        foreach (var endpoint in await _endpoints.DiscoverAsync())
        {
            ct.ThrowIfCancellationRequested();
            // AgentApiKey (per-agent key) drives claim + heartbeat when present;
            // the legacy pending/ack path always uses the shared ApiKey.
            _status.Update(endpoint.BaseUrl, s =>
            {
                s.KeyConfigured = true;
                s.KeySource = endpoint.KeySource;
            });
            // The heartbeat is HeartbeatLoopAsync's, so it keeps going while a command here runs.
            await PollEndpointAsync(endpoint.BaseUrl, endpoint.ChannelKey, endpoint.ApiKey, ct);
        }
    }

    // ── Heartbeat ───────────────────────────────────────────────────────────

    /// <summary>The connected systems announced on every heartbeat; an unreadable list announces nothing rather than failing the heartbeat.</summary>
    private async Task<IReadOnlyList<IcHeartbeatBody.ConnectedSystem>> AnnounceableSystemsAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var tenants = await scope.ServiceProvider.GetRequiredService<TenantRepository>().GetAllAsync();
            return IcHeartbeatBody.Announceable(tenants);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Connected systems could not be read for the heartbeat; announcing none this time.");
            return Array.Empty<IcHeartbeatBody.ConnectedSystem>();
        }
    }

    /// <summary>The scripts switch and open access, read for every heartbeat; anything but "scripts on, open access off" announces nothing.</summary>
    private async Task<bool> ScriptsSwitchedOnAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            return await ScriptRunExecutor.AnnouncedAsync(
                scope.ServiceProvider.GetRequiredService<IScriptRunSwitch>(),
                scope.ServiceProvider.GetRequiredService<IOpenAccessReading>());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "The scripts setting could not be read for the heartbeat; scripts are not announced this time.");
            return false;
        }
    }

    /// <summary>
    /// The public half of this job server's script key, for a heartbeat that announces scripts; made on first need.
    /// Null when it cannot be read or made: the heartbeat then carries no key, as it does with scripts off, and
    /// IdentityCenter keeps the key it already approved for this job server; a heartbeat that fails would be worse.
    /// </summary>
    private async Task<ScriptRunKeyAnnouncement?> ScriptKeyAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            using var pair = await scope.ServiceProvider.GetRequiredService<IScriptRunKey>().GetOrCreateAsync();
            return new ScriptRunKeyAnnouncement(pair.Id, pair.Spki);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "This job server's script key could not be read or made; the heartbeat carries none this time.");
            return null;
        }
    }

    private async Task HeartbeatIfDueAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_lastHeartbeatAttempt.TryGetValue(baseUrl, out var last) && now - last < HeartbeatInterval)
            return;
        _lastHeartbeatAttempt[baseUrl] = now;

        var client = CreateClient(apiKey);
        var version = GetType().Assembly.GetName().Version?.ToString() ?? "unknown";
        // The scripts capability is announced only while an administrator has scripts switched on here; it is never taken from config.
        var scriptsOn = await ScriptsSwitchedOnAsync();
        var capabilities = IcHeartbeatBody.Capabilities(
            _config.GetSection("IcAgent:Capabilities").Get<string[]>() is { Length: > 0 } configured ? configured : DefaultCapabilities,
            scriptsOn);
        // RUN-AS-ACCOUNT-01: the key rides only with the Scripts capability; with scripts off IdentityCenter forgets it.
        var scriptKey = scriptsOn ? await ScriptKeyAsync() : null;

        try
        {
            // ZERO-TOUCH-01: the body names this installation and the connected systems it serves, so IdentityCenter can
            // give a valid key its registration back and turn each connected system into a connection (never credentials).
            var body = IcHeartbeatBody.Build(version, capabilities, ConduitInstanceIdentity.Name, Environment.MachineName, await AnnounceableSystemsAsync(), scriptKey);
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync($"{baseUrl}/api/agent/heartbeat", content, ct);

            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                Guid? agentId = null;
                string? name = null, location = null;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("agentId", out var idEl)
                            && Guid.TryParse(idEl.GetString(), out var parsed))
                            agentId = parsed;
                        if (doc.RootElement.TryGetProperty("name", out var nameEl))
                            name = nameEl.GetString();
                        if (doc.RootElement.TryGetProperty("location", out var locEl)
                            && locEl.ValueKind == JsonValueKind.String)
                            location = locEl.GetString();
                    }
                }
                catch (JsonException) { /* identity display is best-effort */ }

                _status.Update(baseUrl, s =>
                {
                    s.LastHeartbeatUtc = now;
                    s.LastHeartbeatOk = true;
                    s.LastHeartbeatError = null;
                    s.AgentId = agentId;
                    s.AgentName = name;
                    s.AgentLocation = location;
                });
                // The enrolled identity is what this installation IS to that IdentityCenter: objects pushed there carry
                // it as their job server, so no second, inactive agent row is ever registered from a batch (ZERO-TOUCH-01).
                if (agentId.HasValue)
                    ConduitInstanceIdentity.RecordEnrolledAgent(baseUrl, agentId.Value);
                _logger.LogDebug("IC agent heartbeat ok at {BaseUrl} — enrolled as '{Name}' ({AgentId}).", baseUrl, name, agentId);

                // Drift check (advisory, non-blocking): the key driving this channel should
                // be bound to THIS installation's provenance id, so write-back commands route
                // to the same agent that stamps Objects.SourceJobServerId. A mismatch means
                // the agent was enrolled in IC without (or with a wrong) instance id.
                if (agentId.HasValue && agentId.Value != ConduitInstanceIdentity.InstanceId)
                {
                    _logger.LogWarning(
                        "IC agent key at {BaseUrl} is bound to agent id {EnrolledId}, which differs from this instance's provenance id {InstanceId} — write-back may not route to this agent. Re-enroll in IdentityCenter using this instance's Instance ID.",
                        baseUrl, agentId.Value, ConduitInstanceIdentity.InstanceId);
                }
            }
            else
            {
                // 404/405: older IC server. 401/403: shared key without agent_id, or (ZERO-TOUCH-01) a registration an
                // administrator deactivated, which IdentityCenter says in its own words. 429: too chatty.
                var refusal = IcHeartbeatBody.DescribeRefusal((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                _status.Update(baseUrl, s =>
                {
                    s.LastHeartbeatUtc = now;
                    s.LastHeartbeatOk = false;
                    s.LastHeartbeatError = refusal;
                });
                _logger.LogDebug("IC agent heartbeat at {BaseUrl} returned {Refusal}.", baseUrl, refusal);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _status.Update(baseUrl, s =>
            {
                s.LastHeartbeatUtc = now;
                s.LastHeartbeatOk = false;
                s.LastHeartbeatError = ex.Message;
            });
            _logger.LogDebug("IC agent heartbeat at {BaseUrl} unreachable ({Message}).", baseUrl, ex.Message);
        }
    }

    // ── Command polling ─────────────────────────────────────────────────────

    private async Task PollEndpointAsync(string baseUrl, string channelApiKey, string legacyApiKey, CancellationToken ct)
    {
        if (!IsInLegacyMode(baseUrl))
        {
            // Claim path (and the completes of claimed commands) runs on the
            // channel key — the per-agent AgentApiKey when configured.
            var client = CreateClient(channelApiKey);
            var claimOutcome = await TryClaimAsync(client, baseUrl, ct);
            if (claimOutcome.ChannelAvailable)
            {
                _status.Update(baseUrl, s => s.Mode = "Claim");
                foreach (var command in claimOutcome.Commands)
                {
                    ct.ThrowIfCancellationRequested();
                    await HandleCommandAsync(client, baseUrl, command, alreadyClaimed: true, ct);
                }
                return;
            }
            // Claim endpoint unusable (older IC server or shared key) — drop to the
            // legacy path and re-probe claim periodically in case IC gets upgraded.
            _legacyModeSince[baseUrl] = DateTime.UtcNow;
            _status.Update(baseUrl, s => s.Mode = "Legacy");
            _logger.LogInformation("IC agent commands at {BaseUrl}: claim endpoint unavailable ({Reason}) — using the legacy untargeted poll path.",
                baseUrl, claimOutcome.Reason);
        }

        // Legacy pending/ack/complete always runs on the shared ApiKey — IC's
        // legacy endpoints sit behind TenantDataPolicy, which denies per-agent keys.
        await PollLegacyAsync(CreateClient(legacyApiKey), baseUrl, ct);
    }

    private bool IsInLegacyMode(string baseUrl)
    {
        if (!_legacyModeSince.TryGetValue(baseUrl, out var since)) return false;
        if (DateTime.UtcNow - since < ClaimReprobeInterval) return true;
        _legacyModeSince.Remove(baseUrl); // time to re-probe claim
        return false;
    }

    private sealed record ClaimOutcome(bool ChannelAvailable, string Reason, List<PendingCommand> Commands);

    private async Task<ClaimOutcome> TryClaimAsync(HttpClient client, string baseUrl, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent("{\"max\":10}", Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync($"{baseUrl}/api/agent/commands/claim", content, ct);

            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                try
                {
                    return new ClaimOutcome(true, "ok", ParsePendingCommands(json));
                }
                catch (JsonException ex)
                {
                    _logger.LogDebug(ex, "IC agent claim at {BaseUrl} returned an unparseable payload.", baseUrl);
                    return new ClaimOutcome(true, "ok", new List<PendingCommand>());
                }
            }

            var status = (int)resp.StatusCode;
            if (status is 404 or 405 or 401 or 403)
                return new ClaimOutcome(false, $"HTTP {status}", new List<PendingCommand>());

            // Transient server-side trouble: stay on the claim channel, just skip this tick.
            _logger.LogDebug("IC agent claim at {BaseUrl} returned HTTP {Status}; retrying next tick.", baseUrl, status);
            return new ClaimOutcome(true, $"HTTP {status}", new List<PendingCommand>());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug("IC agent claim at {BaseUrl} unreachable ({Message}).", baseUrl, ex.Message);
            return new ClaimOutcome(true, "unreachable", new List<PendingCommand>());
        }
    }

    private async Task PollLegacyAsync(HttpClient client, string baseUrl, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await client.GetAsync($"{baseUrl}/api/agent/commands/pending", ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug("IC agent command poll: {BaseUrl} unreachable ({Message}).", baseUrl, ex.Message);
            return;
        }

        using (resp)
        {
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (_notDeployedLogged.Add(baseUrl))
                    _logger.LogDebug("IC agent command API not deployed at {BaseUrl} (404 on /api/agent/commands/pending) — will keep polling quietly.", baseUrl);
                return;
            }
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("IC agent command poll: {BaseUrl} returned HTTP {Status}.", baseUrl, (int)resp.StatusCode);
                return;
            }

            // The endpoint exists (deployed since the last 404, if any).
            _notDeployedLogged.Remove(baseUrl);

            var json = await resp.Content.ReadAsStringAsync(ct);
            List<PendingCommand> commands;
            try
            {
                commands = ParsePendingCommands(json);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "IC agent command poll: {BaseUrl} returned an unparseable pending payload.", baseUrl);
                return;
            }

            foreach (var command in commands)
            {
                ct.ThrowIfCancellationRequested();
                await HandleCommandAsync(client, baseUrl, command, alreadyClaimed: false, ct);
            }
        }
    }

    private HttpClient CreateClient(string apiKey)
    {
        var client = _httpFactory.CreateClient("IcAgentCommandPoller");
        client.Timeout = TimeSpan.FromSeconds(20);
        client.DefaultRequestHeaders.Remove("X-API-Key");
        client.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        return client;
    }

    private sealed record PendingCommand(Guid Id, string CommandType, string? PayloadJson);

    private static List<PendingCommand> ParsePendingCommands(string json)
    {
        var commands = new List<PendingCommand>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return commands;
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            Guid id = Guid.Empty;
            string? type = null, payload = null;
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.NameEquals("id") && prop.Value.ValueKind == JsonValueKind.String)
                    Guid.TryParse(prop.Value.GetString(), out id);
                else if (prop.NameEquals("commandType") && prop.Value.ValueKind == JsonValueKind.String)
                    type = prop.Value.GetString();
                else if (prop.NameEquals("payloadJson"))
                    payload = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
            }
            if (id != Guid.Empty && !string.IsNullOrEmpty(type))
                commands.Add(new PendingCommand(id, type!, payload));
        }
        return commands;
    }

    private async Task HandleCommandAsync(HttpClient client, string baseUrl, PendingCommand command, bool alreadyClaimed, CancellationToken ct)
    {
        // Legacy path: claim first — even for unsupported types, so IC stops re-offering
        // it. The claim channel returns commands already Acked, so no separate ack there.
        if (!alreadyClaimed
            && !await PostAsync(client, $"{baseUrl}/api/agent/commands/{command.Id}/ack", null, ct))
        {
            _logger.LogDebug("IC agent command {Id}: ack failed; leaving for next poll.", command.Id);
            return;
        }

        bool success;
        string message;
        string? resultJson = null;   // structured result — currently only CreateAdAccount reports one
        if (string.Equals(command.CommandType, CommandRunSqlDiscovery, StringComparison.OrdinalIgnoreCase))
        {
            (success, message) = await RunSqlDiscoveryAsync(command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplyObjectWrite, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await ApplyObjectWriteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplySqlWrite, StringComparison.OrdinalIgnoreCase))
        {
            (success, message) = await ApplySqlWriteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandStopSqlService, StringComparison.OrdinalIgnoreCase))
        {
            (success, message) = await StopSqlServiceAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplyAwsWrite, StringComparison.OrdinalIgnoreCase))
        {
            (success, message) = await ApplyAwsWriteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplyIntuneAction, StringComparison.OrdinalIgnoreCase))
        {
            (success, message) = await ApplyIntuneActionAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplyEntraWrite, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await ApplyEntraWriteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplyExchangeWrite, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await ApplyExchangeWriteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandApplyScimWrite, StringComparison.OrdinalIgnoreCase))
        {
            (success, message) = await ApplyScimWriteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandCreateAdAccount, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await CreateAdAccountAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandBrowseContainers, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await BrowseContainersAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandEvaluateDynamicGroup, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await DynamicGroupAsync(command.Id, command.PayloadJson, CommandEvaluateDynamicGroup, ct);
        }
        else if (string.Equals(command.CommandType, CommandRebuildDynamicGroup, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await DynamicGroupAsync(command.Id, command.PayloadJson, CommandRebuildDynamicGroup, ct);
        }
        else if (string.Equals(command.CommandType, CommandSetDynamicGroupRules, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await DynamicGroupAsync(command.Id, command.PayloadJson, CommandSetDynamicGroupRules, ct);
        }
        else if (string.Equals(command.CommandType, CommandConvertDynamicGroupToStatic, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await DynamicGroupAsync(command.Id, command.PayloadJson, CommandConvertDynamicGroupToStatic, ct);
        }
        else if (string.Equals(command.CommandType, CommandPreviewDynamicGroupRule, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await DynamicGroupAsync(command.Id, command.PayloadJson, CommandPreviewDynamicGroupRule, ct);
        }
        else if (string.Equals(command.CommandType, CommandReadGroupPolicySettings, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await ReadGroupPolicySettingsAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, Conduit.Readers.ActiveDirectory.ObjectAttributesReading.Operation, StringComparison.OrdinalIgnoreCase))
        {
            // ATTRIBUTE-EDITOR-01: READ-ONLY, one object's attributes. The payload is never logged here.
            using var attributeScope = _scopeFactory.CreateScope();
            (success, message, resultJson) = await attributeScope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentObjectAttributesExecutor>()
                .ExecuteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, Conduit.Readers.ActiveDirectory.CloudObjectAttributesReading.Operation, StringComparison.OrdinalIgnoreCase))
        {
            // ENTRA-ATTRIBUTES-01: READ-ONLY, one Microsoft Entra object's properties. The payload is never logged here.
            using var cloudAttributeScope = _scopeFactory.CreateScope();
            (success, message, resultJson) = await cloudAttributeScope.ServiceProvider.GetRequiredService<Conduit.Web.Services.EntraAgentObjectAttributesExecutor>()
                .ExecuteAsync(command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandCaptureGroupPolicy, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await CaptureGroupPolicyAsync(client, baseUrl, command.Id, command.PayloadJson, ct);
        }
        else if (string.Equals(command.CommandType, CommandRunScript, StringComparison.OrdinalIgnoreCase))
        {
            (success, message, resultJson) = await RunScriptAsync(baseUrl, command.Id, command.PayloadJson, ct);
        }
        else
        {
            success = false;
            message = $"Unsupported commandType '{command.CommandType}'.";
            _logger.LogWarning("IC agent command {Id}: unsupported commandType '{Type}'.", command.Id, command.CommandType);
        }

        // resultJson is optional on the wire (backward-compatible): only sent when the verb produced one.
        var completeBody = resultJson is null
            ? JsonSerializer.Serialize(new { success, message })
            : JsonSerializer.Serialize(new { success, message, resultJson });
        var completeUrl = $"{baseUrl}/api/agent/commands/{command.Id}/complete";
        var (status, reason) = await PostForStatusAsync(client, completeUrl, completeBody, ct);
        // First live run (2026-12-25): IdentityCenter's API restarted one second before a finished mailbox change was
        // reported, the one report was refused at the socket, and the outcome was lost. The work is done either
        // way, so while nobody answers the report is set aside and sent again on later passes. It is never waited
        // for here: the commands claimed with this one must not sit behind it until IdentityCenter gives them up.
        if (CompletionReport.IsNoAnswer(status))
        {
            await ParkAsync(new UnreportedCompletion
            {
                Id = command.Id, CommandType = command.CommandType, Url = completeUrl, Body = completeBody,
                BodyWithoutResult = resultJson is null ? null : JsonSerializer.Serialize(new { success, message }),
                ApiKey = client.DefaultRequestHeaders.TryGetValues("X-API-Key", out var keys) ? keys.FirstOrDefault() ?? "" : "",
                Success = success, Message = message, ParkedAtUtc = DateTime.UtcNow,
            }, status, reason);
            return;
        }
        await ConcludeReportAsync(client, command.Id, command.CommandType, completeUrl, resultJson is null ? null : JsonSerializer.Serialize(new { success, message }),
            status, reason, success, message, ct);
    }

    /// <summary>
    /// A finished command whose outcome IdentityCenter has not taken yet. Nothing here can carry a command out again.
    /// A class, not a record: a record's generated text would print <see cref="ApiKey"/> (security review 2026-12-25).
    /// </summary>
    private sealed class UnreportedCompletion
    {
        public Guid Id { get; init; }
        public string CommandType { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        public string Body { get; init; } = string.Empty;
        public string? BodyWithoutResult { get; init; }
        /// <summary>Held in memory only; never written down. Looked up again from the endpoint after a restart.</summary>
        public string ApiKey { get; set; } = string.Empty;
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public DateTime ParkedAtUtc { get; init; }
        /// <summary>Which of its endpoint's two keys the report goes with: the shared one (the older command path) or the per-agent one.</summary>
        public bool SharedKey { get; set; }
        public int Attempt { get; set; }
        public DateTime NextTryUtc { get; set; }
        public override string ToString() => string.Concat(Id.ToString(), " (", CommandType, ")");
    }

    private readonly List<UnreportedCompletion> _unreported = new();
    private bool _parkedLoaded;

    private async Task ParkAsync(UnreportedCompletion report, int status, string reason)
    {
        report.NextTryUtc = DateTime.UtcNow + CompletionReport.RetryDelays[0];
        try
        {
            var endpoint = (await _endpoints.DiscoverAsync()).FirstOrDefault(e => ParkedOutcomes.BelongsTo(report.Url, e.BaseUrl));
            report.SharedKey = endpoint is not null && report.ApiKey == endpoint.ApiKey && report.ApiKey != endpoint.ChannelKey;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "The endpoint of a set-aside outcome could not be looked up; its per-agent key is assumed after a restart."); }
        _unreported.Add(report);
        _logger.LogWarning("IC agent command {Id} ({Type}): the outcome could not be reported (HTTP {Status}: {Reason}); trying again in {Seconds} s.",
            report.Id, report.CommandType, status, reason, (int)CompletionReport.RetryDelays[0].TotalSeconds);
        await SaveParkedAsync();
    }

    /// <summary>
    /// PARKED-OUTCOMES-KEPT-01 (security review 2026-12-25): the set-aside outcomes are written to this job server's
    /// settings, without any key, so a restart while IdentityCenter is away does not lose work already done. Never
    /// throws: a failure to write leaves them in memory, as before.
    /// </summary>
    private async Task SaveParkedAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<SystemConfigurationService>().SetAsync(ParkedOutcomes.Key,
                ParkedOutcomes.Serialize(_unreported.Select(r => new ParkedOutcomes.Entry(r.Id, r.CommandType, r.Url, r.Body, r.BodyWithoutResult,
                    r.Success, r.Message, r.Attempt, r.ParkedAtUtc, r.SharedKey))),
                "String", "Outcomes of finished commands that IdentityCenter has not taken yet. Sent again until it answers.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The outcomes not yet reported could not be written down; they are kept in memory only.");
        }
    }

    /// <summary>Once, before the first pass: the outcomes a previous run of this job server set aside, each with its endpoint's key again.</summary>
    private async Task LoadParkedAsync()
    {
        if (_parkedLoaded) return;
        _parkedLoaded = true;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var stored = ParkedOutcomes.Parse(await scope.ServiceProvider.GetRequiredService<SystemConfigurationService>().GetAsync(ParkedOutcomes.Key));
            if (stored.Count == 0) return;
            var endpoints = await _endpoints.DiscoverAsync();
            foreach (var entry in stored)
            {
                if (DateTime.UtcNow - entry.ParkedAtUtc > ParkedOutcomes.KeptFor || _unreported.Any(r => r.Id == entry.Id)) continue;
                // The key the report goes with is the endpoint's: the per-agent key when it has one.
                var endpoint = endpoints.FirstOrDefault(e => ParkedOutcomes.BelongsTo(entry.Url, e.BaseUrl));
                if (endpoint is null)
                {
                    _logger.LogWarning("IC agent command {Id} ({Type}): its outcome was set aside before a restart, but no IdentityCenter endpoint now matches it; it is not sent.", entry.Id, entry.CommandType);
                    continue;
                }
                _unreported.Add(new UnreportedCompletion
                {
                    Id = entry.Id, CommandType = entry.CommandType, Url = entry.Url, Body = entry.Body, BodyWithoutResult = entry.BodyWithoutResult,
                    ApiKey = entry.SharedKey ? endpoint.ApiKey : endpoint.ChannelKey, SharedKey = entry.SharedKey, Success = entry.Success, Message = entry.Message, ParkedAtUtc = entry.ParkedAtUtc,
                    Attempt = entry.Attempt, NextTryUtc = DateTime.UtcNow,
                });
            }
            if (_unreported.Count > 0)
                _logger.LogInformation("{Count} outcome(s) set aside before this job server restarted will be reported again.", _unreported.Count);
            await SaveParkedAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The outcomes set aside before a restart could not be read.");
        }
    }

    /// <summary>Sends each set-aside outcome that is due, once. Called at the start of a pass, before anything new is claimed.</summary>
    private async Task ReportParkedAsync(CancellationToken ct)
    {
        await LoadParkedAsync();
        var changed = false;
        foreach (var report in _unreported.Where(r => r.NextTryUtc <= DateTime.UtcNow).ToList())
        {
            ct.ThrowIfCancellationRequested();
            var client = CreateClient(report.ApiKey);
            var (status, reason) = await PostForStatusAsync(client, report.Url, report.Body, ct);
            changed = true;
            if (CompletionReport.IsNoAnswer(status))
            {
                report.Attempt++;
                if (report.Attempt < CompletionReport.RetryDelays.Count)
                {
                    report.NextTryUtc = DateTime.UtcNow + CompletionReport.RetryDelays[report.Attempt];
                    continue;
                }
                _unreported.Remove(report);
                _logger.LogWarning("IC agent command {Id} ({Type}): the outcome was never taken by IdentityCenter (HTTP {Status}: {Reason}) and is no longer sent; run outcome {Success} — {Message}",
                    report.Id, report.CommandType, status, reason, report.Success, report.Message);
                continue;
            }
            _unreported.Remove(report);
            if (CompletionReport.AlreadyTaken(status))
            {
                // Review, 2026-12-25: IdentityCenter answers a second report of a finished command 404, as it does an
                // unknown one. This outcome was set aside because an earlier send got no answer, so the likely reading
                // is that the earlier send was taken and its answer lost. Said as that, not as a refusal.
                _logger.LogInformation("IC agent command {Id} ({Type}): IdentityCenter no longer waits for this outcome (HTTP {Status}); an earlier report that got no answer was most likely taken. Run outcome {Success} — {Message}",
                    report.Id, report.CommandType, status, report.Success, report.Message);
                continue;
            }
            await ConcludeReportAsync(client, report.Id, report.CommandType, report.Url, report.BodyWithoutResult, status, reason, report.Success, report.Message, ct);
        }
        if (changed) await SaveParkedAsync();
    }

    /// <summary>What an ANSWER to a report means: taken, or refused (and, for a refusal of the structured result, sent once more without it).</summary>
    private async Task ConcludeReportAsync(HttpClient client, Guid id, string commandType, string completeUrl, string? bodyWithoutResult,
        int status, string reason, bool success, string message, CancellationToken ct)
    {
        if (status is >= 200 and < 300)
        {
            _logger.LogInformation("IC agent command {Id} ({Type}) completed: {Success} — {Message}", id, commandType, success, message);
            return;
        }

        // A refused completion leaves the command Acked in IdentityCenter for good: nothing re-offers a claimed
        // command and the portal waits on it until its own timeout. Say so at Warning with the server's reason.
        // When the refusal is about the structured result (HTTP 400: the server bounds it), report the outcome
        // once more without it, so the command at least reaches Completed or Failed with its message.
        _logger.LogWarning("IC agent command {Id} ({Type}): complete callback refused (HTTP {Status}: {Reason}); run outcome {Success} — {Message}",
            id, commandType, status, reason, success, message);
        if (status == 400 && bodyWithoutResult is not null)
        {
            var (retryStatus, retryReason) = await PostForStatusAsync(client, completeUrl, bodyWithoutResult, ct);
            if (retryStatus is >= 200 and < 300)
                _logger.LogWarning("IC agent command {Id}: completed without its structured result; the portal shows the message only.", id);
            else
                _logger.LogWarning("IC agent command {Id}: the retry without the structured result was refused too (HTTP {Status}: {Reason}).", id, retryStatus, retryReason);
        }
    }

    /// <summary>
    /// DYNAMIC-GROUPS-01/-03 (UC034): thin shim; the parse, the tenant resolution, the read-only evaluation and the
    /// rebuild live in AdAgentDynamicGroupExecutor, resolved from a per-command DI scope. The command type names the
    /// operation the payload must carry.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> DynamicGroupAsync(Guid commandId, string? payloadJson, string operation, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentDynamicGroupExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct, operation);
    }

    /// <summary>
    /// Run-Now of the SQL Discovery project, awaited so the complete callback
    /// carries the real run outcome. Uses the SAME IsRunning CAS + preClaimed
    /// orchestrator contract the manual Run-Now API endpoint uses.
    /// </summary>
    private async Task<(bool Success, string Message)> RunSqlDiscoveryAsync(string? payloadJson, CancellationToken ct)
    {
        string? requestedName = null;
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(payloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("projectName", out var nameEl)
                    && nameEl.ValueKind == JsonValueKind.String)
                {
                    requestedName = nameEl.GetString();
                }
            }
            catch (JsonException) { /* payload is advisory; fall through to first project */ }
        }

        // Shared with the SPN watcher — one run-CAS/orchestrator code path.
        return await _discoveryRunner.RunAsync(requestedName, ct);
    }

    /// <summary>
    /// ApplyObjectWrite: route a single GUID-addressed AD write through this agent.
    /// Thin shim — all allow-listing/validation/LDAP lives in AdAgentWriteExecutor,
    /// resolved from a per-command DI scope (TenantRepository + CredentialProtector
    /// + connector adapters are scoped). The raw payload is NEVER logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> ApplyObjectWriteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentWriteExecutor>();
        var (ok, message) = await executor.ExecuteAsync(commandId, payloadJson, ct);
        // Structured result (currently only the sealed password reset) rides back on the
        // completion body exactly like CreateAdAccount's. Never logged.
        return (ok, message, executor.LastResultJson);
    }

    /// <summary>
    /// ApplySqlWrite: route a single SQL Server security DDL change through this
    /// agent. Thin shim — all allow-listing / identifier validation / parameterized
    /// QUOTENAME DDL lives in SqlAgentWriteExecutor, resolved from a per-command DI
    /// scope (the CredentialProtector it needs is scoped). Raw payload NEVER logged.
    /// </summary>
    private async Task<(bool Success, string Message)> ApplySqlWriteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.SqlAgentWriteExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// ApplyAwsWrite: route a single whitelisted AWS IAM change through this agent.
    /// Thin shim — all allow-listing / name + ARN validation / privileged-attach
    /// backstop / AWS SDK calls live in AwsAgentWriteExecutor (+ AwsIamWriter),
    /// resolved from a per-command DI scope (the CredentialProtector it needs is
    /// scoped). The raw payload is NEVER logged here.
    /// </summary>
    private async Task<(bool Success, string Message)> ApplyAwsWriteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AwsAgentWriteExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// ApplyIntuneAction (INTUNE-ACTIONS-01): one Intune device action through this agent. Thin shim: the allow-list,
    /// privileged marker, live target check and Graph calls live in IntuneAgentActionExecutor (+ IntuneDeviceWriter).
    /// The raw payload is never logged here.
    /// </summary>
    private async Task<(bool Success, string Message)> ApplyIntuneActionAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.IntuneAgentActionExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// ApplyEntraWrite (ENTRA-WRITE-VIA-AGENT-01): one change to an Entra account or group through this agent. Thin
    /// shim: the operation list, the class check, the live group check and the Graph calls live in
    /// EntraAgentWriteExecutor (+ EntraDirectoryWriter). The raw payload is never logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> ApplyEntraWriteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.EntraAgentWriteExecutor>();
        var (ok, message) = await executor.ExecuteAsync(commandId, payloadJson, ct);
        // A password reset and a new account return the password sealed to whoever asked, as the directory reset does. Never logged.
        return (ok, message, executor.LastResultJson);
    }

    /// <summary>
    /// ApplyExchangeWrite: a thin shim. The switch, the allow-list, every refusal and the write are
    /// ExchangeAgentWriteExecutor's, resolved from a per-command scope. The mailbox as Exchange reported it after
    /// the change rides back on the completion body, so IdentityCenter records what was written and not what it
    /// asked for. The payload is never logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> ApplyExchangeWriteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.ExchangeAgentWriteExecutor>();
        var (ok, message) = await executor.ExecuteAsync(commandId, payloadJson, ct);
        return (ok, message, executor.LastResultJson);
    }

    /// <summary>
    /// ApplyScimWrite: route one lifecycle change to one SCIM user (enable/disable, replace
    /// attributes, set manager) through this agent. Thin shim — the allow-lists, the closed
    /// attribute map and the credential resolution live in ScimAgentWriteExecutor, resolved from
    /// a per-command DI scope (the CredentialProtector it needs is scoped). Raw payload NEVER logged.
    /// </summary>
    private async Task<(bool Success, string Message)> ApplyScimWriteAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.ScimAgentWriteExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// StopSqlService: stop (or, in dry-run, only report) the SQL Server Windows service on a
    /// discovered on-prem host — the decommission-execution verb. All validation, the
    /// service-name allow-list, dry-run handling, and the remote Invoke-Command live in
    /// SqlServiceAgentExecutor. The raw payload is NEVER logged here.
    /// </summary>
    private async Task<(bool Success, string Message)> StopSqlServiceAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.SqlServiceAgentExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// CreateAdAccount: create a NEW, DISABLED, password-less AD user through this agent. All
    /// validation, the deny-all base-DN containment control, the LDAP create + read-back, and the
    /// structured ResultJson live in AdAgentCreateExecutor, resolved from a per-command DI scope. The
    /// raw payload is NEVER logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> CreateAdAccountAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentCreateExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// BrowseContainers: READ-ONLY one-level OU/container enumeration under a permitted base DN, for the
    /// IC account-definition OU picker. All validation + the allow-list scope + the LDAP read live in
    /// AdAgentBrowseExecutor, resolved from a per-command DI scope. The raw payload is NEVER logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> BrowseContainersAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentBrowseExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// UC041: ReadGroupPolicySettings, READ-ONLY: one Group Policy object's settings, read from its directory object
    /// and its folder on the domain's policies share. The parse, the tenant resolution, the path rule and the bounded
    /// read live in AdAgentGroupPolicyExecutor, resolved from a per-command DI scope. The raw payload is NEVER logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> ReadGroupPolicySettingsAsync(Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentGroupPolicyExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, ct);
    }

    /// <summary>
    /// UC041: CaptureGroupPolicy, READ-ONLY toward the directory and the share: one Group Policy object as found, for
    /// a stored version. The resolution, the path rule, the bounded walk and the hashing live in
    /// AdAgentGroupPolicyExecutor; this shim only gives it the way to hand a file's bytes to IdentityCenter, on the
    /// same channel and key the command was claimed with. Neither the payload nor a file's bytes are logged here.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> CaptureGroupPolicyAsync(HttpClient client, string baseUrl, Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.AdAgentGroupPolicyExecutor>();
        // Paced under IdentityCenter's request limit; "slow down" is waited out and the file sent again (GroupPolicyBlobUploader).
        var uploader = new GroupPolicyBlobUploader(client, baseUrl, commandId);
        return await executor.CaptureAsync(commandId, payloadJson, uploader.UploadAsync, ct);
    }

    /// <summary>
    /// RunScript: one function of a script IdentityCenter stored and handed down, run as this service's own Windows
    /// account. The switch (off until an administrator switches it on, on this job server), every check and the run
    /// live in ScriptRunExecutor, resolved from a per-command DI scope. Nothing is written to a directory: the result
    /// hands the script's changes back. The raw payload (it holds the script) is NEVER logged here. The executor is
    /// told the address the command was claimed from: it takes scripts only over HTTPS or from this same machine.
    /// </summary>
    private async Task<(bool Success, string Message, string? ResultJson)> RunScriptAsync(string baseUrl, Guid commandId, string? payloadJson, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.ScriptRunExecutor>();
        return await executor.ExecuteAsync(commandId, payloadJson, baseUrl, ct);
    }

    /// <summary>Like <see cref="PostAsync"/> but says why: the status code (0 when no answer came back) and up to 300 characters of the response body, or the exception's message. The body is the server's reason, never the command's payload.</summary>
    private async Task<(int Status, string Reason)> PostForStatusAsync(HttpClient client, string url, string jsonBody, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync(url, content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return ((int)resp.StatusCode, Clip(body));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (0, Clip(ex.Message));
        }
    }

    private static string Clip(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : text.Length <= 300 ? text.Trim() : text[..300].Trim() + "…";

    private async Task<bool> PostAsync(HttpClient client, string url, string? jsonBody, CancellationToken ct)
    {
        try
        {
            using var content = jsonBody is null
                ? new StringContent(string.Empty, Encoding.UTF8, "application/json")
                : new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync(url, content, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

/// <summary>When a finished command's outcome is reported again, and how long this job server keeps trying.</summary>
/// <summary>
/// PARKED-OUTCOMES-KEPT-01: the stored form of the outcomes the job server has not reported yet. No key is kept: the
/// report goes with its endpoint's key, looked up again after a restart.
/// </summary>
public static class ParkedOutcomes
{
    public const string Key = "AgentCommands.UnreportedOutcomes";
    /// <summary>Older than this an outcome is not sent: IdentityCenter has failed its command long before.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);

    public sealed record Entry(Guid Id, string CommandType, string Url, string Body, string? BodyWithoutResult,
        bool Success, string Message, int Attempt, DateTime ParkedAtUtc, bool SharedKey = false);

    /// <summary>True when the report address is under this endpoint's address.</summary>
    public static bool BelongsTo(string url, string baseUrl) =>
        url.StartsWith(string.Concat(baseUrl.TrimEnd('/'), "/"), StringComparison.OrdinalIgnoreCase);

    public static string Serialize(IEnumerable<Entry> entries) => JsonSerializer.Serialize(entries.ToList());

    public static IReadOnlyList<Entry> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return Array.Empty<Entry>();
        try { return JsonSerializer.Deserialize<List<Entry>>(stored)?.Where(e => e.Id != Guid.Empty && e.Url.Length > 0).ToList() ?? (IReadOnlyList<Entry>)Array.Empty<Entry>(); }
        catch (JsonException) { return Array.Empty<Entry>(); }
    }
}

public static class CompletionReport
{
    /// <summary>The waits between tries: about five minutes in all, longer than a restart of IdentityCenter's API takes.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays = new[]
    {
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(120)
    };

    /// <summary>
    /// True when nobody answered for IdentityCenter: no response at all (0), or a gateway in front of it saying it
    /// is not there (502, 503, 504). Any other status is IdentityCenter's own answer and is not asked again.
    /// </summary>
    public static bool IsNoAnswer(int status) => status is 0 or 502 or 503 or 504;

    /// <summary>
    /// For an outcome sent AGAIN after a send that got no answer: IdentityCenter's 404 ("Unknown command id") is also
    /// what it says to a second report of a command it has finished, so the earlier send was most likely taken.
    /// </summary>
    public static bool AlreadyTaken(int status) => status == 404;
}
