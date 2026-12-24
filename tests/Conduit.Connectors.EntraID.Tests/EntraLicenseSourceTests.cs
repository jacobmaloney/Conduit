using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// Slice 2 honesty fixes on the Entra license stream:
///   (1) AssignmentSource is DERIVED from licenseAssignmentStates (Group when the
///       grant came through group-based licensing, Unknown when Graph returned no
///       states) — never a hardcoded "Direct";
///   (2) a 403 on /subscribedSkus THROWS naming the missing scope, so the run goes
///       non-green instead of yielding nothing under a green banner.
/// The 403 test drives the real GraphServiceClient over a canned HTTP handler —
/// the models are POCOs but the throw path needs the actual Kiota error mapping.
/// </summary>
public class EntraLicenseSourceTests
{
    private static readonly string SkuA = "aaaaaaaa-1111-2222-3333-444444444444";
    private static readonly string SkuB = "bbbbbbbb-1111-2222-3333-444444444444";

    private static LicenseAssignmentState State(string skuId, string? assignedByGroup, string? state = null, string? error = null) => new()
    {
        SkuId = Guid.Parse(skuId),
        AssignedByGroup = assignedByGroup,
        State = state,
        Error = error
    };

    // ─── LICENSE-GROUPS-01: the granting group, state and error ──────────────

    [Fact]
    public void Group_facts_name_the_granting_group_and_a_clean_state()
    {
        var g = EntraLicenseSource.DeriveGroupFacts(new() { State(SkuA, "group-b", "Active", "None") }, SkuA);
        Assert.Equal("group-b", g.GroupId);
        Assert.Equal("Active", g.State);
        Assert.Null(g.Error); // "None" is no error
    }

    [Fact]
    public void Group_facts_pick_the_lowest_group_id_so_reruns_agree()
    {
        var g = EntraLicenseSource.DeriveGroupFacts(new() { State(SkuA, "group-b", "Active"), State(SkuA, "group-a", "Active") }, SkuA);
        Assert.Equal("group-a", g.GroupId);
    }

    [Fact]
    public void Group_facts_report_the_worst_state_with_its_error()
    {
        var g = EntraLicenseSource.DeriveGroupFacts(new()
        {
            State(SkuA, "group-a", "Active", "None"),
            State(SkuA, "group-b", "Error", "CountViolation"),
            State(SkuA, null, "ActiveWithError", "DependencyViolation"),
        }, SkuA);
        Assert.Equal("Error", g.State);
        Assert.Equal("CountViolation", g.Error);
    }

    [Fact]
    public void Group_facts_keep_the_group_when_a_direct_grant_also_exists()
    {
        // AssignmentSource says Direct (the grant an operator can act on); the group is still named, so the direct
        // grant can be shown as redundant.
        var states = new List<LicenseAssignmentState> { State(SkuA, null, "Active"), State(SkuA, "group-a", "Active") };
        Assert.Equal("Direct", EntraLicenseSource.DeriveAssignmentSource(states, SkuA));
        Assert.Equal("group-a", EntraLicenseSource.DeriveGroupFacts(states, SkuA).GroupId);
    }

    [Fact]
    public void Group_facts_ignore_other_skus()
    {
        var g = EntraLicenseSource.DeriveGroupFacts(new() { State(SkuB, "group-a", "Error", "CountViolation") }, SkuA);
        Assert.Equal(new EntraLicenseSource.GroupFacts(null, null, null), g);
    }

    // ─── (1) AssignmentSource derivation ─────────────────────────────────────

    [Fact]
    public void Null_states_collection_is_Unknown_not_a_fabricated_Direct() =>
        Assert.Equal("Unknown", EntraLicenseSource.DeriveAssignmentSource(null, SkuA));

    [Fact]
    public void Group_assigned_sku_reports_Group()
    {
        var states = new List<LicenseAssignmentState> { State(SkuA, assignedByGroup: "group-guid") };
        Assert.Equal("Group", EntraLicenseSource.DeriveAssignmentSource(states, SkuA));
    }

    [Fact]
    public void Directly_assigned_sku_reports_Direct()
    {
        var states = new List<LicenseAssignmentState> { State(SkuA, assignedByGroup: null) };
        Assert.Equal("Direct", EntraLicenseSource.DeriveAssignmentSource(states, SkuA));
    }

