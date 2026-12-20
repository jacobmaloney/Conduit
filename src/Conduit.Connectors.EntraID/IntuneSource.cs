using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using static Conduit.Connectors.EntraID.GraphRead;

namespace Conduit.Connectors.EntraID;

/// <summary>
/// INTUNE-READ-01: Microsoft Intune, read through the same Graph app registration as the rest of this connector.
/// One class per Intune area, each one Graph collection:
/// <list type="bullet">
/// <item><c>manageddevice</c>: every enrolled device with its primary user, ownership, compliance, encryption, last
///   check-in and hardware; <c>azureADDeviceId</c> joins it to the Entra <c>device</c>, <c>userId</c> to the person.</item>
/// <item><c>detectedapp</c>: software found on managed devices, with the ids of the devices that have it.</item>
/// <item><c>compliancepolicy</c> and <c>configurationprofile</c>: each policy with its per-device outcome counts.</item>
/// <item><c>intuneapp</c>: apps Intune deploys, with who they are assigned to and how.</item>
/// <item><c>autopilotdevice</c>: hardware registered for Autopilot, enrolled or not.</item>
/// <item><c>intuneroleassignment</c>: who holds which Intune admin role, and over what.</item>
/// </list>
/// A refused permission skips that class with a warning naming the scope; it never fails the other classes.
/// Never read: BitLocker recovery keys, local administrator passwords, Autopilot product keys. They are credentials,
/// and an inventory has no use for them.
/// </summary>
internal sealed class IntuneSource
{
    public const string ManagedDevice = "manageddevice";
    public const string DetectedApp = "detectedapp";
    public const string CompliancePolicy = "compliancepolicy";
    public const string ConfigurationProfile = "configurationprofile";
    public const string App = "intuneapp";
    public const string AutopilotDevice = "autopilotdevice";
    public const string RoleAssignment = "intuneroleassignment";

    public static readonly IReadOnlyList<string> Classes = new[]
    {
        ManagedDevice, DetectedApp, CompliancePolicy, ConfigurationProfile, App, AutopilotDevice, RoleAssignment
    };

    // The Graph application permission each class needs, as the warning and the blueprint notes name it.
    public const string DevicesScope = "DeviceManagementManagedDevices.Read.All";
    public const string ConfigurationScope = "DeviceManagementConfiguration.Read.All";
    public const string AppsScope = "DeviceManagementApps.Read.All";
    public const string ServiceConfigScope = "DeviceManagementServiceConfig.Read.All";
    public const string RbacScope = "DeviceManagementRBAC.Read.All";

    // Kept to what governance uses. Not selected: IMEI, MEID, phone number, Wi-Fi and Ethernet MAC addresses.
    private static readonly string[] ManagedDeviceSelect =
    {
        "id", "deviceName", "userId", "userPrincipalName", "userDisplayName", "emailAddress",
        "operatingSystem", "osVersion", "complianceState", "managementAgent", "managedDeviceOwnerType",
        "enrolledDateTime", "lastSyncDateTime", "serialNumber", "manufacturer", "model",
        "isEncrypted", "jailBroken", "azureADDeviceId", "azureADRegistered", "deviceEnrollmentType",
        "deviceRegistrationState", "isSupervised", "totalStorageSpaceInBytes", "freeStorageSpaceInBytes",
        "complianceGracePeriodExpirationDateTime"
    };

    private readonly GraphServiceClient _client;
    private readonly ILogger _logger;

