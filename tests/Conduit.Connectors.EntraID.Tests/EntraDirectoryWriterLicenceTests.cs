using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graph;
using Xunit;

namespace Conduit.Connectors.EntraID.Tests;

/// <summary>
/// M365-LICENCE-IN-RUN-01: what the writer asks Microsoft Graph and what it sends, over the real Graph client with
/// canned answers. Nothing here reaches Microsoft.
/// </summary>
public class EntraDirectoryWriterLicenceTests
{
    private const string UserId = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    private const string Sku = "3b555118-da6a-4418-894f-7df1e2096870";
    private const string OtherSku = "061f9ace-7d42-4136-88ac-31dc755f143f";

    private sealed record Sent(string Method, string Path, string Query, string Body);

    private sealed class Recorder : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<Sent> Requests { get; } = new();
        public Recorder(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Sent(request.Method.Method, request.RequestUri!.AbsolutePath, Uri.UnescapeDataString(request.RequestUri.Query), body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static (EntraDirectoryWriter Writer, Recorder Sent) Writer(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var recorder = new Recorder(respond);
        return (EntraDirectoryWriter.OverClient(new GraphServiceClient(new HttpClient(recorder))), recorder);
    }

    [Fact]
    public async Task The_assignment_adds_one_product_and_removes_nothing()
    {
        var (writer, sent) = Writer(_ => Json("{\"id\":\"" + UserId + "\"}"));

        await writer.AssignLicenceAsync(UserId, Guid.Parse(Sku), CancellationToken.None);

        var request = Assert.Single(sent.Requests);
        Assert.Equal("POST", request.Method);
        Assert.EndsWith("/users/" + UserId + "/assignLicense", request.Path);
        using var body = JsonDocument.Parse(request.Body);
        var add = Assert.Single(body.RootElement.GetProperty("addLicenses").EnumerateArray());
        Assert.Equal(Sku, add.GetProperty("skuId").GetString());
        // Microsoft needs the list to be there; it is always empty.
        Assert.Equal(JsonValueKind.Array, body.RootElement.GetProperty("removeLicenses").ValueKind);
        Assert.Equal(0, body.RootElement.GetProperty("removeLicenses").GetArrayLength());
        Assert.Equal(new[] { "addLicenses", "removeLicenses" }, body.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_malformed_account_or_an_empty_product_id_is_refused_and_nothing_is_sent()
    {
        var (writer, sent) = Writer(_ => Json("{}"));

        var account = await Assert.ThrowsAsync<EntraWriteRejectedException>(() => writer.AssignLicenceAsync("john@example.com", Guid.Parse(Sku), CancellationToken.None));
        Assert.Equal("the account id is not a valid id.", account.Message);
        var product = await Assert.ThrowsAsync<EntraWriteRejectedException>(() => writer.AssignLicenceAsync(UserId, Guid.Empty, CancellationToken.None));
        Assert.Equal("the product id is not a valid id.", product.Message);
        Assert.Empty(sent.Requests);
    }

    [Fact]
    public async Task The_usage_location_patch_carries_the_usage_location_and_nothing_else()
    {
        var (writer, sent) = Writer(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await writer.SetUsageLocationAsync(UserId, "GB", CancellationToken.None);

        var request = Assert.Single(sent.Requests);
        Assert.Equal("PATCH", request.Method);
        Assert.EndsWith("/users/" + UserId, request.Path);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("GB", body.RootElement.GetProperty("usageLocation").GetString());
        Assert.DoesNotContain(body.RootElement.EnumerateObject(), p => p.Name is not ("usageLocation" or "@odata.type"));
    }

    [Theory]
    [InlineData("gb")]
    [InlineData("GBR")]
    [InlineData("G1")]
    [InlineData("")]
    public async Task A_usage_location_that_is_not_two_capital_letters_is_refused_and_nothing_is_sent(string usageLocation)
    {
        var (writer, sent) = Writer(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var ex = await Assert.ThrowsAsync<EntraWriteRejectedException>(() => writer.SetUsageLocationAsync(UserId, usageLocation, CancellationToken.None));

        Assert.Equal("the usage location is not a two-letter country code.", ex.Message);
        Assert.Empty(sent.Requests);
    }

    [Fact]
    public async Task The_account_read_asks_for_the_usage_location_and_the_licences_and_changes_nothing()
    {
        var (writer, sent) = Writer(_ => Json("{\"id\":\"" + UserId + "\",\"displayName\":\"John Smith\",\"userType\":\"Member\",\"usageLocation\":\"US\",\"assignedLicenses\":[{\"skuId\":\"" + Sku + "\",\"disabledPlans\":[]}]}"));

        var facts = await writer.GetAccountLicenceFactsAsync(UserId, CancellationToken.None);

        Assert.Equal("John Smith", facts!.DisplayName);
        Assert.Equal("US", facts.UsageLocation);
        Assert.Equal(new[] { Guid.Parse(Sku) }, facts.SkuIds);
        var request = Assert.Single(sent.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Contains("usageLocation", request.Query);
        Assert.Contains("assignedLicenses", request.Query);
        Assert.Contains("userType", request.Query);
        Assert.True(facts.IsMember);
    }

    [Theory]
    [InlineData("\"userType\":\"Guest\",")]
    [InlineData("\"userType\":null,")]
    [InlineData("")]
    public async Task A_guest_and_an_account_whose_kind_is_not_said_read_as_not_a_member(string userType)
    {
        var (writer, _) = Writer(_ => Json("{\"id\":\"" + UserId + "\",\"displayName\":\"Jane Doe\"," + userType + "\"usageLocation\":\"US\",\"assignedLicenses\":[]}"));

        var facts = await writer.GetAccountLicenceFactsAsync(UserId, CancellationToken.None);

        Assert.False(facts!.IsMember);
    }

    [Fact]
    public async Task An_account_with_no_usage_location_and_no_licence_reads_as_neither()
    {
        var (writer, _) = Writer(_ => Json("{\"id\":\"" + UserId + "\",\"displayName\":\"John Smith\",\"usageLocation\":null,\"assignedLicenses\":[]}"));

        var facts = await writer.GetAccountLicenceFactsAsync(UserId, CancellationToken.None);

        Assert.Null(facts!.UsageLocation);
        Assert.Empty(facts.SkuIds);
    }

    [Fact]
    public async Task An_account_that_does_not_exist_reads_as_none()
    {
        var (writer, _) = Writer(_ => Json("{\"error\":{\"code\":\"Request_ResourceNotFound\",\"message\":\"Resource does not exist.\"}}", HttpStatusCode.NotFound));

        Assert.Null(await writer.GetAccountLicenceFactsAsync(UserId, CancellationToken.None));
    }

    [Fact]
    public async Task The_products_are_read_with_their_state_and_how_many_licences_are_in_use()
    {
        var (writer, sent) = Writer(_ => Json(
            "{\"value\":["
            + "{\"skuId\":\"" + Sku + "\",\"skuPartNumber\":\"O365_BUSINESS_PREMIUM\",\"capabilityStatus\":\"Enabled\",\"consumedUnits\":4,\"prepaidUnits\":{\"enabled\":5,\"warning\":0,\"suspended\":0}},"
            + "{\"skuId\":\"" + OtherSku + "\",\"skuPartNumber\":\"INTUNE_A\",\"capabilityStatus\":\"Warning\",\"consumedUnits\":2,\"prepaidUnits\":{\"enabled\":0,\"warning\":25,\"suspended\":0}}"
            + "]}"));

        var products = await writer.GetProductsAsync(CancellationToken.None);

        Assert.Equal(2, products.Count);
        Assert.Equal(new EntraDirectoryWriter.ProductFacts(Guid.Parse(Sku), "O365_BUSINESS_PREMIUM", "Enabled", 5, 4), products[0]);
        // A subscription that has run out keeps its licences under "warning" while its grace period lasts.
        Assert.Equal(new EntraDirectoryWriter.ProductFacts(Guid.Parse(OtherSku), "INTUNE_A", "Warning", 25, 2), products[1]);
        var request = Assert.Single(sent.Requests);
        Assert.Equal("GET", request.Method);
        Assert.EndsWith("/subscribedSkus", request.Path);
    }

    [Fact]
    public async Task A_products_read_that_Microsoft_refuses_throws_so_nothing_is_assigned()
    {
        var (writer, _) = Writer(_ => Json("{\"error\":{\"code\":\"Authorization_RequestDenied\",\"message\":\"Insufficient privileges to complete the operation.\"}}", HttpStatusCode.Forbidden));

        await Assert.ThrowsAsync<Microsoft.Graph.Models.ODataErrors.ODataError>(() => writer.GetProductsAsync(CancellationToken.None));
    }
}
