using System.Linq;
using System.Net;
using System.Text;
using Conduit.Connectors.AzureResourceGraph;
using Conduit.Core.SyncModels;
using Conduit.Sync.Connectors;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Connectors.AzureResourceGraph.Tests;

/// <summary>
/// Unit tests for the Azure Resource Graph connector. No network: a stub
/// HttpMessageHandler serves canned ARG responses, and the page loop is driven
/// through the internal EnumeratePagesAsync seam (so no CredentialProtector /
/// real token is needed).
/// </summary>
public class AzureResourceGraphSourceTests
{
    private static AzureResourceGraphSource NewSource(HttpMessageHandler handler) =>
        new(Guid.NewGuid(), protector: null!, NullLogger<AzureResourceGraphSource>.Instance, handler);

    private static async Task<List<ConnectorObject>> DrainAsync(
        AzureResourceGraphSource source, HttpClient http, string kql,
        string objectClass, SyncProjectScope? scope = null)
    {
        var list = new List<ConnectorObject>();
        await foreach (var o in source.EnumeratePagesAsync(
            http, "fake-token", kql, scope ?? new SyncProjectScope(),
            Array.Empty<string>(), Array.Empty<string>(), objectClass, CancellationToken.None))
        {
            list.Add(o);
        }
        return list;
    }

    // ─── IsArmHost guard ────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://management.azure.com/providers/Microsoft.ResourceGraph/resources?api-version=2021-03-01", true)]
    [InlineData("https://MANAGEMENT.AZURE.COM/providers/Microsoft.ResourceGraph/resources", true)]
    [InlineData("https://management.azure.com.evil.com/providers/x", false)]
    [InlineData("https://evilmanagement.azure.com/providers/x", false)]
    [InlineData("https://graph.microsoft.com/v1.0/users", false)]
    [InlineData("https://management.usgovcloudapi.net/providers/x", false)]
    [InlineData("https://management.chinacloudapi.cn/providers/x", false)]
    [InlineData("http://management.azure.com/providers/x", false)]
    public void IsArmHost_only_accepts_commercial_arm_over_https(string url, bool expected)
    {
        Assert.Equal(expected, ArgHttp.IsArmHost(new Uri(url)));
    }

    // ─── static KQL guards ──────────────────────────────────────────────────

    [Fact]
    public void Subscriptions_kql_is_the_expected_constant()
    {
        Assert.Equal(
            "ResourceContainers | where type =~ 'microsoft.resources/subscriptions' | project id, name, subscriptionId, tenantId, properties",
            AzureResourceGraphSource.SubscriptionsKql);
    }

    [Fact]
    public void Resources_kql_is_the_expected_constant()
    {
        Assert.Equal(
            "Resources | extend properties = bag_remove_keys(properties, dynamic(['pfxBlob','password','cerBlob','siteConfig'])) "
            + "| project id, name, type, kind, location, subscriptionId, resourceGroup, sku, tags, identity, properties",
            AzureResourceGraphSource.ResourcesKql);
    }

    // AZURE-IDENTITY-CERT-01: every secret property name is removed in the query itself, so it never leaves Azure.
    [Fact]
    public void Every_certificate_secret_is_removed_inside_the_query()
    {
        foreach (var name in AzureResourceGraphSource.SecretPropertyNames)
            Assert.Contains("'" + name + "'", AzureResourceGraphSource.ResourcesKql);
        Assert.StartsWith("Resources | extend properties = bag_remove_keys(properties, ", AzureResourceGraphSource.ResourcesKql);
    }

    // ─── security settings (AZURE-SECURITY-SETTINGS-01) ─────────────────────