    public IntuneSource(GraphServiceClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    public static bool Handles(string objectClass) =>
        Classes.Contains(objectClass, StringComparer.OrdinalIgnoreCase);

    public IAsyncEnumerable<ConnectorObject> ReadAsync(string objectClass, CancellationToken ct) =>
        objectClass.ToLowerInvariant() switch
        {
            ManagedDevice => ReadManagedDevicesAsync(ct),
            DetectedApp => ReadDetectedAppsAsync(ct),
            CompliancePolicy => ReadCompliancePoliciesAsync(ct),
            ConfigurationProfile => ReadConfigurationProfilesAsync(ct),
            App => ReadAppsAsync(ct),
            AutopilotDevice => ReadAutopilotDevicesAsync(ct),
            RoleAssignment => ReadRoleAssignmentsAsync(ct),
            _ => throw new ArgumentOutOfRangeException(nameof(objectClass), objectClass, "Not an Intune class.")
        };

    // ─── managed devices ──────────────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadManagedDevicesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ManagedDeviceCollectionResponse? page = null;
        if (!await TryAsync(_logger, ManagedDevice, "deviceManagement/managedDevices", DevicesScope,
                () => _client.DeviceManagement.ManagedDevices.GetAsync(r =>
                {
                    r.QueryParameters.Select = ManagedDeviceSelect;
                    r.QueryParameters.Top = 999;
                }, ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var d in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                var o = BuildManagedDevice(d);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceManagement.ManagedDevices.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? BuildManagedDevice(Microsoft.Graph.Models.ManagedDevice d)
    {
        if (string.IsNullOrEmpty(d.Id)) return null;
        var a = Attrs(ManagedDevice, d.Id);
        Set(a, "displayName", d.DeviceName);
        Set(a, "deviceName", d.DeviceName);
        Set(a, "userId", d.UserId);
        Set(a, "userPrincipalName", d.UserPrincipalName);
        Set(a, "userDisplayName", d.UserDisplayName);
        Set(a, "emailAddress", d.EmailAddress);
        Set(a, "operatingSystem", d.OperatingSystem);
        Set(a, "osVersion", d.OsVersion);
        Set(a, "complianceState", Enum(d.ComplianceState));
        Set(a, "managementAgent", Enum(d.ManagementAgent));
        Set(a, "ownerType", Enum(d.ManagedDeviceOwnerType));     // company or personal
        Set(a, "enrolledDateTime", Utc(d.EnrolledDateTime));
        Set(a, "lastSyncDateTime", Utc(d.LastSyncDateTime));
        Set(a, "serialNumber", d.SerialNumber);
        Set(a, "manufacturer", d.Manufacturer);
        Set(a, "model", d.Model);
        Set(a, "isEncrypted", d.IsEncrypted);
        Set(a, "jailBroken", d.JailBroken);
        Set(a, "azureADDeviceId", d.AzureADDeviceId);           // = the Entra device's deviceId
        Set(a, "azureADRegistered", d.AzureADRegistered);
        Set(a, "enrollmentType", Enum(d.DeviceEnrollmentType));
        Set(a, "registrationState", Enum(d.DeviceRegistrationState));
        Set(a, "isSupervised", d.IsSupervised);
        Set(a, "totalStorageBytes", d.TotalStorageSpaceInBytes?.ToString(CultureInfo.InvariantCulture));
        Set(a, "freeStorageBytes", d.FreeStorageSpaceInBytes?.ToString(CultureInfo.InvariantCulture));
        Set(a, "complianceGracePeriodEnds", Utc(d.ComplianceGracePeriodExpirationDateTime));
        return Obj(ManagedDevice, d.Id, a);
    }

    // ─── software found on devices ────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadDetectedAppsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        DetectedAppCollectionResponse? page = null;
        if (!await TryAsync(_logger, DetectedApp, "deviceManagement/detectedApps", DevicesScope,
                () => _client.DeviceManagement.DetectedApps.GetAsync(r => r.QueryParameters.Top = 999, ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var app in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(app.Id)) continue;
                var deviceIds = await ReadDetectedAppDeviceIdsAsync(app.Id, ct);
                var o = BuildDetectedApp(app, deviceIds);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceManagement.DetectedApps.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    private async Task<List<string>?> ReadDetectedAppDeviceIdsAsync(string appId, CancellationToken ct)
    {
        ManagedDeviceCollectionResponse? page = null;
        if (!await TryAsync(_logger, DetectedApp, $"detectedApps/{appId}/managedDevices", DevicesScope,
                () => _client.DeviceManagement.DetectedApps[appId].ManagedDevices.GetAsync(
                    r => r.QueryParameters.Select = new[] { "id" }, ct),
                x => page = x))
            return null;

        var ids = new List<string>();
        while (page?.Value != null)
        {
            ids.AddRange(page.Value.Select(d => d.Id).Where(id => !string.IsNullOrEmpty(id))!);
            if (string.IsNullOrEmpty(page.OdataNextLink)) break;
            page = await _client.DeviceManagement.ManagedDevices.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
        return ids;
    }

    internal static ConnectorObject? BuildDetectedApp(Microsoft.Graph.Models.DetectedApp app, IReadOnlyList<string>? deviceIds)
    {
        if (string.IsNullOrEmpty(app.Id)) return null;
        var a = Attrs(DetectedApp, app.Id);
        var name = string.IsNullOrEmpty(app.Version) ? app.DisplayName : $"{app.DisplayName} {app.Version}";
        Set(a, "displayName", name);
        Set(a, "appName", app.DisplayName);
        Set(a, "version", app.Version);
        Set(a, "publisher", app.Publisher);
        Set(a, "platform", Enum(app.Platform));
        Set(a, "sizeInBytes", app.SizeInByte?.ToString(CultureInfo.InvariantCulture));
        Set(a, "deviceCount", app.DeviceCount?.ToString(CultureInfo.InvariantCulture));
        // The devices that have it, so installs can be counted per person and against licenses owned.
        if (deviceIds is { Count: > 0 }) a["managedDeviceIds"] = string.Join(";", deviceIds);
        return Obj(DetectedApp, app.Id, a);
    }

    // ─── compliance policies and configuration profiles ───────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadCompliancePoliciesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        DeviceCompliancePolicyCollectionResponse? page = null;
        if (!await TryAsync(_logger, CompliancePolicy, "deviceManagement/deviceCompliancePolicies", ConfigurationScope,
                () => _client.DeviceManagement.DeviceCompliancePolicies.GetAsync(cancellationToken: ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var p in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(p.Id)) continue;
                DeviceComplianceDeviceOverview? overview = null;
                await TryAsync(_logger, CompliancePolicy, $"deviceCompliancePolicies/{p.Id}/deviceStatusOverview", ConfigurationScope,
                    () => _client.DeviceManagement.DeviceCompliancePolicies[p.Id].DeviceStatusOverview.GetAsync(cancellationToken: ct),
                    x => overview = x);
                var o = BuildPolicy(CompliancePolicy, p.Id, p.DisplayName, p.Description, p.OdataType, p.Version,
                    p.CreatedDateTime, p.LastModifiedDateTime,
                    overview is null ? null : new StatusCounts(overview.SuccessCount, overview.FailedCount, overview.ErrorCount,
                        overview.PendingCount, overview.NotApplicableCount));
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceManagement.DeviceCompliancePolicies.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    private async IAsyncEnumerable<ConnectorObject> ReadConfigurationProfilesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        DeviceConfigurationCollectionResponse? page = null;
        if (!await TryAsync(_logger, ConfigurationProfile, "deviceManagement/deviceConfigurations", ConfigurationScope,
                () => _client.DeviceManagement.DeviceConfigurations.GetAsync(cancellationToken: ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var p in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(p.Id)) continue;
                DeviceConfigurationDeviceOverview? overview = null;
                await TryAsync(_logger, ConfigurationProfile, $"deviceConfigurations/{p.Id}/deviceStatusOverview", ConfigurationScope,
                    () => _client.DeviceManagement.DeviceConfigurations[p.Id].DeviceStatusOverview.GetAsync(cancellationToken: ct),
                    x => overview = x);
                var o = BuildPolicy(ConfigurationProfile, p.Id, p.DisplayName, p.Description, p.OdataType, p.Version,
                    p.CreatedDateTime, p.LastModifiedDateTime,
                    overview is null ? null : new StatusCounts(overview.SuccessCount, overview.FailedCount, overview.ErrorCount,
                        overview.PendingCount, overview.NotApplicableCount));
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceManagement.DeviceConfigurations.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal readonly record struct StatusCounts(int? Succeeded, int? Failed, int? Error, int? Pending, int? NotApplicable);

    internal static ConnectorObject? BuildPolicy(
        string objectClass, string? id, string? displayName, string? description, string? odataType, int? version,
        DateTimeOffset? created, DateTimeOffset? modified, StatusCounts? counts)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var a = Attrs(objectClass, id);
        Set(a, "displayName", displayName);
        Set(a, "description", description);
        Set(a, "platform", PlatformOf(odataType));
        Set(a, "policyType", odataType?.TrimStart('#').Replace("microsoft.graph.", string.Empty, StringComparison.Ordinal));
        Set(a, "version", version?.ToString(CultureInfo.InvariantCulture));
        Set(a, "createdDateTime", Utc(created));
        Set(a, "lastModifiedDateTime", Utc(modified));
        if (counts is { } c)
        {
            Set(a, "devicesSucceeded", Count(c.Succeeded));
            Set(a, "devicesFailed", Count(c.Failed));
            Set(a, "devicesWithError", Count(c.Error));
            Set(a, "devicesPending", Count(c.Pending));
            Set(a, "devicesNotApplicable", Count(c.NotApplicable));
        }
        return Obj(objectClass, id, a);
    }

    /// <summary>The platform a policy targets, read from its Graph type (windows10CompliancePolicy, iosGeneralDeviceConfiguration, ...).</summary>
    internal static string? PlatformOf(string? odataType)
    {
        if (string.IsNullOrEmpty(odataType)) return null;
        var t = odataType.TrimStart('#').Replace("microsoft.graph.", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (t.StartsWith("windows", StringComparison.Ordinal)) return "Windows";
        if (t.StartsWith("ios", StringComparison.Ordinal)) return "iOS";
        if (t.StartsWith("macos", StringComparison.Ordinal)) return "macOS";
        if (t.StartsWith("android", StringComparison.Ordinal)) return "Android";
        return null;
    }

    // ─── apps Intune deploys ──────────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadAppsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        MobileAppCollectionResponse? page = null;
        if (!await TryAsync(_logger, App, "deviceAppManagement/mobileApps", AppsScope,
                () => _client.DeviceAppManagement.MobileApps.GetAsync(r => r.QueryParameters.Expand = new[] { "assignments" }, ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var app in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                var o = BuildApp(app);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceAppManagement.MobileApps.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? BuildApp(MobileApp app)
    {
        if (string.IsNullOrEmpty(app.Id)) return null;
        var a = Attrs(App, app.Id);
        Set(a, "displayName", app.DisplayName);
        Set(a, "publisher", app.Publisher);
        Set(a, "description", app.Description);
        Set(a, "appType", app.OdataType?.TrimStart('#').Replace("microsoft.graph.", string.Empty, StringComparison.Ordinal));
        Set(a, "publishingState", Enum(app.PublishingState));
        Set(a, "isFeatured", app.IsFeatured);
        Set(a, "createdDateTime", Utc(app.CreatedDateTime));
        Set(a, "lastModifiedDateTime", Utc(app.LastModifiedDateTime));

        // Each assignment as "intent:target": required:group:{id}, available:allLicensedUsers, uninstall:allDevices ...
        var assignments = (app.Assignments ?? new List<MobileAppAssignment>())
            .Select(x => $"{Enum(x.Intent) ?? "unknown"}:{TargetOf(x.Target)}")
            .ToList();
        a["assignmentCount"] = assignments.Count.ToString(CultureInfo.InvariantCulture);
        if (assignments.Count > 0) a["assignments"] = string.Join(";", assignments);
        var groups = (app.Assignments ?? new List<MobileAppAssignment>())
            // An exclusion target derives from the group target: test for it first, or an excluded group reads as assigned.
            .Select(x => x.Target is ExclusionGroupAssignmentTarget ? null : (x.Target as GroupAssignmentTarget)?.GroupId)
            .Where(g => !string.IsNullOrEmpty(g)).Distinct().ToList();
        if (groups.Count > 0) a["assignedGroupIds"] = string.Join(";", groups);
        return Obj(App, app.Id, a);
    }

    internal static string TargetOf(DeviceAndAppManagementAssignmentTarget? target) => target switch
    {
        // Exclusion first: it derives from the group target.
        ExclusionGroupAssignmentTarget ex => $"excludeGroup:{ex.GroupId}",
        GroupAssignmentTarget g => $"group:{g.GroupId}",
        AllLicensedUsersAssignmentTarget => "allLicensedUsers",
        AllDevicesAssignmentTarget => "allDevices",
        null => "unknown",
        _ => target.OdataType?.TrimStart('#').Replace("microsoft.graph.", string.Empty, StringComparison.Ordinal) ?? "unknown"
    };

    // ─── Autopilot ────────────────────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadAutopilotDevicesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        WindowsAutopilotDeviceIdentityCollectionResponse? page = null;
        if (!await TryAsync(_logger, AutopilotDevice, "deviceManagement/windowsAutopilotDeviceIdentities", ServiceConfigScope,
                () => _client.DeviceManagement.WindowsAutopilotDeviceIdentities.GetAsync(cancellationToken: ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var d in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                var o = BuildAutopilotDevice(d);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceManagement.WindowsAutopilotDeviceIdentities.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? BuildAutopilotDevice(WindowsAutopilotDeviceIdentity d)
    {
        if (string.IsNullOrEmpty(d.Id)) return null;
        var a = Attrs(AutopilotDevice, d.Id);
        Set(a, "displayName", d.SerialNumber ?? d.Id);
        Set(a, "serialNumber", d.SerialNumber);
        Set(a, "manufacturer", d.Manufacturer);
        Set(a, "model", d.Model);
        Set(a, "groupTag", d.GroupTag);
        Set(a, "purchaseOrder", d.PurchaseOrderIdentifier);
        Set(a, "enrollmentState", Enum(d.EnrollmentState));
        Set(a, "lastContactedDateTime", Utc(d.LastContactedDateTime));
        // d.ProductKey is deliberately never read.
        return Obj(AutopilotDevice, d.Id, a);
    }

    // ─── Intune admin roles ───────────────────────────────────────────────

    private async IAsyncEnumerable<ConnectorObject> ReadRoleAssignmentsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        DeviceAndAppManagementRoleAssignmentCollectionResponse? page = null;
        if (!await TryAsync(_logger, RoleAssignment, "deviceManagement/roleAssignments", RbacScope,
                () => _client.DeviceManagement.RoleAssignments.GetAsync(r => r.QueryParameters.Expand = new[] { "roleDefinition" }, ct),
                x => page = x))
            yield break;

        while (page?.Value != null)
        {
            foreach (var r in page.Value)
            {
                ct.ThrowIfCancellationRequested();
                var o = BuildRoleAssignment(r);
                if (o != null) yield return o;
            }
            if (string.IsNullOrEmpty(page.OdataNextLink)) yield break;
            page = await _client.DeviceManagement.RoleAssignments.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
    }

    internal static ConnectorObject? BuildRoleAssignment(DeviceAndAppManagementRoleAssignment r)
    {
        if (string.IsNullOrEmpty(r.Id)) return null;
        var a = Attrs(RoleAssignment, r.Id);
        var role = r.RoleDefinition?.DisplayName;
        Set(a, "displayName", string.IsNullOrEmpty(role) ? r.DisplayName : $"{role}: {r.DisplayName}");
        Set(a, "assignmentName", r.DisplayName);
        Set(a, "description", r.Description);
        Set(a, "roleName", role);
        Set(a, "roleIsBuiltIn", r.RoleDefinition?.IsBuiltIn);
        // Members are Entra GROUP ids: everyone in those groups holds the role.
        if (r.Members is { Count: > 0 }) a["memberGroupIds"] = string.Join(";", r.Members);
        // Scope groups: the devices and users the role may act on. Empty means all of them.
        a["scopeGroupIds"] = r.ResourceScopes is { Count: > 0 } ? string.Join(";", r.ResourceScopes) : "all";
        return Obj(RoleAssignment, r.Id, a);
    }

    // ─── helpers ──────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Attrs(string objectClass, string id) =>
        new(StringComparer.OrdinalIgnoreCase) { ["objectClass"] = objectClass, ["id"] = id };

    private static ConnectorObject Obj(string objectClass, string id, Dictionary<string, object?> a) =>
        new() { SourceId = id, ObjectClass = objectClass, Attributes = a };

    /// <summary>A Graph enum as Graph spells it on the wire (compliant, personal, ...), not the SDK's C# name.</summary>
    internal static string? Enum<TEnum>(TEnum? value) where TEnum : struct, System.Enum
    {
        if (value is null) return null;
        var name = value.Value.ToString();
        var member = typeof(TEnum).GetField(name)?
            .GetCustomAttributes(typeof(System.Runtime.Serialization.EnumMemberAttribute), false)
            .OfType<System.Runtime.Serialization.EnumMemberAttribute>().FirstOrDefault();
        return member?.Value ?? (name.Length > 0 ? char.ToLowerInvariant(name[0]) + name[1..] : name);
    }

    private static string? Count(int? n) => n?.ToString(CultureInfo.InvariantCulture);
}
