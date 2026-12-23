using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Connectors.EntraID;
using Conduit.Sync.Connectors;
using Conduit.Sync.Orchestration;
using Conduit.Sync.Templates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// GRAPH-COLLECTION-01: the generic Graph collection reader, against a fake Graph that answers from canned pages.
/// </summary>
public class GraphCollectionReaderTests
{
    private sealed class FakeGraph : HttpMessageHandler
    {
        private readonly Func<Uri, (HttpStatusCode, string)> _answer;
        public List<Uri> Asked { get; } = new();
        public FakeGraph(Func<Uri, (HttpStatusCode, string)> answer) => _answer = answer;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!);
            Assert.Equal(HttpMethod.Get, request.Method);
            var (code, body) = _answer(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(code)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private static (GraphCollectionReader Reader, FakeGraph Graph) NewReader(Func<Uri, (HttpStatusCode, string)> answer)
    {
        var graph = new FakeGraph(answer);
        var client = new GraphServiceClient(new HttpClient(graph));
        return (new GraphCollectionReader(client, NullLogger.Instance), graph);
    }

    private static async Task<List<ConnectorObject>> ReadAll(GraphCollectionReader reader, string cls, string path)
    {
        var spec = new GraphCollectionSpec(path, "v1.0", null, null);
        var list = new List<ConnectorObject>();
        await foreach (var o in reader.ReadAsync(cls, spec, "Some.Read.All", CancellationToken.None)) list.Add(o);
        return list;
    }

    // ASSIGNED-ROLE-NAMES-01: on the live tenant two role assignments named roles that the list of 150 role
    // definitions did not hold; each answered by id. Their holder's role showed as a bare id.
    private const string ListedRole = "62e90394-69f5-4237-9190-012177145e10";
    private const string UnlistedRole = "d65e02d2-0214-4674-8e5d-766fb330e2c0";
    private const string GoneRole = "11111111-2222-3333-4444-555555555555";

    private static (HttpStatusCode, string) RoleGraph(Uri uri, HttpStatusCode assignments = HttpStatusCode.OK)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith("/roleDefinitions")) return (HttpStatusCode.OK, $$"""{"value":[{"id":"{{ListedRole}}","displayName":"Global Administrator"}]}""");
        if (path.EndsWith("/roleAssignments"))
            return assignments != HttpStatusCode.OK
                ? (assignments, """{"error":{"code":"Authorization_RequestDenied","message":"no"}}""")
                : (HttpStatusCode.OK, $$"""{"value":[{"id":"a1","roleDefinitionId":"{{ListedRole}}"},{"id":"a2","roleDefinitionId":"{{UnlistedRole}}"},{"id":"a3","roleDefinitionId":"{{UnlistedRole}}"},{"id":"a4","roleDefinitionId":"{{GoneRole}}"},{"id":"a5","roleDefinitionId":"../users"}]}""");
        if (path.EndsWith("/roleDefinitions/" + UnlistedRole)) return (HttpStatusCode.OK, $$"""{"id":"{{UnlistedRole}}","displayName":"Email Verified User Creator","isBuiltIn":true}""");
        return (HttpStatusCode.NotFound, """{"error":{"code":"Request_ResourceNotFound","message":"gone"}}""");
    }

    [Fact]
    public async Task An_assigned_role_the_list_leaves_out_is_read_by_id_once()
    {
        var (reader, graph) = NewReader(uri => RoleGraph(uri));

        var rows = await ReadAll(reader, "graph.roledefinitions", "/roleManagement/directory/roleDefinitions");

        Assert.Equal(new[] { "graph.roledefinitions/" + ListedRole, "graph.roledefinitions/" + UnlistedRole }, rows.Select(r => r.SourceId));
        Assert.Equal("Email Verified User Creator", rows[1].Attributes["displayName"]);
        Assert.True(reader.Complete);   // a role that no longer exists (404) leaves nothing missing
        // Asked for once though two assignments name it; the listed role is not asked for again; a value that is not an id is never put in a path.
        Assert.Single(graph.Asked, u => u.AbsolutePath.EndsWith("/roleDefinitions/" + UnlistedRole));
        Assert.DoesNotContain(graph.Asked, u => u.AbsolutePath.EndsWith("/roleDefinitions/" + ListedRole));
        Assert.DoesNotContain(graph.Asked, u => u.AbsolutePath.Contains("users"));
        Assert.All(graph.Asked, u => Assert.Equal("graph.microsoft.com", u.Host));
    }

    [Fact]
    public async Task When_the_assignments_cannot_be_read_the_list_is_kept_and_the_read_is_not_complete()
    {
        var (reader, _) = NewReader(uri => RoleGraph(uri, HttpStatusCode.Forbidden));

        var rows = await ReadAll(reader, "graph.roledefinitions", "/roleManagement/directory/roleDefinitions");

        Assert.Equal(new[] { "graph.roledefinitions/" + ListedRole }, rows.Select(r => r.SourceId));
        Assert.False(reader.Complete);   // so a role read by id on an earlier run is not removed
    }

    [Fact]
    public async Task Only_the_whole_role_definition_list_asks_about_assignments()
    {
        var (reader, graph) = NewReader(uri => RoleGraph(uri));
        var filtered = new GraphCollectionSpec("/roleManagement/directory/roleDefinitions", "v1.0", "isBuiltIn eq false", null);
        await foreach (var _ in reader.ReadAsync("graph.roledefinitions", filtered, "RoleManagement.Read.Directory", CancellationToken.None)) { }
        Assert.DoesNotContain(graph.Asked, u => u.AbsolutePath.EndsWith("/roleAssignments"));

        var (other, otherGraph) = NewReader(uri => (HttpStatusCode.OK, """{"value":[{"id":"1"}]}"""));
        await ReadAll(other, "graph.securityalerts", "/security/alerts_v2");
        Assert.Single(otherGraph.Asked);
    }

    [Fact]
    public async Task Every_page_is_read_and_the_read_is_complete_after_the_last()
    {
        var (reader, graph) = NewReader(uri => uri.Query.Contains("page2")
            ? (HttpStatusCode.OK, """{"value":[{"id":"3","title":"Third"}]}""")
            : (HttpStatusCode.OK, """{"value":[{"id":"1","title":"First"},{"id":"2","title":"Second"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/security/alerts_v2?page2=1"}"""));

        var rows = await ReadAll(reader, "graph.securityalerts", "/security/alerts_v2");

        Assert.Equal(new[] { "graph.securityalerts/1", "graph.securityalerts/2", "graph.securityalerts/3" }, rows.Select(r => r.SourceId));
        Assert.Equal("1", rows[0].Attributes["id"]);   // the raw id stays for joins
        Assert.All(rows, r => Assert.Equal("graph.securityalerts", r.ObjectClass));
        Assert.Equal("First", rows[0].Attributes["displayName"]);
        Assert.True(reader.Complete);
        Assert.Equal("https://graph.microsoft.com/v1.0/security/alerts_v2", graph.Asked[0].GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public async Task A_next_page_on_another_host_stops_the_read_and_it_is_not_complete()
    {
        var (reader, graph) = NewReader(_ =>
            (HttpStatusCode.OK, """{"value":[{"id":"1"}],"@odata.nextLink":"https://evil.example.com/steal"}"""));
        var lines = new List<string>();
        SourceRunLogContext.Append = (_, m) => { lines.Add(m); return Task.CompletedTask; };
        try
        {
            var rows = await ReadAll(reader, "graph.x", "/x");
            Assert.Single(rows);
            Assert.False(reader.Complete);
            Assert.Single(graph.Asked);                                  // never asked the other host
            Assert.Contains(lines, l => l.Contains("not on graph.microsoft.com"));
        }
        finally { SourceRunLogContext.Append = null; }
    }

    [Fact]
    public async Task A_refused_collection_reads_nothing_is_not_complete_and_says_why_in_the_run_log()
    {
        var (reader, _) = NewReader(_ => (HttpStatusCode.Forbidden,
            """{"error":{"code":"Authentication_RequestFromNonPremiumTenantOrB2CTenant","message":"no premium"}}"""));
        var lines = new List<string>();
        SourceRunLogContext.Append = (_, m) => { lines.Add(m); return Task.CompletedTask; };
        try
        {
            var rows = await ReadAll(reader, "graph.roleeligibility", "/roleManagement/directory/roleEligibilitySchedules");
            Assert.Empty(rows);
            Assert.False(reader.Complete);   // so delete-detection never removes what IdentityCenter holds
            var line = Assert.Single(lines);
            Assert.Contains("graph.roleeligibility was not read", line);
            Assert.Contains("P1 or P2 licence", line);
        }
        finally { SourceRunLogContext.Append = null; }
    }

    [Fact]
    public async Task A_premium_licence_refusal_sent_as_400_is_a_skip_not_a_failure()
    {
        var (reader, _) = NewReader(_ => (HttpStatusCode.BadRequest,
            """{"error":{"code":"AadPremiumLicenseRequired","message":"needs P2"}}"""));
        var rows = await ReadAll(reader, "graph.roleeligibility", "/roleManagement/directory/roleEligibilitySchedules");
        Assert.Empty(rows);
        Assert.False(reader.Complete);
    }

    [Fact]
    public async Task A_plain_403_on_a_collection_that_needs_a_licence_names_the_licence_and_the_scope()
    {
        var graph = new FakeGraph(_ => (HttpStatusCode.Forbidden, """{"error":{"code":"Forbidden","message":"no"}}"""));
        var reader = new GraphCollectionReader(new GraphServiceClient(new HttpClient(graph)), NullLogger.Instance);
        var lines = new List<string>();
        SourceRunLogContext.Append = (_, m) => { lines.Add(m); return Task.CompletedTask; };
        try
        {
            var spec = new GraphCollectionSpec("/security/alerts_v2", "v1.0", null, null);
            await foreach (var _ in reader.ReadAsync("graph.securityalerts", spec, "SecurityAlert.Read.All",
                               CancellationToken.None, "Microsoft Defender")) { }
            var line = Assert.Single(lines);
            Assert.Contains("may lack Microsoft Defender", line);
            Assert.Contains("SecurityAlert.Read.All", line);
        }
        finally { SourceRunLogContext.Append = null; }
    }

    [Fact]
    public async Task A_path_graph_does_not_know_fails_the_step_with_graph_s_own_words()
    {
        var (reader, _) = NewReader(_ => (HttpStatusCode.BadRequest,
            """{"error":{"code":"BadRequest","message":"Resource not found for the segment 'nope'."}}"""));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAll(reader, "graph.nope", "/nope"));
        Assert.Contains("Resource not found for the segment 'nope'", ex.Message);
        Assert.False(reader.Complete);
    }

    [Fact]
    public async Task A_single_object_is_one_row_keyed_by_its_id_or_by_the_class()
    {
        var (reader, _) = NewReader(_ => (HttpStatusCode.OK,
            """{"@odata.context":"x","isEnabled":true,"displayName":"Security defaults"}"""));
        var rows = await ReadAll(reader, "graph.securitydefaults", "/policies/identitySecurityDefaultsEnforcementPolicy");
        var row = Assert.Single(rows);
        Assert.Equal("graph.securitydefaults/graph.securitydefaults", row.SourceId);
        Assert.Equal(true, row.Attributes["isEnabled"]);
        Assert.True(reader.Complete);
    }

    private static ConnectorObject? Convert(string json, string? fallbackId = null) =>
        GraphCollectionReader.ConvertRow(JsonDocument.Parse(json).RootElement, "graph.t", fallbackId);

    [Fact]
    public void A_row_keeps_text_numbers_flags_and_lists_and_nests_the_rest_as_json()
    {
        var o = Convert("""
            {"id":"a1","severity":"high","score":12.5,"isActive":false,"tags":["x","y"],
             "evidence":[{"kind":"device"}],"owner":{"id":"u1"},"empty":null,"@odata.type":"#t"}
            """)!;
        Assert.Equal("graph.t/a1", o.SourceId);   // never the bare id: a team's id is its group's id
        Assert.Equal("high", o.Attributes["severity"]);
        Assert.Equal("12.5", o.Attributes["score"]);
        Assert.Equal(false, o.Attributes["isActive"]);
        Assert.Equal(new List<string> { "x", "y" }, o.Attributes["tags"]);
        Assert.Equal("""[{"kind":"device"}]""", o.Attributes["evidence"]);
        Assert.Equal("""{"id":"u1"}""", o.Attributes["owner"]);
        Assert.False(o.Attributes.ContainsKey("empty"));
        Assert.False(o.Attributes.ContainsKey("@odata.type"));
        Assert.Equal("a1", o.Attributes["displayName"]);   // no name of its own: the id
    }

    [Theory]
    [InlineData("key")]
    [InlineData("secretText")]
    [InlineData("clientSecret")]
    [InlineData("passwordProfile")]
    [InlineData("keyCredentials")]
    [InlineData("accessToken")]
    [InlineData("privateKeyBlob")]
    [InlineData("preSharedKey")]
    [InlineData("encryptedPfxBlob")]
    public void A_field_that_looks_like_a_secret_never_leaves_the_reader(string name)
    {
        var o = Convert($$"""{"id":"1","{{name}}":"s3cr3t"}""")!;
        Assert.False(o.Attributes.ContainsKey(name));
        Assert.DoesNotContain("s3cr3t", string.Join("|", o.Attributes.Values));
    }

    [Fact]
    public void A_long_value_is_cut_and_a_row_without_an_id_is_dropped()
    {
        var o = Convert($$"""{"id":"1","body":"{{new string('a', 5000)}}"}""")!;
        Assert.Equal(GraphCollectionReader.MaxValueLength + 1, ((string)o.Attributes["body"]!).Length);
        Assert.Null(Convert("""{"title":"no id"}"""));
    }

    [Fact]
    public void The_entra_source_accepts_any_well_formed_graph_class_and_refuses_a_malformed_one()
    {
        EntraIDSource.EnsureSupportedObjectClass("graph.securityalerts");
        EntraIDSource.EnsureSupportedObjectClass("graph.my-own_thing");
        Assert.Throws<NotSupportedException>(() => EntraIDSource.EnsureSupportedObjectClass("graph."));
        Assert.Throws<NotSupportedException>(() => EntraIDSource.EnsureSupportedObjectClass("graph.a/b"));
    }

    [Fact]
    public async Task A_function_s_single_value_is_never_stored_and_the_read_is_not_complete()
    {
        var (reader, _) = NewReader(_ => (HttpStatusCode.OK, """{"@odata.context":"x","value":"plain-text-secret"}"""));
        var rows = await ReadAll(reader, "graph.x", "/x");
        Assert.Empty(rows);
        Assert.False(reader.Complete);
    }

    [Fact]
    public void A_secret_nested_inside_a_field_is_removed_at_every_depth()
    {
        var o = Convert("""
            {"id":"1","settings":{"name":"p","passwordCredentials":[{"secretText":"s3cr3t"}],
             "inner":[{"clientSecret":"s3cr3t","keep":"yes"}]},"scriptContent":"c2VjcmV0"}
            """)!;
        var settings = (string)o.Attributes["settings"]!;
        Assert.DoesNotContain("s3cr3t", settings);
        Assert.Contains("\"keep\":\"yes\"", settings);
        Assert.False(o.Attributes.ContainsKey("scriptContent"));
    }

    [Fact]
    public void A_long_list_keeps_its_first_items_only()
    {
        var items = string.Join(",", Enumerable.Range(0, 800).Select(i => $"\"v{i}\""));
        var o = Convert($$"""{"id":"1","many":[{{items}}]}""")!;
        Assert.Equal(GraphCollectionReader.MaxListItems, ((List<string>)o.Attributes["many"]!).Count);
    }
}
