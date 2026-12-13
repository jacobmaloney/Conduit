using Conduit.Sync.Templates;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// Security review 2026-12-07. The directory dialog's attributes on the Active Directory user template are read into
/// IdentityCenter and never written to a directory by a sync; a logon script and a profile path are not plain
/// writable attributes; a name with an invisible formatting character is refused.
/// </summary>
public class SourceOnlyTemplateTests
{
    private const string Ad = AttributeTemplateCatalog.Systems.ActiveDirectory;
    private const string Ic = AttributeTemplateCatalog.Systems.IdentityCenter;

    [Fact]
    public void The_dialog_attributes_flow_from_the_directory_to_IdentityCenter()
    {
        var mappings = AttributeMapResolver.Resolve(Ad, Ic, "User", out var dropped);
        Assert.Empty(dropped);
        foreach (var name in new[] { "homeDirectory", "scriptPath", "profilePath", "accountExpires", "streetAddress", "pager" })
            Assert.Contains(mappings, m => m.SourceAttribute == name);
    }

    [Fact]
    public void A_directory_to_directory_mapping_never_carries_them_and_reports_nothing_dropped()
    {
        var mappings = AttributeMapResolver.Resolve(Ad, Ad, "User", out var dropped);
        foreach (var name in new[] { "homeDirectory", "homeDrive", "scriptPath", "profilePath", "accountExpires", "lockoutTime", "objectSid", "streetAddress", "pager", "initials" })
        {
            Assert.DoesNotContain(mappings, m => m.SourceAttribute == name || m.SinkAttribute == name);
            Assert.DoesNotContain(dropped, d => d.SourceAttribute == name);
        }
        // What the template carried before is still mapped.
        Assert.Contains(mappings, m => m.SourceAttribute == "displayName");
        Assert.Contains(mappings, m => m.SourceAttribute == "department");
    }

    // UC043 slice 2: an admin group is one whose member has a configured employeeType; the directory's value must reach
    // IdentityCenter's EmployeeType, and no sync may write it back to a directory.
    [Fact]
    public void Employee_type_flows_from_the_directory_to_IdentityCenter_and_never_to_a_directory()
    {
        var toIc = AttributeMapResolver.Resolve(Ad, Ic, "User", out var dropped);
        Assert.Empty(dropped);
        // IdentityCenter's side keeps its own spelling ("employeeType", as "department"); its ingest lands it on EmployeeType.
        Assert.Contains(toIc, m => m.SourceAttribute == "employeeType" && string.Equals(m.SinkAttribute, "employeeType", StringComparison.OrdinalIgnoreCase));

        var toAd = AttributeMapResolver.Resolve(Ad, Ad, "User", out _);
        Assert.DoesNotContain(toAd, m => m.SourceAttribute == "employeeType" || m.SinkAttribute == "employeeType");
        var icToAd = AttributeMapResolver.Resolve(Ic, Ad, "User", out _);
        Assert.DoesNotContain(icToAd, m => m.SinkAttribute == "employeeType");
    }

    [Theory]
    [InlineData("scriptPath")]
    [InlineData("profilePath")]
    [InlineData("lockoutTime")]
    public void An_execution_lever_or_the_lockout_time_is_not_a_writable_attribute(string name) =>
        Assert.DoesNotContain(name, Conduit.Connectors.ActiveDirectory.AdUserAttributes.Writable, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void A_name_with_an_invisible_formatting_character_is_refused()
    {
        var rightToLeftOverride = "Pat" + (char)0x202E + "Smith";
        var zeroWidthJoiner = "Pat" + (char)0x200D + "Smith";
        Assert.Equal("the name holds an invisible formatting character.", AdAgentWriteExecutor.ObjectNameRefusal(rightToLeftOverride));
        Assert.Equal("the name holds an invisible formatting character.", AdAgentWriteExecutor.ObjectNameRefusal(zeroWidthJoiner));
        Assert.Null(AdAgentWriteExecutor.ObjectNameRefusal("Pat Smith"));
    }
}
