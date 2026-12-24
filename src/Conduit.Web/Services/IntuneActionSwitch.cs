namespace Conduit.Web.Services;

/// <summary>
/// INTUNE-ACTION-SWITCH-01: whether this job server carries out the Intune device actions IdentityCenter asks for.
/// Off until an administrator switches it on here; never set from IdentityCenter. A credential stored for reading a
/// tenant does not start acting on that tenant's devices because a newer build can: somebody on this job server says
/// so first. Read for every command, so switching it off takes effect at once. The same shape as
/// <see cref="EntraWriteSwitch"/>, whose stored forms are <see cref="ScriptRunSwitch"/>'s.
/// </summary>
public sealed class IntuneActionSwitch
{
    /// <summary>The first switch: ask a device to check in, or to restart.</summary>
    public const string Key = "IntuneActions.Enabled";
    public const string LastChangeKey = "IntuneActions.Enabled.LastChange";

    /// <summary>
    /// The second switch: the actions that cannot be undone or that move a device between policies (retire, wipe,
    /// the Autopilot group tag). Off on its own until an administrator here switches it on, and it does nothing while
    /// the first switch is off.
    /// </summary>
    public const string IrreversibleKey = "IntuneActions.Irreversible.Enabled";
    public const string IrreversibleLastChangeKey = "IntuneActions.Irreversible.Enabled.LastChange";

    private readonly SystemConfigurationService _configuration;
    private readonly OpenAccessState _openAccess;
    private readonly ILogger<IntuneActionSwitch> _logger;

    public IntuneActionSwitch(SystemConfigurationService configuration, OpenAccessState openAccess, ILogger<IntuneActionSwitch> logger)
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
    public async Task<(bool Actions, bool Irreversible)> ReadPositionsAsync()
    {
        try
        {
            if (_openAccess.IsEnabled) return (false, false);
            var actions = ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key));
            return (actions, actions && ScriptRunSwitch.IsOn(await _configuration.GetAsync(IrreversibleKey)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Intune device actions setting could not be read; device actions are treated as switched off.");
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
    public async Task<ScriptRunSwitchState> ReadIrreversibleAsync()
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(IrreversibleKey));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(IrreversibleLastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(Key, enabled ? "true" : "false", "Boolean",
            "Carry out the Intune device actions IdentityCenter asks for, with this job server's Entra credential, when true.");
        await _configuration.SetAsync(LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched Intune device actions on or off on this job server, and when.");
        _logger.LogWarning("Intune device actions from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
        // Switching the first off switches the second off with it, so switching the first back on never brings
        // retire and wipe back without somebody choosing them again.
        if (!enabled && ScriptRunSwitch.IsOn(await _configuration.GetAsync(IrreversibleKey)))
            await SetIrreversibleAsync(false, changedBy);
    }

    public async Task SetIrreversibleAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(IrreversibleKey, enabled ? "true" : "false", "Boolean",
            "Retire and wipe Intune devices, and set an Autopilot group tag, when IdentityCenter asks, when true.");
        await _configuration.SetAsync(IrreversibleLastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched retire and wipe on or off on this job server, and when.");
        _logger.LogWarning("Intune retire and wipe from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
    }
}