    [Fact]
    public async Task A_sql_server_says_how_it_is_reached_and_who_administers_it()
    {
        const string page = """
        { "data": [ { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Sql/servers/sql1", "name": "sql1", "type": "microsoft.sql/servers",
            "properties": { "publicNetworkAccess": "Enabled", "minimalTlsVersion": "1.2", "privateEndpointConnections": [],
                            "administratorLogin": "sqladmin",
                            "administrators": { "administratorType": "ActiveDirectory", "login": "dba@example.com", "principalType": "User",
                                                "sid": "55555555-5555-5555-5555-555555555555", "azureADOnlyAuthentication": true } } } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql, AzureResourceGraphSource.ResourceClass));
        Assert.Equal("Enabled", o.Attributes["publicNetworkAccess"]);
        Assert.Equal("TLS 1.2", o.Attributes["minimumTlsVersion"]);
        Assert.Equal("0", o.Attributes["privateEndpointCount"]);
        Assert.Equal("sqladmin", o.Attributes["sqlAdminLogin"]);
        Assert.Equal("55555555-5555-5555-5555-555555555555", o.Attributes["entraAdminId"]);
        Assert.Equal("dba@example.com", o.Attributes["entraAdminLogin"]);
        Assert.Equal("User", o.Attributes["entraAdminType"]);
        Assert.Equal(true, o.Attributes["entraOnlyAuthentication"]);
        Assert.False(o.Attributes.ContainsKey("allowSharedKeyAccess"));   // a storage setting, not a SQL one
    }

    [Fact]
    public async Task A_storage_account_with_no_shared_key_setting_allows_shared_keys_and_names_its_oldest_key()
    {
        const string page = """
        { "data": [ { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Storage/storageAccounts/st1", "name": "st1", "type": "microsoft.storage/storageaccounts",
            "properties": { "minimumTlsVersion": "TLS1_2", "supportsHttpsTrafficOnly": true, "allowBlobPublicAccess": false,
                            "allowCrossTenantReplication": false, "networkAcls": { "defaultAction": "Allow" },
                            "keyCreationTime": { "key1": "2026-08-29T07:18:22.19Z", "key2": "2026-10-01T00:00:00Z" } } } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql, AzureResourceGraphSource.ResourceClass));
        Assert.Equal("TLS 1.2", o.Attributes["minimumTlsVersion"]);
        Assert.Equal(true, o.Attributes["httpsOnly"]);
        Assert.Equal(false, o.Attributes["allowBlobPublicAccess"]);
        Assert.Equal(true, o.Attributes["allowSharedKeyAccess"]);          // unset means Azure allows them
        Assert.Equal(false, o.Attributes["allowCrossTenantReplication"]);
        Assert.Equal("Allow", o.Attributes["networkDefaultAction"]);
        Assert.Equal("2026-08-29T07:18:22Z", o.Attributes["accessKeyOldestCreated"]);
        Assert.False(o.Attributes.ContainsKey("publicNetworkAccess"));     // not reported: left out, never guessed
    }

    [Fact]
    public async Task A_storage_account_that_turned_shared_keys_off_says_so()
    {
        const string page = """
        { "data": [ { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Storage/storageAccounts/st2", "name": "st2", "type": "microsoft.storage/storageaccounts",
            "properties": { "allowSharedKeyAccess": false, "publicNetworkAccess": "Disabled" } } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql, AzureResourceGraphSource.ResourceClass));
        Assert.Equal(false, o.Attributes["allowSharedKeyAccess"]);
        Assert.Equal("Disabled", o.Attributes["publicNetworkAccess"]);
    }

    [Theory]
    [InlineData("1.2", "TLS 1.2")]
    [InlineData("TLS1_2", "TLS 1.2")]
    [InlineData("TLS1_0", "TLS 1.0")]
    [InlineData("None", "None")]
    [InlineData(" ", null)]
    public void Tls_versions_read_the_same_whatever_the_resource_calls_them(string raw, string? expected) =>
        Assert.Equal(expected, AzureResourceGraphSource.TlsVersion(raw));

    [Fact]
    public async Task A_web_app_names_its_managed_identity_and_host_names()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/sites/app1",
            "name": "app1", "type": "microsoft.web/sites", "kind": "app",
            "identity": { "type": "SystemAssigned, UserAssigned", "principalId": "11111111-1111-1111-1111-111111111111",
                          "userAssignedIdentities": {
                              "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/zeta": {},
                              "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/alpha": {} } },
            "properties": { "hostNames": [ "www.example.com", "example.com", "WWW.example.com" ] }
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql,
            AzureResourceGraphSource.ResourceClass));

        Assert.Equal("app", o.Attributes["kind"]);
        Assert.Equal("SystemAssigned, UserAssigned", o.Attributes["identityType"]);
        Assert.Equal("11111111-1111-1111-1111-111111111111", o.Attributes["identityPrincipalId"]);
        Assert.Equal("alpha; zeta", o.Attributes["userAssignedIdentities"]);
        Assert.Equal("2", o.Attributes["userAssignedIdentityCount"]);
        Assert.Equal("www.example.com; example.com", o.Attributes["hostNames"]);
    }

    [Fact]
    public async Task A_resource_whose_identity_is_None_says_nothing_about_one()
    {
        const string page = """
        { "data": [ { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Communication/communicationServices/c1",
            "name": "c1", "type": "microsoft.communication/communicationservices", "identity": { "type": "None" }, "properties": {} } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql,
            AzureResourceGraphSource.ResourceClass));
        Assert.False(o.Attributes.ContainsKey("identityType"));
        Assert.False(o.Attributes.ContainsKey("identityPrincipalId"));
    }

