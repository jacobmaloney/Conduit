using Conduit.DataAccess.Repositories;

namespace Conduit.Web.Services;

/// <summary>Whether portal open access is on, for a service that must refuse while it is (scripts never run then).</summary>
public interface IOpenAccessReading
{
    bool IsEnabled { get; }
}

/// <summary>
/// Singleton runtime view of the <c>Portal.OpenAccess</c> setting. When on, the
/// Blazor portal does not require login — the OpenAccessSignInMiddleware
/// synthesizes an admin principal for every portal request. The SCIM / REST /
/// SQL / ARS API surfaces are unaffected; they still demand <c>scim_</c> tokens.
///
/// Intended use is conference demos and local testing — explicitly documented as
/// such in the toggle UI and via a sidebar badge that's visible whenever the
/// mode is active.
///
/// Cached in-process so [Authorize] checks don't take a DB hit per request.
/// Refresh from DB happens at process start and after any in-process toggle.
/// </summary>
public class OpenAccessState : IOpenAccessReading
{
    private const string ConfigKey = "Portal.OpenAccess";
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OpenAccessState> _logger;
    private bool _enabled;

    public bool IsEnabled => _enabled;

    public OpenAccessState(IServiceScopeFactory scopeFactory, ILogger<OpenAccessState> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Hot-load the current value from the database. Called by the startup hosted
    /// service so the first request after a restart sees the right state.
    /// </summary>
    public async Task InitializeAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<SystemConfigurationRepository>();
            var value = await repository.GetValueAsync(ConfigKey);
            _enabled = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            _logger.LogInformation("OpenAccessState initialized: {Enabled}", _enabled);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OpenAccessState could not read {Key}; defaulting to disabled.", ConfigKey);
            _enabled = false;
        }
    }

    /// <summary>
    /// Persist the new value to the SystemConfiguration table and flip the
    /// in-process cache. Called from the Configuration page toggle and from
    /// the Setup wizard when the operator opts into open-access during install.
    /// MERGE pattern matches SystemConfigurationService.SetAsync exactly so the
    /// row shape stays consistent regardless of who writes it.
    /// </summary>
    public async Task SetAsync(bool enabled)
    {
        var value = enabled ? "true" : "false";
        const string description = "Portal-only open access — no login required when true.";
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<SystemConfigurationRepository>();
        // Open access and scripts from IdentityCenter are never both on: whoever switches open access on, from
        // whichever page, switches scripts off first. If that write fails, open access is not switched on.
        if (enabled && ScriptRunSwitch.IsOn(await repository.GetValueAsync(ScriptRunSwitch.Key)))
        {
            await repository.UpsertAsync(ScriptRunSwitch.Key, "false", "Boolean",
                "Run scripts from IdentityCenter on this job server, as this service's Windows account, when true.");
            await repository.UpsertAsync(ScriptRunSwitch.LastChangeKey, ScriptRunSwitch.FormatLastChange(DateTime.UtcNow, "open access being switched on"), "String",
                "Who last switched scripts on or off on this job server, and when.");
            _logger.LogWarning("Scripts from IdentityCenter switched OFF on this job server because open access is being switched on.");
        }
        await repository.UpsertAsync(ConfigKey, value, "Boolean", description);
        _enabled = enabled;
        _logger.LogWarning("OpenAccessState changed to {Enabled} — portal authentication is now {AuthStatus}.",
            enabled, enabled ? "OFF (open access)" : "ON");
    }
}
