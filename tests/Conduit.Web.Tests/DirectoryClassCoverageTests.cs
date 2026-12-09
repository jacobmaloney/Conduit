using System;
using System.IO;
using System.Linq;
using Conduit.Sync.Templates;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// UC040 (all object classes): the three Active Directory classes that had no page of their own are read as their
/// own class, with the attributes their pages show. A Group Policy object is not also read by the container step.
/// </summary>
public class DirectoryClassCoverageTests
{
    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Sync"))) dir = Path.GetDirectoryName(dir);
        return dir!;
    }

    private static string[] Sources(string objectClass) =>
        AttributeTemplateCatalog.Get("ActiveDirectory", objectClass)!.Select(e => e.SourceAttribute).ToArray();

    [Theory]
    [InlineData("groupPolicyContainer")]
    [InlineData("serviceConnectionPoint")]
    [InlineData("msDS-PasswordSettings")]
    public void The_class_is_in_the_infrastructure_tier_with_a_template_under_both_directory_connectors(string objectClass)
    {
        var generator = new SyncProjectGenerator(null!);
        Assert.Contains(objectClass, generator.GetObjectClasses("ActiveDirectory", GenerationMode.AdInfrastructure));
        Assert.Contains(objectClass, generator.GetObjectClasses("ActiveDirectory", GenerationMode.Full));
        Assert.DoesNotContain(objectClass, generator.GetObjectClasses("ActiveDirectory", GenerationMode.Core));
        Assert.NotNull(AttributeTemplateCatalog.Get("ActiveDirectory", objectClass));
        Assert.Same(AttributeTemplateCatalog.Get("ActiveDirectory", objectClass), AttributeTemplateCatalog.Get("ActiveRoles", objectClass));
        // Every class is read with the identity set its catalog row needs.
        Assert.Superset(new[] { "objectGUID", "distinguishedName", "name", "displayName", "description" }.ToHashSet(), Sources(objectClass).ToHashSet());
    }

    [Fact]
    public void A_password_settings_object_is_read_with_its_policy_values()
    {
        Assert.Superset(new[]
        {
            "msDS-PasswordSettingsPrecedence", "msDS-MinimumPasswordLength", "msDS-PasswordHistoryLength",
            "msDS-PasswordComplexityEnabled", "msDS-PasswordReversibleEncryptionEnabled", "msDS-MinimumPasswordAge",
            "msDS-MaximumPasswordAge", "msDS-LockoutThreshold", "msDS-LockoutObservationWindow", "msDS-LockoutDuration",
            "msDS-PSOAppliesTo"
        }.ToHashSet(), Sources("msDS-PasswordSettings").ToHashSet());
        // No two rows of the class land on the same catalog name.
        var canonicals = AttributeTemplateCatalog.Get("ActiveDirectory", "msDS-PasswordSettings")!.Select(e => e.Canonical).ToArray();
        Assert.Equal(canonicals.Length, canonicals.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void A_group_policy_object_and_a_service_connection_point_are_read_with_what_their_pages_show()
    {
        Assert.Superset(new[] { "gPCFileSysPath", "versionNumber", "flags" }.ToHashSet(), Sources("groupPolicyContainer").ToHashSet());
        Assert.Superset(new[] { "serviceClassName", "serviceDNSName", "serviceBindingInformation", "keywords" }.ToHashSet(), Sources("serviceConnectionPoint").ToHashSet());
    }

    [Fact]
    public void The_container_step_does_not_read_a_group_policy_object()
    {
        Assert.Equal("(&(objectClass=container)(!(objectClass=groupPolicyContainer)))", SyncProjectGenerator.ContainerFilter);
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Conduit.Sync"))) dir = Path.GetDirectoryName(dir);
        var source = File.ReadAllText(Path.Combine(dir!, "src", "Conduit.Sync", "Templates", "SyncProjectGenerator.cs"));
        Assert.Contains("\"container\" => ContainerFilter,", source);
        Assert.DoesNotContain("\"container\" => \"(objectClass=container)\"", source);
        Assert.Contains("\"msds-passwordsettings\" => \"(objectClass=msDS-PasswordSettings)\",", source);
        // A step with no filter of its own gets the reader's default for its class: the same rule.
        Assert.Equal(SyncProjectGenerator.ContainerFilter, Conduit.Readers.ActiveDirectory.AdQuery.FilterForClass("container"));
        Assert.Equal(SyncProjectGenerator.ContainerFilter, Conduit.Readers.ActiveDirectory.AdQuery.FilterForClass("Container"));
        Assert.Equal("(objectClass=groupPolicyContainer)", Conduit.Readers.ActiveDirectory.AdQuery.FilterForClass("groupPolicyContainer"));
    }

    [Fact]
    public void A_step_can_be_given_any_class_the_source_is_synced_for()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Conduit.Web", "Pages", "Sync", "SyncProjects.razor"));
        Assert.Contains("foreach (var cls in WizardClassesForMode(Conduit.Sync.Templates.GenerationMode.Full))", page);
    }
}
