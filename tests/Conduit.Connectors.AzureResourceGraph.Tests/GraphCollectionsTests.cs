using Conduit.Core.Models;
using Conduit.Core.SyncModels;
using Conduit.Sync.Templates;
using Xunit;

namespace Conduit.Connectors.AzureResourceGraph.Tests;

/// <summary>GRAPH-COLLECTION-01: the catalog, the path rules and the step settings of a Graph collection step.</summary>
public class GraphCollectionsTests
{
    [Fact]
    public void Every_catalog_entry_has_a_unique_well_formed_name_and_a_safe_path()
    {
        Assert.Equal(GraphCollections.Catalog.Count,
            GraphCollections.Catalog.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(GraphCollections.Catalog, c =>
        {
            Assert.True(GraphCollections.IsGraphClass(GraphCollections.ClassFor(c.Name)), c.Name);
            Assert.True(GraphCollections.IsSafePath(c.Path), c.Path);
            Assert.False(string.IsNullOrWhiteSpace(c.Scope));
            Assert.False(string.IsNullOrWhiteSpace(c.Title));
        });
    }

    [Theory]
    [InlineData("https://evil.example.com/x")]
    [InlineData("//evil.example.com/x")]
    [InlineData("/users/../../x")]
    [InlineData("/users?$select=passwordProfile")]
    [InlineData("/users#x")]
    [InlineData("/users/%2e%2e/x")]
    [InlineData("users")]
    [InlineData("/users x")]
    [InlineData("")]
    public void A_path_that_could_leave_graph_or_smuggle_a_query_is_refused(string path)
    {
        Assert.False(GraphCollections.IsSafePath(path));
        var config = GraphCollections.WithSetting(null, "path", path);
        Assert.Null(GraphCollections.Resolve("graph.mine", config, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void A_catalog_class_reads_its_own_path_and_a_step_path_wins()
    {
        var spec = GraphCollections.Resolve("graph.securityalerts", null, out var error);
        Assert.Null(error);
        Assert.Equal("/security/alerts_v2", spec!.Path);
        Assert.Equal("v1.0", spec.Version);

        var own = GraphCollections.Resolve("graph.securityalerts",
            """{"tags":["Security"],"graphCollection":{"path":"/security/incidents","version":"beta","filter":"status eq 'active'"}}""",
            out error);
        Assert.Null(error);
        Assert.Equal("/security/incidents", own!.Path);
        Assert.Equal("https://graph.microsoft.com/beta/security/incidents?$filter=status%20eq%20%27active%27",
            GraphCollections.UrlFor(own));
    }

    [Fact]
    public void A_class_that_is_neither_listed_nor_given_a_path_fails_with_the_reason()
    {
        Assert.Null(GraphCollections.Resolve("graph.custom", null, out var error));
        Assert.Contains("names no Graph path", error);
        Assert.Null(GraphCollections.Resolve("graph.x", """{"graphCollection":{"path":"/policies/x","version":"v2"}}""", out error));
        Assert.Contains("v1.0 or beta", error);
        Assert.Null(GraphCollections.Resolve("graph.x", """{"graphCollection":{"path":"/policies/x","select":"id;drop"}}""", out error));
        Assert.Contains("select", error);
        Assert.Null(GraphCollections.Resolve("graph.x", "not json", out error));
        Assert.Contains("not valid JSON", error);
        Assert.Null(GraphCollections.Resolve("user", null, out error));
    }

    [Fact]
    public void Changing_a_setting_keeps_the_step_s_tags_and_a_blank_value_removes_the_setting()
    {
        var config = """{"tags":["Finance, EU"]}""";
        config = GraphCollections.WithSetting(config, "path", " /teams ");
        config = GraphCollections.WithSetting(config, "filter", "x eq 1");
        Assert.Equal("/teams", GraphCollections.GetSetting(config, "path"));
        Assert.Contains("Finance, EU", config);

        config = GraphCollections.WithSetting(config, "filter", "");
        Assert.Null(GraphCollections.GetSetting(config, "filter"));
        config = GraphCollections.WithSetting(config, "path", null);
        Assert.Equal("""{"tags":["Finance, EU"]}""", config);
        Assert.Null(GraphCollections.WithSetting(null, "path", null));
    }

    [Fact]
    public void Entra_tier_7_is_tier_6_plus_every_catalog_collection_each_passing_its_fields_through()
    {
        var gen = new SyncProjectGenerator(new AttributeMapService());
        var tier6 = SyncProjectBlueprintCatalog.GetById("entra-intune-devices")!.ResolveClasses(gen);
        var bp = SyncProjectBlueprintCatalog.GetById("entra-everything-graph")!;
        Assert.StartsWith("Entra ID 7 - ", bp.Name);
        var tier7 = bp.ResolveClasses(gen);
        Assert.Equal(tier6, tier7.Take(tier6.Count));
        Assert.Equal(GraphCollections.CatalogClasses, tier7.Skip(tier6.Count));

        // Listed seventh among the Entra blueprints, right after tier 6.
        var entra = SyncProjectBlueprintCatalog.ForSourceSystemType("EntraID").Select(b => b.Id).ToList();
        Assert.Equal(entra.IndexOf("entra-intune-devices") + 1, entra.IndexOf("entra-everything-graph"));

        var source = new Tenant { Id = Guid.NewGuid(), Name = "Tenant", SystemType = "EntraID" };
        var sink = new Tenant { Id = Guid.NewGuid(), Name = "IdentityCenter", SystemType = "IdentityCenter" };
        var project = Assert.Single(bp.Expand(gen, source, sink, null, Array.Empty<string>()));
        var graphSteps = project.Workflows.SelectMany(w => w.Steps)
            .Where(s => s.Step.StepType == WorkflowStepTypes.Mapping && GraphCollections.IsGraphClass(s.Step.ObjectClass))
            .ToList();
        Assert.Equal(GraphCollections.Catalog.Count, graphSteps.Count);
        // No template: zero mapping rows, which is the pass-through contract (every field under its own name).
        Assert.All(graphSteps, s => Assert.Empty(s.Mappings));
    }

    // Security review of GRAPH-COLLECTION-01: every Conduit user may edit a step, and the connection may read mail.
    [Theory]
    [InlineData("/users/ceo@contoso.com/messages")]
    [InlineData("/users")]
    [InlineData("/me/drive/root/children")]
    [InlineData("/drives/b!x/items")]
    [InlineData("/chats/19x/messages")]
    [InlineData("/groups/g1/threads")]
    [InlineData("/security/x/messages")]
    [InlineData("/deviceManagement/deviceConfigurations/c1/getOmaSettingPlainTextValue(secretReferenceValueId='s')")]
    [InlineData("/policies/x/attachments")]
    [InlineData("/security/collaboration/analyzedEmails")]
    [InlineData("/security/threatSubmission/emailThreats")]
    [InlineData("/servicePrincipals/sp1/synchronization/secrets")]
    [InlineData("/administrativeUnits/au1/members/u1/microsoft.graph.user/manager")]
    public void A_path_of_the_step_s_own_to_content_or_a_function_is_refused(string path)
    {
        var config = GraphCollections.WithSetting(null, "path", path);
        Assert.Null(GraphCollections.Resolve("graph.mine", config, out var error));
        Assert.Contains("refused", error);
    }

    [Theory]
    [InlineData("/security/attackSimulation/simulations")]
    [InlineData("/policies/featureRolloutPolicies")]
    [InlineData("/deviceManagement/deviceCompliancePolicySettingStateSummaries")]
    [InlineData("/identityGovernance/entitlementManagement/catalogs")]
    public void A_path_of_the_step_s_own_to_settings_is_read(string path)
    {
        var config = GraphCollections.WithSetting(null, "path", path);
        Assert.NotNull(GraphCollections.Resolve("graph.mine", config, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void Only_a_built_in_path_with_no_filter_is_the_whole_collection()
    {
        var whole = GraphCollections.Resolve("graph.securityalerts", null, out _)!;
        Assert.True(GraphCollections.IsWholeCatalogRead("graph.securityalerts", whole));

        var filtered = GraphCollections.Resolve("graph.securityalerts",
            GraphCollections.WithSetting(null, "filter", "status eq 'new'"), out _)!;
        Assert.False(GraphCollections.IsWholeCatalogRead("graph.securityalerts", filtered));

        var own = GraphCollections.Resolve("graph.securityalerts",
            GraphCollections.WithSetting(null, "path", "/security/incidents"), out _)!;
        Assert.False(GraphCollections.IsWholeCatalogRead("graph.securityalerts", own));

        var custom = GraphCollections.Resolve("graph.mine",
            GraphCollections.WithSetting(null, "path", "/policies/featureRolloutPolicies"), out _)!;
        Assert.False(GraphCollections.IsWholeCatalogRead("graph.mine", custom));
    }
}