    [Fact]
    public void Direct_wins_when_the_same_sku_is_granted_both_ways()
    {
        // Both a group grant and a direct grant exist for one SKU: report Direct —
        // that is the grant an operator can actually act on.
        var states = new List<LicenseAssignmentState>
        {
            State(SkuA, assignedByGroup: "group-guid"),
            State(SkuA, assignedByGroup: null)
        };
        Assert.Equal("Direct", EntraLicenseSource.DeriveAssignmentSource(states, SkuA));
    }

    [Fact]
    public void A_sku_with_no_state_entry_is_Unknown_not_borrowed_from_another_sku()
    {
        // SkuB is group-assigned; SkuA has no state entry at all → no evidence for
        // SkuA, so Unknown — neither SkuB's Group nor a fabricated Direct.
        var states = new List<LicenseAssignmentState> { State(SkuB, assignedByGroup: "group-guid") };
        Assert.Equal("Unknown", EntraLicenseSource.DeriveAssignmentSource(states, SkuA));
    }

    [Fact]
    public void Sku_match_is_case_insensitive()
    {
        var states = new List<LicenseAssignmentState> { State(SkuA, assignedByGroup: "group-guid") };
        Assert.Equal("Group", EntraLicenseSource.DeriveAssignmentSource(states, SkuA.ToUpperInvariant()));
    }

    // ─── (2) 403 on /subscribedSkus throws naming the scope ─────────────────

