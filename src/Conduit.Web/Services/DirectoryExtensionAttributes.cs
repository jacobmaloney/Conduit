using Conduit.Readers.ActiveDirectory;

namespace Conduit.Web.Services;

/// <summary>
/// EXTENSION-NAMED-01: the directory attributes the directory did not ship with that this job server will change when
/// IdentityCenter asks. Empty until an administrator names some here; never set from IdentityCenter. Read for every
/// command, so a change takes effect at once. Unreadable is empty: no extension attribute is changed.
/// </summary>
public sealed class DirectoryExtensionAttributes
{
    public const string Key = "DirectoryWrites.ExtensionAttributes";
    public const string LastChangeKey = "DirectoryWrites.ExtensionAttributes.LastChange";

    private readonly SystemConfigurationService _configuration;
    private readonly ILogger<DirectoryExtensionAttributes> _logger;

    public DirectoryExtensionAttributes(SystemConfigurationService configuration, ILogger<DirectoryExtensionAttributes> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>The named attributes as the executor needs them.</summary>
    public async Task<IReadOnlyList<string>> ReadNamedAsync()
    {
        try { return DirectoryAttributeWriteRule.ParseNamedExtensions(await _configuration.GetAsync(Key)); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The list of extension attributes that may be changed could not be read; none is changed.");
            return Array.Empty<string>();
        }
    }

    /// <summary>For the page. Throws when the table cannot be read, so the page says so.</summary>
    public async Task<(IReadOnlyList<string> Names, string? ChangedBy, DateTime? ChangedAtUtc)> ReadAsync()
    {
        var names = DirectoryAttributeWriteRule.ParseNamedExtensions(await _configuration.GetAsync(Key));
        var (by, at) = ScriptRunSwitch.ParseLastChange(await _configuration.GetAsync(LastChangeKey));
        return (names, by, at);
    }

    /// <summary>Stores the list as typed, keeping only well-formed names. Returns what was stored.</summary>
    public async Task<IReadOnlyList<string>> SetAsync(string? typed, string changedBy)
    {
        var names = DirectoryAttributeWriteRule.ParseNamedExtensions(typed);
        await _configuration.SetAsync(Key, string.Join(",", names), "String",
            "Extension attributes of the directory schema that this job server changes when IdentityCenter asks.");
        await _configuration.SetAsync(LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last changed the list of extension attributes that may be changed on this job server, and when.");
        _logger.LogWarning("The extension attributes this job server changes were set to {Count} name(s) by {User}.", names.Count, changedBy);
        return names;
    }
}
