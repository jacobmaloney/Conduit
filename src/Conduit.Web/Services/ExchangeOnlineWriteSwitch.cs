namespace Conduit.Web.Services;

/// <summary>
/// EXCHANGE-ONLINE-WRITE-01: whether this job server makes the Exchange Online mailbox changes IdentityCenter asks
/// for. Off until an administrator switches it on here; never set from IdentityCenter. A credential stored for
/// reading mailboxes does not start changing them because a newer build can: somebody on this job server says so
/// first. Read for every command, so switching it off takes effect at once. The same shape as
/// <see cref="IntuneActionSwitch"/>, whose stored forms are <see cref="ScriptRunSwitch"/>'s.
/// </summary>
public sealed class ExchangeOnlineWriteSwitch
{
    /// <summary>The first switch: a mailbox's e-mail addresses, whether it shows in address lists, and its forwarding.</summary>
    public const string Key = "ExchangeOnlineWrites.Enabled";
    public const string LastChangeKey = "ExchangeOnlineWrites.Enabled.LastChange";

    /// <summary>
    /// The second switch: who may use a mailbox (full access, send as, send on behalf). Granting one hands a person
    /// somebody else's mail, so it is off on its own until an administrator here switches it on, and it does nothing
    /// while the first switch is off.
    /// </summary>
    public const string AccessKey = "ExchangeOnlineWrites.Access.Enabled";
    public const string AccessLastChangeKey = "ExchangeOnlineWrites.Access.Enabled.LastChange";

    private readonly SystemConfigurationService _configuration;
    private readonly OpenAccessState _openAccess;
    private readonly ILogger<ExchangeOnlineWriteSwitch> _logger;

    public ExchangeOnlineWriteSwitch(SystemConfigurationService configuration, OpenAccessState openAccess, ILogger<ExchangeOnlineWriteSwitch> logger)
    {
        _configuration = configuration;
        _openAccess = openAccess;
        _logger = logger;
    }

    /// <summary>
    /// Both positions as the executor needs them. Each is false when its setting is absent, is anything but "true",
    /// or cannot be read; both are false while portal sign-in is off (open access), and the second is false while the
    /// first is.
    /// </summary>
    public async Task<(bool Changes, bool Access)> ReadPositionsAsync()
    {
        try
        {
            if (_openAccess.IsEnabled) return (false, false);
            var changes = ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key));
            return (changes, changes && ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccessKey)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Exchange Online changes setting could not be read; mailbox changes are treated as switched off.");
            return (false, false);
        }
    }

    /// <summary>For the page. Throws when the table cannot be read, so the page says so instead of showing a position it did not read.</summary>
    public async Task<ScriptRunSwitchState> ReadAsync()
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(LastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    /// <summary>For the page: the second switch's own stored position.</summary>
    public async Task<ScriptRunSwitchState> ReadAccessAsync()
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccessKey));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(AccessLastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetAsync(bool enabled, string changedBy)
    {
        // The second switch goes off BEFORE the first moves: there is no moment at which the first is on beside a
        // stored "on" for the second that nobody chose this time.
        if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccessKey)))
            await SetAccessAsync(false, changedBy);
        await _configuration.SetAsync(Key, enabled ? "true" : "false", "Boolean",
            "Make the Exchange Online mailbox changes IdentityCenter asks for, with this job server's Exchange Online credential, when true.");
        await _configuration.SetAsync(LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched Exchange Online mailbox changes on or off on this job server, and when.");
        _logger.LogWarning("Exchange Online mailbox changes from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
        // Switching the first off switches the second off with it, so switching the first back on never brings
        // mailbox access changes back without somebody choosing them again.

    }

    public async Task SetAccessAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(AccessKey, enabled ? "true" : "false", "Boolean",
            "Grant and remove full access, send as and send on behalf on Exchange Online mailboxes when IdentityCenter asks, when true.");
        await _configuration.SetAsync(AccessLastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched Exchange Online mailbox access changes on or off on this job server, and when.");
        _logger.LogWarning("Exchange Online mailbox access changes from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
    }
}