    private sealed class CannedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public CannedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_respond(request));
    }

    private static HttpResponseMessage Forbidden() => new(HttpStatusCode.Forbidden)
    {
        Content = new StringContent(
            "{\"error\":{\"code\":\"Authorization_RequestDenied\",\"message\":\"Insufficient privileges to complete the operation.\"}}",
            Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task A_403_on_subscribedSkus_throws_naming_the_missing_scope()
    {
        var handler = new CannedHandler(req =>
            req.RequestUri!.AbsolutePath.Contains("subscribedSkus", StringComparison.OrdinalIgnoreCase)
                ? Forbidden()
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"value\":[]}", Encoding.UTF8, "application/json")
                });

        var client = new GraphServiceClient(new HttpClient(handler));
        var source = new EntraLicenseSource(client, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in source.ReadAsync(new SyncProjectScope(), CancellationToken.None)) { }
        });

        Assert.Contains("Organization.Read.All", ex.Message);
        Assert.Contains("subscribedSkus", ex.Message);
    }

    // ─── LICENSE-ESTATE-01: a product with nothing assigned still reaches IdentityCenter ──

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task A_product_with_nothing_assigned_is_emitted_once_as_a_pool_without_a_user()
    {
        // The lab tenant: Business Basic 5/5 assigned, Intune Plan 1 trial 0/25 assigned.
        const string basic = "3b555118-da6a-4418-894f-7df1e2096870";
        const string intune = "061f9ace-7d42-4136-88ac-31dc755f143f";
        var handler = new CannedHandler(req =>
            req.RequestUri!.AbsolutePath.Contains("subscribedSkus", StringComparison.OrdinalIgnoreCase)
                ? Json($$$"""{"value":[{"skuId":"{{{basic}}}","skuPartNumber":"O365_BUSINESS_ESSENTIALS","consumedUnits":1,"prepaidUnits":{"enabled":5,"warning":0,"suspended":0}},{"skuId":"{{{intune}}}","skuPartNumber":"INTUNE_A","consumedUnits":0,"prepaidUnits":{"enabled":25,"warning":0,"suspended":0}}]}""")
                : Json($$$"""{"value":[{"id":"u1","userPrincipalName":"a@contoso.com","assignedLicenses":[{"skuId":"{{{basic}}}"}],"licenseAssignmentStates":[]}]}"""));

        var source = new EntraLicenseSource(new GraphServiceClient(new HttpClient(handler)), NullLogger.Instance);
        var rows = new List<ConnectorObject>();
        await foreach (var o in source.ReadAsync(new SyncProjectScope(), CancellationToken.None)) rows.Add(o);

        Assert.Equal(2, rows.Count);
        var assigned = Assert.Single(rows, r => (string?)r.Attributes["SkuPartNumber"] == "O365_BUSINESS_ESSENTIALS");
        Assert.Equal("u1", assigned.Attributes["UserSourceUniqueId"]);

        var poolOnly = Assert.Single(rows, r => (string?)r.Attributes["SkuPartNumber"] == "INTUNE_A");
        Assert.Equal("pool:" + intune, poolOnly.SourceId);
        Assert.Equal("25", poolOnly.Attributes["TotalUnits"]);
        Assert.False(poolOnly.Attributes.ContainsKey("UserSourceUniqueId"));
        Assert.False(poolOnly.Attributes.ContainsKey("UserPrincipalName"));
    }

    [Fact]
    public async Task A_group_granted_licence_carries_its_group_state_and_error_and_a_row_without_states_carries_none()
    {
        // LICENSE-GROUPS-01. u1 holds Business Basic through a group that ran out of seats; u2's states were not returned.
        const string basic = "3b555118-da6a-4418-894f-7df1e2096870";
        const string group = "6c1a0f3e-1111-4222-8333-944455556666";
        var handler = new CannedHandler(req =>
            req.RequestUri!.AbsolutePath.Contains("subscribedSkus", StringComparison.OrdinalIgnoreCase)
                ? Json($$$"""{"value":[{"skuId":"{{{basic}}}","skuPartNumber":"O365_BUSINESS_ESSENTIALS","consumedUnits":2,"prepaidUnits":{"enabled":5,"warning":0,"suspended":0}}]}""")
                : Json($$$"""{"value":[{"id":"u1","userPrincipalName":"a@contoso.com","assignedLicenses":[{"skuId":"{{{basic}}}"}],"licenseAssignmentStates":[{"skuId":"{{{basic}}}","assignedByGroup":"{{{group}}}","state":"Error","error":"CountViolation"}]},{"id":"u2","userPrincipalName":"b@contoso.com","assignedLicenses":[{"skuId":"{{{basic}}}"}]}]}"""));

        var source = new EntraLicenseSource(new GraphServiceClient(new HttpClient(handler)), NullLogger.Instance);
        var rows = new List<ConnectorObject>();
        await foreach (var o in source.ReadAsync(new SyncProjectScope(), CancellationToken.None)) rows.Add(o);

        var u1 = Assert.Single(rows, r => (string?)r.Attributes["UserSourceUniqueId"] == "u1");
        Assert.Equal("Group", u1.Attributes["AssignmentSource"]);
        Assert.Equal(group, u1.Attributes["SourceGroupId"]);
        Assert.Equal("Error", u1.Attributes["AssignmentState"]);
        Assert.Equal("CountViolation", u1.Attributes["AssignmentError"]);

        var u2 = Assert.Single(rows, r => (string?)r.Attributes["UserSourceUniqueId"] == "u2");
        Assert.Equal("Unknown", u2.Attributes["AssignmentSource"]);
        Assert.False(u2.Attributes.ContainsKey("SourceGroupId"));
        Assert.False(u2.Attributes.ContainsKey("AssignmentState"));
    }

    // ─── LICENSE-RENEWALS-01: trial, status and next renewal or end, per product ──

    [Fact]
    public void Subscriptions_fold_per_product_to_any_trial_the_worst_status_and_the_earliest_date()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"value":[
             {"skuId":"A","isTrial":true,"status":"Enabled","nextLifecycleDateTime":"2027-01-18T09:12:48Z"},
             {"skuId":"B","isTrial":false,"status":"Enabled","nextLifecycleDateTime":"2027-03-28T00:00:00Z"},
             {"skuId":"B","isTrial":false,"status":"Warning","nextLifecycleDateTime":"2027-02-01T00:00:00Z"},
             {"skuId":"C","isTrial":false,"status":"Enabled"}]}
            """);
        var facts = EntraLicenseSource.ParseSubscriptions(doc.RootElement);

        Assert.True(facts["A"].IsTrial);
        Assert.Equal(new DateTime(2027, 1, 18, 9, 12, 48, DateTimeKind.Utc), facts["A"].NextLifecycleAtUtc);
        Assert.False(facts["B"].IsTrial);
        Assert.Equal("Warning", facts["B"].Status);
        Assert.Equal(new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc), facts["B"].NextLifecycleAtUtc);
        Assert.Null(facts["C"].NextLifecycleAtUtc);
    }

    [Fact]
    public async Task Every_row_of_a_product_carries_its_trial_and_renewal_and_a_refusal_still_syncs_the_licences()
    {
        const string intune = "061f9ace-7d42-4136-88ac-31dc755f143f";
        HttpResponseMessage Skus() => Json($$$"""{"value":[{"skuId":"{{{intune}}}","skuPartNumber":"INTUNE_A","consumedUnits":0,"prepaidUnits":{"enabled":25,"warning":0,"suspended":0}}]}""");
        async Task<List<ConnectorObject>> Read(Func<HttpRequestMessage, HttpResponseMessage?> subs)
        {
            var handler = new CannedHandler(req =>
                req.RequestUri!.AbsolutePath.Contains("subscribedSkus", StringComparison.OrdinalIgnoreCase) ? Skus()
                : req.RequestUri!.AbsolutePath.Contains("directory/subscriptions", StringComparison.OrdinalIgnoreCase) ? subs(req)!
                : Json("""{"value":[]}"""));
            var source = new EntraLicenseSource(new GraphServiceClient(new HttpClient(handler)), NullLogger.Instance);
            var rows = new List<ConnectorObject>();
            await foreach (var o in source.ReadAsync(new SyncProjectScope(), CancellationToken.None)) rows.Add(o);
            return rows;
        }

        var row = Assert.Single(await Read(_ => Json($$$"""{"value":[{"skuId":"{{{intune}}}","isTrial":true,"status":"Enabled","nextLifecycleDateTime":"2027-01-18T09:12:48Z"}]}""")));
        Assert.Equal("true", row.Attributes["SubscriptionIsTrial"]);
        Assert.Equal("Enabled", row.Attributes["SubscriptionStatus"]);
        Assert.Equal("2027-01-18T09:12:48.0000000Z", row.Attributes["SubscriptionNextLifecycleAt"]);

        var refused = Assert.Single(await Read(_ => Forbidden()));
        Assert.False(refused.Attributes.ContainsKey("SubscriptionIsTrial"));   // the pool still syncs, without the facts
        Assert.Equal("25", refused.Attributes["TotalUnits"]);
    }
    // SERVICE-PLAN-NAMES-01: a product's service plans, so IdentityCenter can name the plan ids on a user.
    [Fact]
    public void A_products_service_plans_are_one_json_list_with_microsofts_names()
    {
        var exchange = Guid.Parse("9aaf7827-d63c-4b61-89c3-182f06f82e5c");
        var wire = EntraLicenseSource.ServicePlansWire(new List<ServicePlanInfo>
        {
            new() { ServicePlanId = exchange, ServicePlanName = "EXCHANGE_S_STANDARD", AppliesTo = "User", ProvisioningStatus = "Success" },
            new() { ServicePlanName = "NO_ID" },
        });
        Assert.Equal("[{\"id\":\"9aaf7827-d63c-4b61-89c3-182f06f82e5c\",\"name\":\"EXCHANGE_S_STANDARD\",\"appliesTo\":\"User\",\"status\":\"Success\"}]", wire);
        Assert.Null(EntraLicenseSource.ServicePlansWire(null));
        Assert.Null(EntraLicenseSource.ServicePlansWire(new List<ServicePlanInfo>()));
    }

    [Fact]
    public void The_plan_list_rides_on_the_first_row_of_a_product_only()
    {
        var pool = new EntraLicenseSource.PoolInfo("ENTERPRISEPACK", "ENTERPRISEPACK", 10, 4, 0, 0, "[{\"id\":\"x\"}]");
        var first = EntraLicenseSource.WithServicePlans(EntraLicenseSource.BuildPoolOnly(SkuA, pool), pool, firstOfProduct: true);
        var later = EntraLicenseSource.WithServicePlans(EntraLicenseSource.BuildPoolOnly(SkuA, pool), pool, firstOfProduct: false);
        Assert.Equal("[{\"id\":\"x\"}]", first.Attributes["ServicePlans"]);
        Assert.False(later.Attributes.ContainsKey("ServicePlans"));

        var none = pool with { ServicePlans = null };
        Assert.False(EntraLicenseSource.WithServicePlans(EntraLicenseSource.BuildPoolOnly(SkuA, none), none, true).Attributes.ContainsKey("ServicePlans"));
    }
}
