using System;
using System.Linq;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Templates;
using Microsoft.Graph.Models;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// ENTRA-USER-FIELDS-01: guest or member, licensing location, HR dates and organisation, last password change and
/// the fifteen extension attributes are read from Entra and reach IdentityCenter. Office and the address were read
/// all along but dropped by the canonical join; they reach IdentityCenter now too.
/// </summary>
public class EntraUserFieldsTests
{
    private static User Guest() => new()
    {
        Id = "11111111-2222-3333-4444-555555555555",
        UserPrincipalName = "pat.jones_contoso.com#EXT#@example.onmicrosoft.com",
        DisplayName = "Pat Jones",
        UserType = "Guest",
        ExternalUserState = "PendingAcceptance",
        CreationType = "Invitation",
        UsageLocation = "US",
        PreferredLanguage = "en-US",
        OfficeLocation = "Building 4",
        City = "Tacoma",
        EmployeeHireDate = new DateTimeOffset(2025, 3, 4, 9, 0, 0, TimeSpan.FromHours(-8)),
        LastPasswordChangeDateTime = new DateTimeOffset(2026, 11, 2, 17, 30, 0, TimeSpan.Zero),
        EmployeeOrgData = new EmployeeOrgData { Division = "Field Services", CostCenter = "CC-410" },
        OnPremisesExtensionAttributes = new OnPremisesExtensionAttributes
        {
            ExtensionAttribute1 = "Badge 7781",
            ExtensionAttribute15 = "Contractor"
        }
    };

    [Fact]
    public void The_new_user_fields_are_emitted_under_their_Graph_names()
    {
        var a = EntraIDSource.ConvertUser(Guest()).Attributes;

        Assert.Equal("Guest", a["userType"]);
        Assert.Equal("PendingAcceptance", a["externalUserState"]);
        Assert.Equal("Invitation", a["creationType"]);
        Assert.Equal("US", a["usageLocation"]);
        Assert.Equal("en-US", a["preferredLanguage"]);
        Assert.Equal("Field Services", a["division"]);
        Assert.Equal("CC-410", a["costCenter"]);
        Assert.Equal("Badge 7781", a["extensionAttribute1"]);
        Assert.Equal("Contractor", a["extensionAttribute15"]);
        Assert.False(a.ContainsKey("extensionAttribute2"));   // an empty slot is not emitted

        // Dates go out in UTC: IdentityCenter's import drops an offset instead of applying it.
        Assert.Equal("2025-03-04T17:00:00.0000000Z", a["employeeHireDate"]);
        Assert.Equal("2026-11-02T17:30:00.0000000Z", a["lastPasswordChangeDateTime"]);
    }

    [Theory]
    [InlineData("userType", "UserType")]
    [InlineData("externalUserState", "ExternalUserState")]
    [InlineData("creationType", "CreationType")]
    [InlineData("usageLocation", "UsageLocation")]
    [InlineData("preferredLanguage", "PreferredLanguage")]
    [InlineData("employeeHireDate", "EmployeeHireDate")]
    [InlineData("lastPasswordChangeDateTime", "PasswordLastSet")]
    [InlineData("division", "division")]
    [InlineData("costCenter", "costCenter")]
    [InlineData("officeLocation", "office")]
    [InlineData("city", "city")]
    [InlineData("extensionAttribute1", "extensionAttribute1")]
    [InlineData("extensionAttribute15", "extensionAttribute15")]
    public void Each_field_reaches_the_IdentityCenter_user(string entraAttribute, string identityCenterAttribute)
    {
        var mappings = AttributeMapResolver.Resolve(
            AttributeTemplateCatalog.Systems.EntraID, AttributeTemplateCatalog.Systems.IdentityCenter, "User", out var dropped);

        Assert.DoesNotContain(dropped, d => d.SourceAttribute == entraAttribute);
        Assert.Contains(mappings, m => m.SourceAttribute == entraAttribute && m.SinkAttribute == identityCenterAttribute);
    }

    [Theory]
    [InlineData("userType")]
    [InlineData("officeLocation")]
    [InlineData("streetAddress")]
    [InlineData("extensionAttribute1")]
    public void Nothing_is_written_back_to_Entra_from_IdentityCenter_or_Active_Directory(string entraAttribute)
    {
        foreach (var source in new[] { AttributeTemplateCatalog.Systems.IdentityCenter, AttributeTemplateCatalog.Systems.ActiveDirectory })
        {
            var toEntra = AttributeMapResolver.Resolve(source, AttributeTemplateCatalog.Systems.EntraID, "User");
            Assert.DoesNotContain(toEntra, m => string.Equals(m.SinkAttribute, entraAttribute, StringComparison.OrdinalIgnoreCase));
        }
    }
}
