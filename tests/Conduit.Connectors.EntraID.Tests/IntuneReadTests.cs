using System;
using System.Collections.Generic;
using System.Linq;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Templates;
using Microsoft.Graph.Models;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// INTUNE-READ-01 and MFA-REGISTRATION-01: what each Intune reader emits from a Graph object, that nothing sensitive
/// is emitted, and that every field reaches IdentityCenter through the attribute templates.
/// </summary>
public class IntuneReadTests
{
    [Fact]
    public void Managed_device_carries_its_user_ownership_compliance_and_the_Entra_device_join()
    {
        var o = IntuneSource.BuildManagedDevice(new ManagedDevice
        {
            Id = "md-1",
            DeviceName = "LAPTOP-4471",
            UserId = "user-object-id",
            UserPrincipalName = "john.smith@example.com",
            OperatingSystem = "Windows",
            OsVersion = "10.0.26100.2605",
            ComplianceState = ComplianceState.Noncompliant,
            ManagedDeviceOwnerType = ManagedDeviceOwnerType.Personal,
            LastSyncDateTime = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(-8)),
            IsEncrypted = false,
            AzureADDeviceId = "entra-device-id",
            SerialNumber = "5CD1234XYZ",
            Imei = "356938035643809",
            PhoneNumber = "+1 555 0100",
            WiFiMacAddress = "00:11:22:33:44:55"
        })!;

        Assert.Equal("manageddevice", o.ObjectClass);
        Assert.Equal("md-1", o.SourceId);
        var a = o.Attributes;
        Assert.Equal("LAPTOP-4471", a["displayName"]);
        Assert.Equal("user-object-id", a["userId"]);
        Assert.Equal("noncompliant", a["complianceState"]);       // Graph's own spelling, not the SDK's
        Assert.Equal("personal", a["ownerType"]);
        Assert.Equal(false, a["isEncrypted"]);
        Assert.Equal("entra-device-id", a["azureADDeviceId"]);
        Assert.Equal("2026-12-01T16:00:00.0000000Z", a["lastSyncDateTime"]);

