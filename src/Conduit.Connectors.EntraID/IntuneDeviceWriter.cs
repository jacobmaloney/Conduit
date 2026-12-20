using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Sync.Security;
using Microsoft.Graph;
using Microsoft.Graph.DeviceManagement.ManagedDevices.Item.Wipe;
using Microsoft.Graph.DeviceManagement.WindowsAutopilotDeviceIdentities.Item.UpdateDeviceProperties;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// INTUNE-ACTIONS-01: the only code that sends an Intune device action to Graph. The executor in Conduit.Web owns
/// every trust-boundary check (operation allow-list, privileged marker, target check); this class validates ids and
/// the group tag again and makes the call. Each action needs DeviceManagementManagedDevices.PrivilegedOperations.All
/// (sync, restart, retire, wipe) or DeviceManagementServiceConfig.ReadWrite.All (Autopilot group tag).
/// </summary>
public sealed class IntuneDeviceWriter
{
    private static readonly Regex GuidPattern = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant);
    // Letters, digits, space, dot, dash, underscore; 1-64. An Autopilot group tag is matched by dynamic group rules,
    // so nothing that could read as rule syntax is let through.
    private static readonly Regex GroupTagPattern = new(@"^[A-Za-z0-9 ._-]{1,64}$", RegexOptions.CultureInvariant);

    private readonly GraphServiceClient _client;

    private IntuneDeviceWriter(GraphServiceClient client) => _client = client;

    /// <summary>The writer for the Conduit tenant's stored Entra credential, or null when none is stored.</summary>
    public static async Task<IntuneDeviceWriter?> CreateAsync(CredentialProtector protector, Guid tenantId)
    {
        var client = await EntraGraph.TryCreateClientAsync(protector, tenantId);
        return client is null ? null : new IntuneDeviceWriter(client);
    }

    public static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) && GuidPattern.IsMatch(id);
    public static bool IsValidGroupTag(string? tag) => !string.IsNullOrEmpty(tag) && GroupTagPattern.IsMatch(tag);

    /// <summary>What the target check needs to know about a managed device, read live before a destructive action.</summary>
    public sealed record DeviceFacts(string? DeviceName, string? SerialNumber, string? OwnerType);

    public async Task<DeviceFacts?> GetDeviceFactsAsync(string managedDeviceId, CancellationToken ct)
    {
        Require(managedDeviceId);
        var d = await _client.DeviceManagement.ManagedDevices[managedDeviceId].GetAsync(
            r => r.QueryParameters.Select = new[] { "id", "deviceName", "serialNumber", "managedDeviceOwnerType" }, ct);
        return d is null ? null : new DeviceFacts(d.DeviceName, d.SerialNumber, IntuneSource.Enum(d.ManagedDeviceOwnerType));
    }

    public Task SyncAsync(string managedDeviceId, CancellationToken ct)
    {
        Require(managedDeviceId);
        return _client.DeviceManagement.ManagedDevices[managedDeviceId].SyncDevice.PostAsync(cancellationToken: ct);
    }

    public Task RestartAsync(string managedDeviceId, CancellationToken ct)
    {
        Require(managedDeviceId);
        return _client.DeviceManagement.ManagedDevices[managedDeviceId].RebootNow.PostAsync(cancellationToken: ct);
    }

    /// <summary>Removes company data, apps and settings and unenrolls the device; the person's own data stays.</summary>
    public Task RetireAsync(string managedDeviceId, CancellationToken ct)
    {
        Require(managedDeviceId);
        return _client.DeviceManagement.ManagedDevices[managedDeviceId].Retire.PostAsync(cancellationToken: ct);
    }

    /// <summary>Factory reset: everything on the device is erased. Enrollment and user data are not kept.</summary>
    public Task WipeAsync(string managedDeviceId, CancellationToken ct)
    {
        Require(managedDeviceId);
        return _client.DeviceManagement.ManagedDevices[managedDeviceId].Wipe.PostAsync(
            new WipePostRequestBody { KeepEnrollmentData = false, KeepUserData = false }, cancellationToken: ct);
    }

    public Task SetAutopilotGroupTagAsync(string autopilotDeviceId, string groupTag, CancellationToken ct)
    {
        Require(autopilotDeviceId);
        if (!IsValidGroupTag(groupTag)) throw new IntuneActionRejectedException("groupTag is not a valid Autopilot group tag.");
        return _client.DeviceManagement.WindowsAutopilotDeviceIdentities[autopilotDeviceId].UpdateDeviceProperties.PostAsync(
            new UpdateDevicePropertiesPostRequestBody { GroupTag = groupTag }, cancellationToken: ct);
    }

    private static void Require(string id)
    {
        if (!IsValidId(id)) throw new IntuneActionRejectedException("the device id is not a valid id.");
    }
}

/// <summary>
/// The writer's own refusal. Its message is ours and safe to hand back to IdentityCenter; any other exception's text
/// (the Graph SDK's included) is not.
/// </summary>
public sealed class IntuneActionRejectedException : Exception
{
    public IntuneActionRejectedException(string message) : base(message) { }
}