    [Fact]
    public async Task A_user_assigned_identity_names_its_own_principal()
    {
        const string page = """
        { "data": [ { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/alpha",
            "name": "alpha", "type": "microsoft.managedidentity/userassignedidentities",
            "properties": { "principalId": "22222222-2222-2222-2222-222222222222", "clientId": "33333333-3333-3333-3333-333333333333",
                            "tenantId": "44444444-4444-4444-4444-444444444444" } } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql,
            AzureResourceGraphSource.ResourceClass));
        Assert.Equal("User-assigned identity", o.Attributes["identityType"]);
        Assert.Equal("22222222-2222-2222-2222-222222222222", o.Attributes["identityPrincipalId"]);
        Assert.Equal("33333333-3333-3333-3333-333333333333", o.Attributes["identityClientId"]);
    }

    [Fact]
    public async Task A_certificate_gives_its_dates_and_issuer_and_never_its_file_or_password()
    {
        // Even if Azure sent them anyway, the job server reads none of the secret properties.
        const string page = """
        { "data": [ { "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/certificates/c1",
            "name": "c1", "type": "microsoft.web/certificates",
            "properties": { "subjectName": "www.example.com", "hostNames": [ "www.example.com" ], "issuer": "Example CA",
                            "issueDate": "2026-06-15T00:00:00Z", "expirationDate": "2027-06-15T23:59:59Z", "thumbprint": "ABC123",
                            "pfxBlob": "SECRET-FILE", "password": "SECRET-PASSWORD", "cerBlob": "SECRET-CER" } } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql,
            AzureResourceGraphSource.ResourceClass));
        Assert.Equal("www.example.com", o.Attributes["certificateSubject"]);
        Assert.Equal("Example CA", o.Attributes["certificateIssuer"]);
        Assert.Equal("2026-06-15T00:00:00Z", o.Attributes["certificateIssued"]);
        Assert.Equal("2027-06-15T23:59:59Z", o.Attributes["certificateExpires"]);
        Assert.Equal("ABC123", o.Attributes["certificateThumbprint"]);
        Assert.DoesNotContain(o.Attributes.Values, v => v is string t && t.Contains("SECRET"));
    }

    [Fact]
    public void Kql_constants_contain_no_interpolation_holes()
    {
        Assert.DoesNotContain("{", AzureResourceGraphSource.SubscriptionsKql);
        Assert.DoesNotContain("}", AzureResourceGraphSource.SubscriptionsKql);
        Assert.DoesNotContain("{", AzureResourceGraphSource.ResourcesKql);
        Assert.DoesNotContain("}", AzureResourceGraphSource.ResourcesKql);
        Assert.DoesNotContain("{", AzureResourceGraphSource.RoleAssignmentsKql);
        Assert.DoesNotContain("}", AzureResourceGraphSource.RoleAssignmentsKql);
    }

    // ─── role assignments (AZURE-ACCESS-01) ─────────────────────────────────

    [Fact]
    public void Role_assignments_join_role_names_on_the_definition_guid_not_the_full_id()
    {
        // A built-in role's definition sits at the tenant root, while an assignment names it under its
        // subscription: the full ids never match, the last segment always does.
        var kql = AzureResourceGraphSource.RoleAssignmentsKql;
        Assert.StartsWith("AuthorizationResources | where type =~ 'microsoft.authorization/roleassignments'", kql);
        Assert.Contains("join kind=leftouter", kql);
        Assert.Contains("on roleDefinitionGuid", kql);
        Assert.DoesNotContain("on roleDefinitionId", kql);
    }

