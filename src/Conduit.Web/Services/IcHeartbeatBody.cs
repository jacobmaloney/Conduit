using System.Text.Json;
using Conduit.Core.Models;

namespace Conduit.Web.Services;

/// <summary>
/// The body of POST api/agent/heartbeat (ZERO-TOUCH-01): besides version and capabilities, what this installation
/// calls itself and the connected systems it serves, so IdentityCenter can give a valid key its registration back
/// (UC038-D04) and turn each connected system into a connection before anything has synced (UC038-D02). Credentials
/// never travel: a connected system is announced by name, kind and domain hint only.
/// </summary>
public static class IcHeartbeatBody
{
    /// <summary>Tenant.SystemType values that are IdentityCenter itself (its sinks), never announced as connections.</summary>
    private static readonly string[] IdentityCenterKinds = { "IdentityCenter", "CertificationCenter" };

    public sealed record ConnectedSystem(string Name, string? SystemType, string? Domain);

    /// <summary>The active connected systems worth announcing: every one that is not an IdentityCenter sink.</summary>
    public static IReadOnlyList<ConnectedSystem> Announceable(IEnumerable<Tenant> tenants) =>
        tenants.Where(t => t.IsActive && !string.IsNullOrWhiteSpace(t.Name)
                           && !IdentityCenterKinds.Contains(t.SystemType, StringComparer.OrdinalIgnoreCase))
               .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
               .Select(t => new ConnectedSystem(t.Name.Trim(), t.SystemType, string.IsNullOrWhiteSpace(t.Domain) ? null : t.Domain.Trim()))
               .ToList();

    /// <summary>The capability a job server announces only while an administrator has scripts switched on there.</summary>
    public const string ScriptsCapability = "Scripts";

    /// <summary>
    /// The announced capabilities: the configured (or default) ones, with <see cref="ScriptsCapability"/> present exactly
    /// when the scripts switch is on. A "Scripts" entry in configuration is dropped, so the switch is the only way to announce it.
    /// </summary>
    public static IReadOnlyList<string> Capabilities(IEnumerable<string> configured, bool scriptsSwitchedOn)
    {
        var list = configured.Where(c => !string.Equals(c, ScriptsCapability, StringComparison.OrdinalIgnoreCase)).ToList();
        if (scriptsSwitchedOn) list.Add(ScriptsCapability);
        return list;
    }

    /// <param name="scriptKey">
    /// The public half of this job server's script key, sent only while scripts are announced, so IdentityCenter can
    /// seal a step's account password for this job server alone. Null otherwise: the body then carries no key.
    /// </param>
    public static string Build(string version, IReadOnlyList<string> capabilities, string name, string machineName, IReadOnlyList<ConnectedSystem> connectedSystems,
        ScriptRunKeyAnnouncement? scriptKey = null) =>
        JsonSerializer.Serialize(new
        {
            version,
            capabilities,
            name,
            machineName,
            // ANNOUNCE-SOURCE-NAME-01: a system is announced under the name its objects arrive under (the sink's source
            // name), so IdentityCenter keeps one connection for it. Announced as typed, "Exchange Online" made a second,
            // empty connection beside "Exchange-Online", the one that holds the objects.
            connectedSystems = connectedSystems.Select(s => new { name = Conduit.Sync.Security.IdentityCenterSourceName.Sanitize(s.Name), systemType = s.SystemType, domain = s.Domain }).ToArray(),
            scriptKey = scriptKey is null ? null : new { id = scriptKey.Id, spki = scriptKey.Spki },
        });

    /// <summary>The reason IdentityCenter refused a heartbeat with, from its JSON body; the bare status when there is none.</summary>
    public static string DescribeRefusal(int status, string? body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                    return $"HTTP {status}: {error.GetString()}";
            }
            catch (JsonException) { /* not JSON: the status alone */ }
        }
        return $"HTTP {status}";
    }
}
