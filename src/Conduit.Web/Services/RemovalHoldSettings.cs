using Conduit.Sync.Orchestration;

namespace Conduit.Web.Services;

/// <summary>
/// REMOVAL-HOLD-01: the two limits on what one run may take away, for the Configuration page. How many records of a
/// class one run may report gone, and how many of a group's members one run may remove, each as max(5, the percentage
/// of what was there). Stored in the SystemConfiguration table; the sync reads them on every run, so a change applies
/// to the next run. Not set, the records' limit comes from the settings file (Sync:DeleteMaxPercent) and both default
/// to <see cref="RemovalHold.DefaultMaxPercent"/>.
/// </summary>
public sealed class RemovalHoldSettings
{
    private readonly SystemConfigurationService _configuration;
    private readonly IConfiguration _config;
    private readonly ILogger<RemovalHoldSettings> _logger;

    public RemovalHoldSettings(SystemConfigurationService configuration, IConfiguration config, ILogger<RemovalHoldSettings> logger)
    {
        _configuration = configuration;
        _config = config;
        _logger = logger;
    }

    /// <summary>What the next run uses, and who last changed it. Throws when the table cannot be read, so the page says so.</summary>
    public async Task<RemovalHoldSettingsState> ReadAsync()
    {
        var records = RemovalHold.RecordPercent(await _configuration.GetAsync(RemovalHold.StoredRecordPercentKey), _config);
        var members = RemovalHold.MembershipPercent(await _configuration.GetAsync(RemovalHold.StoredMembershipPercentKey));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(RemovalHold.StoredLastChangeKey));
        return new RemovalHoldSettingsState(records, members, by, at);
    }

    /// <summary>Stores both percentages. Each must be a whole number from 1 to 100; otherwise nothing is stored.</summary>
    public async Task SetAsync(int recordPercent, int membershipPercent, string changedBy)
    {
        if (recordPercent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(recordPercent), "A whole number from 1 to 100.");
        if (membershipPercent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(membershipPercent), "A whole number from 1 to 100.");
        await _configuration.SetAsync(RemovalHold.StoredRecordPercentKey, recordPercent.ToString(System.Globalization.CultureInfo.InvariantCulture), "Int",
            "The share of a class's records (percent, at least 5 records) one sync run may report gone before the removal is held.");
        await _configuration.SetAsync(RemovalHold.StoredMembershipPercentKey, membershipPercent.ToString(System.Globalization.CultureInfo.InvariantCulture), "Int",
            "The share of a group's members (percent, at least 5) one sync run may remove before the group's removals are held.");
        await _configuration.SetAsync(RemovalHold.StoredLastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last changed the limits on what one sync run may remove, and when.");
        _logger.LogWarning("The removal limits were set to {Records}% of records and {Members}% of group members by {User}.", recordPercent, membershipPercent, changedBy);
    }
}

/// <summary>The two percentages the next run uses, and who last changed them.</summary>
public sealed record RemovalHoldSettingsState(int RecordPercent, int MembershipPercent, string? ChangedBy, DateTime? ChangedAtUtc);