    [Fact]
    public async Task Role_assignment_row_names_the_role_the_holder_and_where_it_applies()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/s1/providers/Microsoft.Authorization/roleAssignments/ra1",
            "subscriptionId": "s1",
            "principalId": "9a8b7c6d-0000-1111-2222-333344445555",
            "principalType": "User",
            "scope": "/subscriptions/s1/resourceGroups/payroll",
            "roleDefinitionId": "/subscriptions/s1/providers/microsoft.authorization/roledefinitions/8e3af657-a8ff-443c-a75c-2fe8c4bcb635",
            "roleName": "Owner",
            "roleType": "BuiltInRole",
            "createdOn": "2026-04-01T10:00:00.0000000Z"
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var rows = await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.RoleAssignmentsKql,
            AzureResourceGraphSource.RoleAssignmentClass);

        var o = Assert.Single(rows);
        Assert.Equal("azureroleassignment", o.ObjectClass);
        Assert.Equal("/subscriptions/s1/providers/Microsoft.Authorization/roleAssignments/ra1", o.SourceId);
        Assert.Equal("Owner on /subscriptions/s1/resourceGroups/payroll", o.Attributes["displayName"]);
        Assert.Equal("Owner", o.Attributes["roleName"]);
        Assert.Equal("BuiltInRole", o.Attributes["roleType"]);
        Assert.Equal("9a8b7c6d-0000-1111-2222-333344445555", o.Attributes["principalId"]);
        Assert.Equal("User", o.Attributes["principalType"]);
        Assert.Equal("Resource group", o.Attributes["scopeLevel"]);
        Assert.Equal("s1", o.Attributes["subscriptionId"]);
    }

    [Fact]
    public async Task Role_assignment_whose_role_did_not_join_still_emits_and_says_so()
    {
        const string page = """
        { "data": [ { "id": "/ra/2", "principalId": "p", "scope": "/subscriptions/s1" } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.RoleAssignmentsKql,
            AzureResourceGraphSource.RoleAssignmentClass));

        Assert.Equal("Unknown role on /subscriptions/s1", o.Attributes["displayName"]);
        Assert.False(o.Attributes.ContainsKey("roleName"));
        Assert.Equal("Subscription", o.Attributes["scopeLevel"]);
    }

    [Theory]
    [InlineData("/", "Root")]
    [InlineData("/providers/Microsoft.Management/managementGroups/contoso", "Management group")]
    [InlineData("/subscriptions/s1", "Subscription")]
    [InlineData("/subscriptions/s1/resourceGroups/rg", "Resource group")]
    [InlineData("/subscriptions/s1/resourceGroups/rg/providers/Microsoft.Sql/servers/sql1", "Resource")]
    [InlineData(null, null)]
    public void ScopeLevel_reads_the_narrowest_level_named(string? scope, string? expected)
    {
        Assert.Equal(expected, AzureResourceGraphSource.ScopeLevel(scope));
    }

    // ─── SQL licensing on VMs and Arc (AZURE-ACCESS-01) ─────────────────────

    [Fact]
    public async Task Sql_vm_license_and_edition_are_read_from_their_own_properties()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.SqlVirtualMachine/sqlVirtualMachines/sqlvm1",
            "name": "sqlvm1",
            "type": "microsoft.sqlvirtualmachine/sqlvirtualmachines",
            "properties": { "sqlServerLicenseType": "AHUB", "sqlImageSku": "Enterprise" }
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql,
            AzureResourceGraphSource.ResourceClass));

        Assert.Equal("AHUB", o.Attributes["licenseType"]);
        Assert.Equal(true, o.Attributes["azureHybridBenefit"]);
        Assert.Equal("Enterprise", o.Attributes["sqlEdition"]);
    }

    [Fact]
    public async Task Arc_sql_server_license_edition_and_cores_are_read()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.AzureArcData/sqlServerInstances/HOST01",
            "name": "HOST01",
            "type": "microsoft.azurearcdata/sqlserverinstances",
            "properties": { "licenseType": "Paid", "edition": "Standard", "vCore": "8" }
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var o = Assert.Single(await DrainAsync(NewSource(handler), http, AzureResourceGraphSource.ResourcesKql,
            AzureResourceGraphSource.ResourceClass));

        Assert.Equal("Paid", o.Attributes["licenseType"]);
        Assert.Equal("Standard", o.Attributes["sqlEdition"]);
        Assert.Equal("8", o.Attributes["vCores"]);
    }

    // ─── skipToken paging ───────────────────────────────────────────────────

    [Fact]
    public async Task Paging_follows_skipToken_then_stops()
    {
        const string page1 = """
        { "data": [ { "id": "/subs/a", "name": "A" } ], "$skipToken": "TOK2" }
        """;
        const string page2 = """
        { "data": [ { "id": "/subs/b", "name": "B" } ] }
        """;

        var handler = new StubHandler(req =>
        {
            // Assert every request targets the ARM host with a bearer token.
            Assert.Equal("management.azure.com", req.RequestUri!.Host);
            Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return body.Contains("TOK2") ? Json(page2) : Json(page1);
        });

        using var http = new HttpClient(handler);
        var source = NewSource(handler);
        var rows = await DrainAsync(source, http, AzureResourceGraphSource.SubscriptionsKql, AzureResourceGraphSource.SubscriptionClass);

        Assert.Equal(2, rows.Count);
        Assert.Equal("/subs/a", rows[0].SourceId);
        Assert.Equal("/subs/b", rows[1].SourceId);
        Assert.Equal(2, handler.CallCount);
    }

    // ─── resource-row mapping + AHB ─────────────────────────────────────────

    [Fact]
    public async Task Vm_with_windows_server_license_maps_hybrid_benefit_true()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm1",
            "name": "vm1",
            "type": "microsoft.compute/virtualmachines",
            "location": "eastus",
            "subscriptionId": "s",
            "resourceGroup": "rg",
            "sku": { "name": "Standard_D2s_v3" },
            "tags": { "env": "prod", "owner": "team" },
            "properties": { "licenseType": "Windows_Server", "hardwareProfile": { "vmSize": "Standard_D2s_v3" } }
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var source = NewSource(handler);
        var rows = await DrainAsync(source, http, AzureResourceGraphSource.ResourcesKql, AzureResourceGraphSource.ResourceClass);

        var o = Assert.Single(rows);
        Assert.Equal("/subscriptions/s/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm1", o.SourceId);
        Assert.Equal("azureresource", o.ObjectClass);
        Assert.Equal("vm1", o.Attributes["name"]);
        Assert.Equal("microsoft.compute/virtualmachines", o.Attributes["resourceType"]);
        Assert.Equal("Windows_Server", o.Attributes["licenseType"]);
        Assert.Equal(true, o.Attributes["azureHybridBenefit"]);
        Assert.Equal("Standard_D2s_v3", o.Attributes["sku"]);
        Assert.Equal("Standard_D2s_v3", o.Attributes["size"]);
        Assert.Equal("env=prod;owner=team", o.Attributes["tags"]);
    }

    [Fact]
    public async Task Payg_license_included_maps_hybrid_benefit_false()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/s/.../sqldb1", "name": "sqldb1",
            "type": "microsoft.sql/servers/databases",
            "properties": { "licenseType": "LicenseIncluded" }
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var source = NewSource(handler);
        var rows = await DrainAsync(source, http, AzureResourceGraphSource.ResourcesKql, AzureResourceGraphSource.ResourceClass);

        var o = Assert.Single(rows);
        Assert.Equal("LicenseIncluded", o.Attributes["licenseType"]);
        Assert.Equal(false, o.Attributes["azureHybridBenefit"]);
    }

    [Fact]
    public async Task Resource_without_licenseType_omits_hybrid_benefit()
    {
        const string page = """
        { "data": [ { "id": "/r/x", "name": "x", "type": "microsoft.storage/storageaccounts", "properties": {} } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var source = NewSource(handler);
        var rows = await DrainAsync(source, http, AzureResourceGraphSource.ResourcesKql, AzureResourceGraphSource.ResourceClass);

        var o = Assert.Single(rows);
        Assert.False(o.Attributes.ContainsKey("licenseType"));
        Assert.False(o.Attributes.ContainsKey("azureHybridBenefit"));
    }

    [Theory]
    [InlineData("Windows_Server", true)]
    [InlineData("Windows_Client", true)]
    [InlineData("BasePrice", true)]
    [InlineData("AHUB", true)]
    [InlineData("BYOL", true)]
    [InlineData("LicenseIncluded", false)]
    [InlineData("PayAsYouGo", false)]
    public void IsHybridBenefit_classifies_markers(string licenseType, bool expected)
    {
        Assert.Equal(expected, AzureResourceGraphSource.IsHybridBenefit(licenseType));
    }

    // ─── subscription mapping ───────────────────────────────────────────────

    [Fact]
    public async Task Subscription_row_maps_state_from_properties()
    {
        const string page = """
        { "data": [ {
            "id": "/subscriptions/abc", "name": "Prod Sub",
            "subscriptionId": "abc", "tenantId": "t",
            "properties": { "state": "Enabled" }
        } ] }
        """;
        var handler = new StubHandler(_ => Json(page));
        using var http = new HttpClient(handler);
        var source = NewSource(handler);
        var rows = await DrainAsync(source, http, AzureResourceGraphSource.SubscriptionsKql, AzureResourceGraphSource.SubscriptionClass);

        var o = Assert.Single(rows);
        Assert.Equal("/subscriptions/abc", o.SourceId);
        Assert.Equal("azuresubscription", o.ObjectClass);
        Assert.Equal("Prod Sub", o.Attributes["displayName"]);
        Assert.Equal("abc", o.Attributes["subscriptionId"]);
        Assert.Equal("Enabled", o.Attributes["state"]);
    }

    // ─── ScopeFilter GUID validation ────────────────────────────────────────

    [Fact]
    public void ScopeFilter_valid_guid_is_added_as_subscription()
    {
        var source = NewSource(new StubHandler(_ => Json("{}")));
        var guid = "11111111-1111-1111-1111-111111111111";
        var (subs, mgmt) = source.ParseScopeFilter(guid);
        Assert.Single(subs);
        Assert.Equal(guid, subs[0]);
        Assert.Empty(mgmt);
    }

    [Fact]
    public void ScopeFilter_non_guid_garbage_is_rejected_not_added_to_subscriptions()
    {
        var source = NewSource(new StubHandler(_ => Json("{}")));
        // contains characters illegal in both a GUID and a management-group id
        var (subs, mgmt) = source.ParseScopeFilter("not a guid!; drop table");
        Assert.Empty(subs);
        Assert.Empty(mgmt);
    }

    [Fact]
    public void ScopeFilter_mixed_keeps_guid_routes_name_as_management_group()
    {
        var source = NewSource(new StubHandler(_ => Json("{}")));
        var guid = "22222222-2222-2222-2222-222222222222";
        var (subs, mgmt) = source.ParseScopeFilter($"{guid}, my-mgmt-group");
        Assert.Single(subs);
        Assert.Equal(guid, subs[0]);
        Assert.Single(mgmt);
        Assert.Equal("my-mgmt-group", mgmt[0]);
    }

    // ─── request body: scope is in arrays, never concatenated into KQL ──────

    [Fact]
    public void BuildRequestBody_puts_subscriptions_in_array_and_leaves_kql_verbatim()
    {
        var guid = "33333333-3333-3333-3333-333333333333";
        var body = AzureResourceGraphSource.BuildRequestBody(
            AzureResourceGraphSource.ResourcesKql, new[] { guid }, Array.Empty<string>(), skipToken: null, top: 1000);

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(AzureResourceGraphSource.ResourcesKql, doc.RootElement.GetProperty("query").GetString());
        var subs = doc.RootElement.GetProperty("subscriptions");
        Assert.Equal(guid, subs[0].GetString());
        Assert.Equal("objectArray", doc.RootElement.GetProperty("options").GetProperty("resultFormat").GetString());
        // GUID never appears inside the query text.
        Assert.DoesNotContain(guid, doc.RootElement.GetProperty("query").GetString());
    }

    // ─── dispatch: unknown class yields nothing ─────────────────────────────

    [Fact]
    public async Task ReadAsync_unknown_class_yields_nothing()
    {
        // Unknown class returns before any credential / network access.
        var source = NewSource(new StubHandler(_ => Json("{}")));
        var list = new List<ConnectorObject>();
        await foreach (var o in source.ReadAsync("notARealClass", new SyncProjectScope(), CancellationToken.None))
            list.Add(o);
        Assert.Empty(list);
    }

    // ─── helpers ────────────────────────────────────────────────────────────

    // ─── costs (AZURE-COST-01) ──────────────────────────────────────────────

    private const string SubA = "11111111-1111-1111-1111-111111111111";
    private const string SubB = "22222222-2222-2222-2222-222222222222";

    private static async Task<List<ConnectorObject>> DrainCostsAsync(AzureResourceGraphSource source, HttpClient http, DateTime now)
    {
        var list = new List<ConnectorObject>();
        await foreach (var o in source.EnumerateCostsAsync(http, "fake-token", new SyncProjectScope(),
            Array.Empty<string>(), Array.Empty<string>(), now, CancellationToken.None))
            list.Add(o);
        return list;
    }

    private static string SubscriptionsPage(params string[] ids) =>
        "{ \"data\": [" + string.Join(",", ids.Select(id =>
            $"{{ \"id\": \"/subscriptions/{id}\", \"name\": \"s\", \"subscriptionId\": \"{id}\" }}")) + "] }";

    private static string CostPage(string rowsJson, string? nextLink = null) =>
        "{ \"properties\": { " + (nextLink is null ? "" : $"\"nextLink\": \"{nextLink}\", ")
        + "\"columns\": [ {\"name\":\"Cost\",\"type\":\"Number\"}, {\"name\":\"ResourceId\",\"type\":\"String\"}, {\"name\":\"Currency\",\"type\":\"String\"} ], "
        + "\"rows\": " + rowsJson + " } }";

    [Fact]
    public async Task Costs_are_read_per_resource_for_last_month_and_this_month_to_date()
    {
        var vm = $"/subscriptions/{SubA}/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/VM1";
        var bodies = new List<string>();
        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (url.Contains("ResourceGraph")) return Json(SubscriptionsPage(SubA));
            Assert.Contains($"/subscriptions/{SubA}/providers/Microsoft.CostManagement/query", url);
            bodies.Add(body);
            return body.Contains("\"timeframe\":\"Custom\"")
                ? Json(CostPage($"[[ 123.456, \"{vm}\", \"USD\" ]]"))
                : Json(CostPage($"[[ 40.1, \"{vm}\", \"USD\" ]]"));
        });
        using var http = new HttpClient(handler);
        var rows = await DrainCostsAsync(NewSource(handler), http, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(2, rows.Count);
        var last = rows.Single(r => (string)r.Attributes["month"]! == "2026-11");
        Assert.Equal("azurecost", last.ObjectClass);
        Assert.Equal($"{vm.ToLowerInvariant()}|2026-11", last.SourceId);
        Assert.Equal(vm, last.Attributes["resourceId"]);          // the resource's own id, as the inventory row has it
        Assert.Equal("VM1 2026-11", last.Attributes["displayName"]);
        Assert.Equal("123.46", last.Attributes["cost"]);
        Assert.Equal("USD", last.Attributes["currency"]);
        Assert.Equal("Last month", last.Attributes["period"]);
        var mtd = rows.Single(r => (string)r.Attributes["month"]! == "2026-12");
        Assert.Equal("40.1", mtd.Attributes["cost"]);
        Assert.Equal("Month to date", mtd.Attributes["period"]);

        Assert.All(bodies, b => Assert.Contains("\"type\":\"ActualCost\"", b));
        Assert.All(bodies, b => Assert.Contains("\"name\":\"ResourceId\"", b));
        // Cost Management answers 400 to "TheLastMonth"; last month goes as November's exact range.
        Assert.All(bodies, b => Assert.DoesNotContain("TheLastMonth", b));
        Assert.Contains(bodies, b => b.Contains("\"timePeriod\":{\"from\":\"2026-11-01T00:00:00Z\",\"to\":\"2026-11-30T23:59:59Z\"}"));
        Assert.Contains(bodies, b => b.Contains("\"timeframe\":\"MonthToDate\""));
    }

    [Fact]
    public void Last_month_in_January_is_the_previous_December()
    {
        var body = AzureResourceGraphSource.BuildCostQueryBody(
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(-1));
        Assert.Contains("\"from\":\"2026-12-01T00:00:00Z\",\"to\":\"2026-12-31T23:59:59Z\"", body);
        using var doc = System.Text.Json.JsonDocument.Parse(body);   // the hand-built body is valid JSON
        Assert.Equal("Custom", doc.RootElement.GetProperty("timeframe").GetString());
    }

    // AZURE-COST-THROTTLE-01: Cost Management's 429 carries no Retry-After, only its own per-quota wait headers.
    [Fact]
    public void A_cost_management_429_waits_as_long_as_its_longest_quota_header_says()
    {
        using var r = new HttpResponseMessage((HttpStatusCode)429);
        r.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-clienttype-retry-after", "30");
        r.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-entity-retry-after", "12");
        r.Headers.TryAddWithoutValidation("x-ms-ratelimit-remaining-microsoft.costmanagement-tenant-requests", "DefaultQuota:19");
        Assert.Equal(TimeSpan.FromSeconds(30), AzureResourceGraphSource.ResolveRetryAfter(r));
    }

    [Fact]
    public void A_standard_retry_after_wins_and_every_wait_stays_within_a_minute()
    {
        using var standard = new HttpResponseMessage((HttpStatusCode)429);
        standard.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        standard.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-clienttype-retry-after", "30");
        Assert.Equal(TimeSpan.FromSeconds(7), AzureResourceGraphSource.ResolveRetryAfter(standard));

        using var huge = new HttpResponseMessage((HttpStatusCode)429);
        huge.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "86400");
        Assert.Equal(TimeSpan.FromSeconds(60), AzureResourceGraphSource.ResolveRetryAfter(huge));

        using var junk = new HttpResponseMessage((HttpStatusCode)429);
        junk.Headers.TryAddWithoutValidation("x-ms-ratelimit-microsoft.costmanagement-qpu-retry-after", "soon");
        Assert.Equal(TimeSpan.FromSeconds(5), AzureResourceGraphSource.ResolveRetryAfter(junk));
    }

    [Fact]
    public async Task A_subscription_without_cost_access_is_skipped_and_the_next_is_still_read()
    {
        var vm = $"/subscriptions/{SubB}/resourceGroups/rg/providers/Microsoft.Web/sites/app1";
        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("ResourceGraph")) return Json(SubscriptionsPage(SubA, SubB));
            if (url.Contains(SubA)) return new HttpResponseMessage(HttpStatusCode.Forbidden);
            return Json(CostPage($"[[ 5, \"{vm}\", \"EUR\" ]]"));
        });
        using var http = new HttpClient(handler);
        var rows = await DrainCostsAsync(NewSource(handler), http, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(2, rows.Count);                               // two months of subscription B
        Assert.All(rows, r => Assert.Equal(SubB, r.Attributes["subscriptionId"]));
        Assert.All(rows, r => Assert.Equal("EUR", r.Attributes["currency"]));
    }

    [Fact]
    public async Task Cost_pages_follow_nextLink_on_the_ARM_host_only()
    {
        var next = $"https://management.azure.com/subscriptions/{SubA}/providers/Microsoft.CostManagement/query?api-version=2023-11-01&$skiptoken=P2";
        var handler = new StubHandler(req =>
        {
            Assert.Equal("management.azure.com", req.RequestUri!.Host);
            var url = req.RequestUri!.ToString();
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (url.Contains("ResourceGraph")) return Json(SubscriptionsPage(SubA));
            if (!body.Contains("\"timeframe\":\"Custom\"")) return Json(CostPage("[]"));
            return url.Contains("skiptoken")
                ? Json(CostPage("[[ 2, \"/subscriptions/x/resourceGroups/rg/providers/p/t/b\", \"USD\" ]]"))
                : Json(CostPage("[[ 1, \"/subscriptions/x/resourceGroups/rg/providers/p/t/a\", \"USD\" ]]", next));
        });
        using var http = new HttpClient(handler);
        var rows = await DrainCostsAsync(NewSource(handler), http, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new[] { "a 2026-11", "b 2026-11" }, rows.Select(r => (string)r.Attributes["displayName"]!));
    }

    [Fact]
    public async Task A_nextLink_to_another_host_is_refused_before_the_token_is_sent()
    {
        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("ResourceGraph")) return Json(SubscriptionsPage(SubA));
            return Json(CostPage("[[ 1, \"/subscriptions/x/r/a\", \"USD\" ]]", "https://evil.example.com/steal"));
        });
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DrainCostsAsync(NewSource(handler), http, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Contains("non-ARM host", ex.Message);
    }

    [Fact]
    public void Charges_not_tied_to_a_resource_are_kept_under_the_subscription()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(CostPage("[[ 9.999, \"\", \"USD\" ]]"));
        var o = Assert.Single(AzureResourceGraphSource.ParseCostRows(doc.RootElement, SubA, new DateTime(2026, 11, 1), "Last month"));
        Assert.Equal($"/subscriptions/{SubA}", o.Attributes["resourceId"]);
        Assert.Equal("10.00", o.Attributes["cost"]);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int CallCount { get; private set; }

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }
}
