namespace Conduit.Web.Services;

/// <summary>
/// ENTRA-WRITE-VIA-AGENT-01: whether this job server makes the Microsoft Entra changes IdentityCenter asks for. Off
/// until an administrator switches it on here; never set from IdentityCenter. A credential stored for reading a
/// tenant does not start changing that tenant because a newer build can: somebody on this job server says so first.
/// Kept in the SystemConfiguration table and read for every command, so switching it off takes effect at once.
/// The stored forms (the word "true", and "ISO 8601 UTC|name" for the last change) are <see cref="ScriptRunSwitch"/>'s.
/// </summary>
public sealed class EntraWriteSwitch
{
    public const string Key = "EntraWrites.Enabled";
    public const string LastChangeKey = "EntraWrites.Enabled.LastChange";

    private readonly SystemConfigurationService _configuration;
    private readonly ILogger<EntraWriteSwitch> _logger;

    public EntraWriteSwitch(SystemConfigurationService configuration, ILogger<EntraWriteSwitch> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>False when the setting is absent, is anything but "true", or cannot be read.</summary>
    public async Task<bool> IsEnabledAsync()
    {
        try
        {
            return ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Entra changes setting could not be read; Entra changes are treated as switched off.");
            return false;
        }
    }

    /// <summary>For the page. Throws when the table cannot be read, so the page says so instead of showing a position it did not read.</summary>
    public async Task<ScriptRunSwitchState> ReadAsync()
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(LastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(Key, enabled ? "true" : "false", "Boolean",
            "Make the Microsoft Entra changes IdentityCenter asks for, with this job server's Entra credential, when true.");
        await _configuration.SetAsync(LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched Entra changes on or off on this job server, and when.");
        _logger.LogWarning("Entra changes from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
    }
}