        // Identifiers an inventory has no use for are never emitted, even when Graph hands them over.
        foreach (var v in a.Values)
            Assert.DoesNotContain(v?.ToString() ?? "", new[] { "356938035643809", "+1 555 0100", "00:11:22:33:44:55" });
    }

    [Fact]
    public void Detected_app_lists_the_devices_that_have_it()
    {
        var o = IntuneSource.BuildDetectedApp(
            new DetectedApp { Id = "app-1", DisplayName = "7-Zip", Version = "24.08", DeviceCount = 2, Publisher = "Igor Pavlov" },
            new[] { "md-1", "md-2" })!;

        Assert.Equal("7-Zip 24.08", o.Attributes["displayName"]);
        Assert.Equal("7-Zip", o.Attributes["appName"]);
        Assert.Equal("2", o.Attributes["deviceCount"]);
        Assert.Equal("md-1;md-2", o.Attributes["managedDeviceIds"]);

        var unknownDevices = IntuneSource.BuildDetectedApp(new DetectedApp { Id = "app-2", DisplayName = "Notepad++" }, null)!;
        Assert.False(unknownDevices.Attributes.ContainsKey("managedDeviceIds"));
    }

    [Theory]
    [InlineData("#microsoft.graph.windows10CompliancePolicy", "Windows")]
    [InlineData("#microsoft.graph.iosCompliancePolicy", "iOS")]
    [InlineData("#microsoft.graph.macOSCompliancePolicy", "macOS")]
    [InlineData("#microsoft.graph.androidWorkProfileCompliancePolicy", "Android")]
    [InlineData("#microsoft.graph.editionUpgradeConfiguration", null)]
    [InlineData(null, null)]
    public void Policy_platform_is_read_from_its_Graph_type(string? odataType, string? expected)
    {
        Assert.Equal(expected, IntuneSource.PlatformOf(odataType));
    }

    [Fact]
    public void Compliance_policy_carries_its_outcome_counts()
    {
        var o = IntuneSource.BuildPolicy(IntuneSource.CompliancePolicy, "cp-1", "Windows baseline", null,
            "#microsoft.graph.windows10CompliancePolicy", 3, null, null,
            new IntuneSource.StatusCounts(Succeeded: 40, Failed: 2, Error: 0, Pending: 1, NotApplicable: 5))!;

        Assert.Equal("compliancepolicy", o.ObjectClass);
        Assert.Equal("Windows", o.Attributes["platform"]);
        Assert.Equal("windows10CompliancePolicy", o.Attributes["policyType"]);
        Assert.Equal("40", o.Attributes["devicesSucceeded"]);
        Assert.Equal("2", o.Attributes["devicesFailed"]);
    }

    [Fact]
    public void App_assignments_read_intent_and_target_and_an_exclusion_is_not_mistaken_for_an_assignment()
    {
        var o = IntuneSource.BuildApp(new MobileApp
        {
            Id = "ia-1",
            DisplayName = "Company Portal",
            Assignments = new List<MobileAppAssignment>
            {
                new() { Intent = InstallIntent.Required, Target = new GroupAssignmentTarget { GroupId = "g-sales" } },
                new() { Intent = InstallIntent.Available, Target = new AllLicensedUsersAssignmentTarget() },
                new() { Intent = InstallIntent.Required, Target = new ExclusionGroupAssignmentTarget { GroupId = "g-kiosk" } }
            }
        })!;

        Assert.Equal("3", o.Attributes["assignmentCount"]);
        Assert.Equal("required:group:g-sales;available:allLicensedUsers;required:excludeGroup:g-kiosk", o.Attributes["assignments"]);
        // An excluded group is not a group the app is assigned to.
        Assert.Equal("g-sales", o.Attributes["assignedGroupIds"]);
    }

    [Fact]
    public void Autopilot_device_never_carries_its_product_key()
    {
        var o = IntuneSource.BuildAutopilotDevice(new WindowsAutopilotDeviceIdentity
        {
            Id = "ap-1", SerialNumber = "PF3ABCDE", Model = "ThinkPad T14", ProductKey = "XXXXX-XXXXX-XXXXX-XXXXX-XXXXX",
            EnrollmentState = EnrollmentState.NotContacted
        })!;

        Assert.Equal("PF3ABCDE", o.Attributes["displayName"]);
        Assert.Equal("notContacted", o.Attributes["enrollmentState"]);
        Assert.DoesNotContain(o.Attributes.Values, v => v?.ToString()?.Contains("XXXXX") == true);
    }

    [Fact]
    public void Intune_role_assignment_names_the_role_its_member_groups_and_its_scope()
    {
        var scoped = IntuneSource.BuildRoleAssignment(new DeviceAndAppManagementRoleAssignment
        {
            Id = "ra-1", DisplayName = "Helpdesk east",
            RoleDefinition = new RoleDefinition { DisplayName = "Help Desk Operator", IsBuiltIn = true },
            Members = new List<string> { "g-helpdesk" },
            ResourceScopes = new List<string> { "g-east-devices" }
        })!;
        Assert.Equal("Help Desk Operator: Helpdesk east", scoped.Attributes["displayName"]);
        Assert.Equal("g-helpdesk", scoped.Attributes["memberGroupIds"]);
        Assert.Equal("g-east-devices", scoped.Attributes["scopeGroupIds"]);

        var everything = IntuneSource.BuildRoleAssignment(new DeviceAndAppManagementRoleAssignment { Id = "ra-2", DisplayName = "Admins" })!;
        Assert.Equal("all", everything.Attributes["scopeGroupIds"]);
    }

    [Fact]
    public void Mfa_registration_row_joins_to_the_person_and_lists_methods()
    {
        var o = EntraMfaRegistrationSource.Build(new UserRegistrationDetails
        {
            Id = "user-object-id",
            UserPrincipalName = "john.smith@example.com",
            UserDisplayName = "John Smith",
            IsAdmin = true,
            IsMfaRegistered = false,
            IsMfaCapable = false,
            MethodsRegistered = new List<string> { "email", "mobilePhone" }
        })!;

        Assert.Equal("mfaregistration", o.ObjectClass);
        Assert.Equal("user-object-id", o.SourceId);
        Assert.Equal("user-object-id", o.Attributes["userSourceUniqueId"]);
        Assert.Equal(true, o.Attributes["isAdmin"]);
        Assert.Equal(false, o.Attributes["isMfaRegistered"]);
        Assert.Equal("email;mobilePhone", o.Attributes["methodsRegistered"]);
    }

    public static IEnumerable<object[]> NewClasses() =>
        IntuneSource.Classes
            .Append(EntraMfaRegistrationSource.ObjectClassName)
            .Append(EntraProtectionSource.RiskyUser)
            .Append(EntraProtectionSource.DirectoryAudit)
            .Select(c => new object[] { c });

    [Fact]
    public void Risky_user_row_joins_to_the_person_and_carries_level_and_state()
    {
        var o = EntraProtectionSource.BuildRiskyUser(new RiskyUser
        {
            Id = "user-object-id", UserPrincipalName = "john.smith@example.com", UserDisplayName = "John Smith",
            RiskLevel = RiskLevel.High, RiskState = RiskState.AtRisk, IsDeleted = false
        })!;
        Assert.Equal("riskyuser", o.ObjectClass);
        Assert.Equal("user-object-id", o.Attributes["userSourceUniqueId"]);
        Assert.Equal("high", o.Attributes["riskLevel"]);
        Assert.Equal("atRisk", o.Attributes["riskState"]);
    }

    [Fact]
    public void Directory_audit_row_names_who_did_what_to_which_targets()
    {
        var byPerson = EntraProtectionSource.BuildDirectoryAudit(new DirectoryAudit
        {
            Id = "audit-1",
            ActivityDisplayName = "Add member to role",
            ActivityDateTime = new DateTimeOffset(2026, 12, 19, 22, 0, 0, TimeSpan.Zero),
            Category = "RoleManagement",
            Result = OperationResult.Success,
            InitiatedBy = new AuditActivityInitiator { User = new UserIdentity { Id = "admin-id", UserPrincipalName = "admin@example.com" } },
            TargetResources = new List<TargetResource>
            {
                new() { Id = "user-id", Type = "User", UserPrincipalName = "john.smith@example.com" },
                new() { Id = "role-id", Type = "Role", DisplayName = "Global Administrator" }
            }
        })!;
        Assert.Equal("directoryaudit", byPerson.ObjectClass);
        Assert.Equal("user", byPerson.Attributes["initiatedByType"]);
        Assert.Equal("admin-id", byPerson.Attributes["initiatedByUserSourceUniqueId"]);
        Assert.Equal("success", byPerson.Attributes["result"]);
        Assert.Equal("user-id;role-id", byPerson.Attributes["targetIds"]);
        Assert.Equal("john.smith@example.com;Global Administrator", byPerson.Attributes["targetNames"]);

        var byApp = EntraProtectionSource.BuildDirectoryAudit(new DirectoryAudit
        {
            Id = "audit-2", ActivityDisplayName = "Update user",
            InitiatedBy = new AuditActivityInitiator { App = new AppIdentity { DisplayName = "Conduit", ServicePrincipalId = "sp-id" } }
        })!;
        Assert.Equal("app", byApp.Attributes["initiatedByType"]);
        Assert.Equal("Conduit", byApp.Attributes["initiatedByAppName"]);
        Assert.False(byApp.Attributes.ContainsKey("targetIds"));
    }

    [Theory]
    [MemberData(nameof(NewClasses))]
    public void Every_new_class_is_supported_and_every_field_reaches_IdentityCenter(string objectClass)
    {
        Assert.Contains(objectClass, EntraIDSource.SupportedObjectClasses);

        var template = AttributeTemplateCatalog.Get(AttributeTemplateCatalog.Systems.EntraID, objectClass);
        Assert.NotNull(template);
        var mappings = AttributeMapResolver.Resolve(
            AttributeTemplateCatalog.Systems.EntraID, AttributeTemplateCatalog.Systems.IdentityCenter, objectClass, out var dropped);
        Assert.Empty(dropped);
        Assert.Equal(template!.Count, mappings.Count);
        Assert.Contains(mappings, m => m.SourceAttribute == "id" && m.SinkAttribute == "SourceUniqueId");
    }
}
