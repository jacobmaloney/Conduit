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

    /// <summary>
    /// The second switch: the changes that can hand someone control of an app or of what it may do (app owners,
    /// client secrets, consents), and who an account reports to (a manager can be an approver, and can be sent a new
    /// starter's first sign-in pass). Off on its own until an administrator here switches it on, and it does nothing
    /// while the first switch is off. Kept apart because the everyday changes are a helpdesk's and these are not.
    /// </summary>
    public const string PrivilegedKey = "EntraWrites.Privileged.Enabled";
    public const string PrivilegedLastChangeKey = "EntraWrites.Privileged.Enabled.LastChange";

    /// <summary>
    /// The third switch: removing an account. Off on its own until an administrator here switches it on, and it does
    /// nothing while the first switch is off. Kept apart because taking an account away is not an everyday change.
    /// </summary>
    public const string AccountsKey = "EntraWrites.Accounts.Enabled";
    public const string AccountsLastChangeKey = "EntraWrites.Accounts.Enabled.LastChange";

    /// <summary>
    /// One more choice that does nothing while the first switch is off: its stored key, what the setting's row says,
    /// what the log calls it, and the audit actions for on and off. A new one is one entry in <see cref="Dependents"/>.
    /// </summary>
    public sealed record Dependent(string Key, string Description, string Subject, string AuditOn, string AuditOff)
    {
        public string LastChangeKey => string.Concat(Key, ".LastChange");
    }

    /// <summary>
    /// ENTRA-USER-PASSWORD-01: resetting an account's password. The job server makes the new password itself and
    /// returns it sealed to the browser of whoever asked; it is kept nowhere. Apart from the others because a reset
    /// password is a way into the account.
    /// </summary>
    public static readonly Dependent Passwords = new("EntraWrites.Passwords.Enabled",
        "Reset an account's password in Microsoft Entra when IdentityCenter asks, when true.",
        "Entra password resets", "EntraPasswordResetSwitchedOn", "EntraPasswordResetSwitchedOff");

    /// <summary>ENTRA-USER-CREATE-01: making a new account. It is made switched off, in a domain the organisation has verified.</summary>
    public static readonly Dependent Create = new("EntraWrites.Create.Enabled",
        "Create an account in Microsoft Entra when IdentityCenter asks, when true.",
        "Entra account creation", "EntraAccountCreationSwitchedOn", "EntraAccountCreationSwitchedOff");

    /// <summary>ENTRA-GROUP-DELETE-01: deleting a group. Only an empty one with no mail address, never one that can hold admin roles.</summary>
    public static readonly Dependent GroupRemoval = new("EntraWrites.GroupRemoval.Enabled",
        "Delete an empty group in Microsoft Entra when IdentityCenter asks, when true.",
        "Entra group removal", "EntraGroupRemovalSwitchedOn", "EntraGroupRemovalSwitchedOff");

    /// <summary>The choices added after the first three, each off until chosen and switched off with the first.</summary>
    /// <summary>ENTRA-DEVICE-DELETE-01: deleting a device's record. Only one already switched off, never an administrator's.</summary>
    public static readonly Dependent DeviceRemoval = new("EntraWrites.DeviceRemoval.Enabled",
        "Delete a switched-off device's record in Microsoft Entra when IdentityCenter asks, when true.",
        "Entra device removal", "EntraDeviceRemovalSwitchedOn", "EntraDeviceRemovalSwitchedOff");

    /// <summary>
    /// M365-LICENCE-IN-RUN-01: giving an account a licence of a product the organisation holds. Apart from the
    /// others because a licence is paid for, and because it is what gives an account its mailbox and its apps.
    /// </summary>
    public static readonly Dependent Licences = new("EntraWrites.Licences.Enabled",
        "Assign a licence to an account in Microsoft Entra when IdentityCenter asks, when true.",
        "Entra licence assignment", "EntraLicenceAssignmentSwitchedOn", "EntraLicenceAssignmentSwitchedOff");

    /// <summary>
    /// ENTRA-FIRST-SIGN-IN-01: giving an account this product made its first password and switching it on, in one
    /// change. Apart from the others because whoever was sent the first sign-in asks for it, not an administrator.
    /// </summary>
    public static readonly Dependent FirstSignIn = new("EntraWrites.FirstSignIn.Enabled",
        "Give a new account its first password and switch it on in Microsoft Entra when IdentityCenter asks, when true.",
        "Entra first sign-ins", "EntraFirstSignInSwitchedOn", "EntraFirstSignInSwitchedOff");

    public static readonly IReadOnlyList<Dependent> Dependents = new[] { Passwords, Create, GroupRemoval, DeviceRemoval, Licences, FirstSignIn };

    /// <summary>True only when the first switch and this one are both on. False when either cannot be read, and while portal sign-in is off.</summary>
    public async Task<bool> IsOnAsync(Dependent choice)
    {
        try
        {
            if (_openAccess.IsEnabled) return false;
            return ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key))
                && ScriptRunSwitch.IsOn(await _configuration.GetAsync(choice.Key));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The setting for {Subject} could not be read; it is treated as switched off.", choice.Subject);
            return false;
        }
    }

    /// <summary>For the page: this choice's own stored position.</summary>
    public async Task<ScriptRunSwitchState> ReadAsync(Dependent choice)
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(choice.Key));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(choice.LastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetAsync(Dependent choice, bool enabled, string changedBy)
    {
        await _configuration.SetAsync(choice.Key, enabled ? "true" : "false", "Boolean", choice.Description);
        await _configuration.SetAsync(choice.LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            string.Concat("Who last switched ", choice.Subject, " on or off on this job server, and when."));
        _logger.LogWarning("{Subject} from IdentityCenter switched {Position} on this job server by {User}.", choice.Subject, enabled ? "ON" : "OFF", changedBy);
    }

    private readonly SystemConfigurationService _configuration;
    private readonly OpenAccessState _openAccess;
    private readonly ILogger<EntraWriteSwitch> _logger;

    public EntraWriteSwitch(SystemConfigurationService configuration, OpenAccessState openAccess, ILogger<EntraWriteSwitch> logger)
    {
        _configuration = configuration;
        _openAccess = openAccess;
        _logger = logger;
    }

    /// <summary>
    /// False when the setting is absent, is anything but "true", or cannot be read. False also while portal sign-in
    /// is off (open access): then whoever reaches this job server is an administrator, and nobody chose that.
    /// </summary>
    public async Task<bool> IsEnabledAsync()
    {
        try
        {
            if (_openAccess.IsEnabled) return false;
            return ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Entra changes setting could not be read; Entra changes are treated as switched off.");
            return false;
        }
    }

    /// <summary>True only when both switches are on. False when either cannot be read.</summary>
    public async Task<bool> IsPrivilegedEnabledAsync()
    {
        try
        {
            if (_openAccess.IsEnabled) return false;
            return ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key))
                && ScriptRunSwitch.IsOn(await _configuration.GetAsync(PrivilegedKey));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The privileged Entra changes setting could not be read; those changes are treated as switched off.");
            return false;
        }
    }

    /// <summary>True only when the first and the third switch are both on. False when either cannot be read.</summary>
    public async Task<bool> IsAccountsEnabledAsync()
    {
        try
        {
            if (_openAccess.IsEnabled) return false;
            return ScriptRunSwitch.IsOn(await _configuration.GetAsync(Key))
                && ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Entra account removal setting could not be read; removing accounts is treated as switched off.");
            return false;
        }
    }

    /// <summary>For the page: the third switch's own stored position.</summary>
    public async Task<ScriptRunSwitchState> ReadAccountsAsync()
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(AccountsLastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetAccountsAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(AccountsKey, enabled ? "true" : "false", "Boolean",
            "Delete an account in Microsoft Entra when IdentityCenter asks, when true.");
        await _configuration.SetAsync(AccountsLastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched Entra account removal on or off on this job server, and when.");
        _logger.LogWarning("Entra account removal from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
    }

    /// <summary>For the page: the second switch's own stored position.</summary>
    public async Task<ScriptRunSwitchState> ReadPrivilegedAsync()
    {
        var enabled = ScriptRunSwitch.IsOn(await _configuration.GetAsync(PrivilegedKey));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(PrivilegedLastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetPrivilegedAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(PrivilegedKey, enabled ? "true" : "false", "Boolean",
            "Change app owners, client secrets and consents in Microsoft Entra when IdentityCenter asks, when true.");
        await _configuration.SetAsync(PrivilegedLastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched privileged Entra changes on or off on this job server, and when.");
        _logger.LogWarning("Privileged Entra changes from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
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
        // Either way the two dependent switches end up off, and they are written first: switching the first off
        // takes them with it, and switching it on never brings them back without somebody choosing them again. Done
        // before the first is written so a failure part-way leaves nothing stored on that was not chosen.
        foreach (var choice in Dependents)
            if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(choice.Key)))
                await SetAsync(choice, false, changedBy);
        if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(AccountsKey)))
            await SetAccountsAsync(false, changedBy);
        if (ScriptRunSwitch.IsOn(await _configuration.GetAsync(PrivilegedKey)))
            await SetPrivilegedAsync(false, changedBy);
        await _configuration.SetAsync(Key, enabled ? "true" : "false", "Boolean",
            "Make the Microsoft Entra changes IdentityCenter asks for, with this job server's Entra credential, when true.");
        await _configuration.SetAsync(LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched Entra changes on or off on this job server, and when.");
        _logger.LogWarning("Entra changes from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
    }
}
