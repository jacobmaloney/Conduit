using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Templates;
using Microsoft.Graph.Models;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// ENTRA-READ-GAPS-01 (Jacob 2026-12-25: "compare to what microsoft uses"). The sync asked for 11 of an application's
/// 42 documented properties, 10 of an enterprise application's 37, 14 of a device's 32 and 6 of a domain's 12.
/// </summary>
public class EntraReadGapsTests
{
    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar))));

    [Theory]
    [InlineData("application", "Application")]
    [InlineData("servicePrincipal", "ServicePrincipal")]
    [InlineData("device", "Device")]
    [InlineData("domain", "Domain")]
    [InlineData("user", "User")]
    [InlineData("group", "Group")]
    public void Every_newly_read_field_is_in_the_template_and_in_the_migration_for_existing_steps(string objectClass, string templateClass)
    {
        var template = AttributeTemplateCatalog.Get(AttributeTemplateCatalog.Systems.EntraID, templateClass)!
            .Select(e => e.SourceAttribute).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Migration 47, read from the migrator's source: this test project does not reference the data access library.
        var migrator = Read("src/Conduit.DataAccess/DatabaseMigrator.cs").Replace("\r\n", "\n");
        var version = objectClass is "user" or "group" ? "Version = 48," : "Version = 47,";
        var start = migrator.IndexOf(version, StringComparison.Ordinal);
        Assert.True(start > 0, version + " is missing");
        var end = migrator.IndexOf("migrations.Add(new SchemaMigration", start, StringComparison.Ordinal);
        if (end < 0) end = migrator.IndexOf("// Filter migrations that haven't been applied yet", start, StringComparison.Ordinal);
        var script = migrator[start..end];
        foreach (var name in EntraReadGaps.Names[objectClass])
        {
            Assert.True(template.Contains(name), $"{objectClass}.{name} is emitted and the template drops it");
            Assert.Contains($"('{objectClass}', '{name}', ", script);
        }
        // Added once: a step that already maps a field is left alone, and a step with no mappings is not touched.
        Assert.Contains("WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source)", script);
        Assert.Contains("AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)", script);
        Assert.Contains("t.SystemType = 'EntraID'", script);
    }

    [Fact]
    public void An_application_s_requested_permissions_are_counted_by_kind()
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        EntraReadGaps.Apply(attrs, new Application
        {
            RequiredResourceAccess = new List<RequiredResourceAccess>
            {
                new()
                {
                    ResourceAppId = "00000003-0000-0000-c000-000000000000",
                    ResourceAccess = new List<ResourceAccess>
                    {
                        new() { Id = Guid.NewGuid(), Type = "Scope" }, new() { Id = Guid.NewGuid(), Type = "Scope" }, new() { Id = Guid.NewGuid(), Type = "Role" }
                    }
                }
            },
            Web = new WebApplication
            {
                RedirectUris = new List<string> { "https://app.example.com/signin" },
                ImplicitGrantSettings = new ImplicitGrantSettings { EnableAccessTokenIssuance = true, EnableIdTokenIssuance = false }
            },
            Spa = new SpaApplication { RedirectUris = new List<string> { "https://app.example.com/spa" } },
            AppRoles = new List<AppRole> { new() { Value = "Reports.Read", IsEnabled = true }, new() { Value = "Old.Role", IsEnabled = false } }
        });
        Assert.Equal(2, attrs["requestedDelegatedPermissionCount"]);
        Assert.Equal(1, attrs["requestedApplicationPermissionCount"]);
        Assert.Equal("00000003-0000-0000-c000-000000000000", attrs["requestedResourceAppIds"]);
        Assert.Equal("https://app.example.com/signin;https://app.example.com/spa", attrs["redirectUris"]);
        Assert.Equal(true, attrs["implicitAccessTokens"]);
        Assert.Equal(false, attrs["implicitIdTokens"]);
        Assert.Equal("Reports.Read", attrs["appRoleNames"]);   // a switched-off role is not offered
    }

    [Fact]
    public void A_value_the_directory_did_not_send_is_left_out_and_never_sent_as_no_or_empty()
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        EntraReadGaps.Apply(attrs, new Application());
        EntraReadGaps.Apply(attrs, new ServicePrincipal());
        EntraReadGaps.Apply(attrs, new Device());
        EntraReadGaps.Apply(attrs, new Domain());
        Assert.Empty(attrs);
    }

    [Fact]
    public void A_device_and_a_domain_carry_what_they_were_missing()
    {
        var device = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        EntraReadGaps.Apply(device, new Device
        {
            DeviceOwnership = "Company", IsRooted = false, EnrollmentType = "AzureDomainJoined",
            ComplianceExpirationDateTime = new DateTimeOffset(2027, 1, 2, 5, 0, 0, TimeSpan.FromHours(-8))
        });
        Assert.Equal("Company", device["deviceOwnership"]);
        Assert.Equal(false, device["isRooted"]);
        Assert.Equal("2027-01-02T13:00:00Z", device["complianceExpirationDateTime"]);   // sent in UTC

        var domain = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        EntraReadGaps.Apply(domain, new Domain { IsAdminManaged = true, PasswordValidityPeriodInDays = 90, State = new DomainState { Status = "Verified" } });
        Assert.Equal(true, domain["isAdminManaged"]);
        Assert.Equal(90, domain["passwordValidityPeriodInDays"]);
        Assert.Equal("Verified", domain["stateStatus"]);
    }

    [Fact]
    public void Each_wider_read_falls_back_to_the_fields_read_before_when_microsoft_refuses_it()
    {
        var source = Read("src/Conduit.Connectors.EntraID/EntraIDSource.cs");
        foreach (var core in new[] { "ApplicationCoreFields", "ServicePrincipalCoreFields", "DeviceCoreFields", "DomainCoreFields" })
            Assert.Contains($"req.QueryParameters.Select = {core};", source);
        Assert.Contains("catch (Microsoft.Graph.Models.ODataErrors.ODataError ex) when (ex.ResponseStatusCode == 400)", source);
        Assert.Contains("so it is read with the fields read before", source);
        // Secrets stay unread: the wider lists name no credential field beyond the two already handled as metadata.
        foreach (var list in new[] { EntraReadGaps.Names["application"], EntraReadGaps.Names["servicePrincipal"] })
            Assert.DoesNotContain(list, n => n.Contains("secret", StringComparison.OrdinalIgnoreCase) || n.Contains("hint", StringComparison.OrdinalIgnoreCase) || n.Contains("key", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_user_s_password_policy_licences_and_sign_in_identities_are_read()
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        EntraReadGaps.Apply(attrs, new User
        {
            PasswordPolicies = "DisablePasswordExpiration",
            Identities = new List<ObjectIdentity> { new() { SignInType = "userPrincipalName", Issuer = "example.com", IssuerAssignedId = "john.smith@example.com" } },
            AssignedLicenses = new List<AssignedLicense>(),
            LicenseAssignmentStates = new List<LicenseAssignmentState>
            {
                new() { AssignedByGroup = "1d2c3b4a-0000-0000-0000-000000000000", Error = "None" },
                new() { Error = "CountViolation" }
            },
            OnPremisesProvisioningErrors = new List<OnPremisesProvisioningError>()
        });
        Assert.Equal(true, attrs["passwordNeverExpires"]);
        Assert.Equal(false, attrs["strongPasswordDisabled"]);
        Assert.Equal("userPrincipalName at example.com: john.smith@example.com", attrs["signInIdentities"]);
        Assert.Equal(0, attrs["assignedLicenseCount"]);          // read and empty: said as 0
        Assert.Equal(1, attrs["licenseAssignedByGroupCount"]);
        Assert.Equal(1, attrs["licenseErrorCount"]);
        Assert.Equal("CountViolation", attrs["licenseErrors"]);
        Assert.Equal(0, attrs["onPremisesProvisioningErrorCount"]);
        Assert.False(attrs.ContainsKey("serviceProvisioningErrorCount"));   // not read: left out
    }

    [Fact]
    public void A_group_s_rule_labels_and_team_flag_are_read()
    {
        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        EntraReadGaps.Apply(attrs, new Group
        {
            MembershipRule = "user.department -eq \"Sales\"", MembershipRuleProcessingState = "On", Visibility = "Private",
            AssignedLabels = new List<AssignedLabel> { new() { DisplayName = "Confidential" } },
            AdditionalData = new Dictionary<string, object> { ["resourceProvisioningOptions"] = new[] { "Team" } }
        });
        Assert.Equal("user.department -eq \"Sales\"", attrs["membershipRule"]);
        Assert.Equal("Private", attrs["visibility"]);
        Assert.Equal("Confidential", attrs["sensitivityLabels"]);
        Assert.Equal("Team", attrs["resourceProvisioningOptions"]);
        Assert.False(attrs.ContainsKey("assignedLicenseCount"));   // not read: left out, never 0
    }

    [Fact]
    public void A_user_and_group_read_step_down_to_the_fields_read_before_when_the_wider_list_is_refused()
    {
        var source = Read("src/Conduit.Connectors.EntraID/EntraIDSource.cs");
        Assert.Contains("(true, true) => UserCoreDeltaFields", source);                 // full read, no licence and no wider list
        Assert.Contains("req.QueryParameters.Select = UserCoreDeltaFields;", source);    // the changes read
        Assert.Contains("req.QueryParameters.Select = GroupCoreFields;", source);
        Assert.Contains("req.QueryParameters.Select = GroupCoreDeltaFields;", source);
        // Profile fields served one person at a time, and anything that needs another permission, are not asked for.
        // ENTRA-LEAVE-DATE-01: the leave date and custom security attributes are asked for since their permissions were granted.
        foreach (var notAsked in new[] { "aboutMe", "birthday", "skills", "mailboxSettings", "passwordProfile" })
            Assert.DoesNotContain(notAsked, EntraIDSource.UserSelectFields);
        foreach (var singleGroupOnly in new[] { "hideFromAddressLists", "allowExternalSenders", "autoSubscribeNewMembers", "unseenCount" })
            Assert.DoesNotContain(singleGroupOnly, EntraIDSource.GroupSelectFields);
    }
}
