using System.Runtime.CompilerServices;
using System.Text.Json;
using Conduit.Readers.ActiveDirectory;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ENTRA-ATTRIBUTES-01: the read-only ReadEntraObjectAttributes verb. One Microsoft Entra object is read from
/// Microsoft Graph with every property, so the attributes page of an Entra object lists what could be set as well as
/// what the sync stored. No Graph in a unit test: the address, the shaping of the answer and what is withheld are
/// tested directly, and the executor's refusals and the reader's limits are pinned by source.
/// </summary>
public class EntraObjectAttributesReadTests
{
    private static readonly string Executor = Read("src/Conduit.Web/Services/EntraAgentObjectAttributesExecutor.cs");
    private static readonly string Reader = Read("src/Conduit.Connectors.EntraID/EntraObjectReader.cs");
    private static readonly string Poller = Read("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");

    [Theory]
    [InlineData("user", "users")]
    [InlineData("Group", "groups")]
    [InlineData("device", "devices")]
    [InlineData("application", "applications")]
    [InlineData("ServicePrincipal", "servicePrincipals")]
    public void Five_classes_are_read_each_from_its_own_collection(string objectClass, string collection)
    {
        Assert.True(CloudObjectAttributesReading.Supports(objectClass));
        Assert.Equal(collection, CloudObjectAttributesReading.CollectionOf(objectClass));
    }

    [Theory]
    [InlineData("directoryrole")]
    [InlineData("oauth2permissiongrant")]
    [InlineData("domain")]
    [InlineData("graph.organization")]
    [InlineData("users/../groups")]
    [InlineData("")]
    [InlineData(null)]
    public void Any_other_class_is_not_read_this_way(string? objectClass)
    {
        Assert.False(CloudObjectAttributesReading.Supports(objectClass));
        Assert.Null(CloudObjectAttributesReading.UrlOf(objectClass, Guid.NewGuid()));
    }

    [Fact]
    public void The_address_is_the_collection_the_id_and_the_named_properties_and_nothing_a_request_could_bend()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var user = CloudObjectAttributesReading.UrlOf("user", id)!;
        Assert.StartsWith("https://graph.microsoft.com/v1.0/users/11111111-2222-3333-4444-555555555555?$select=", user);
        Assert.Contains("onPremisesExtensionAttributes", user);
        Assert.Contains("employeeHireDate", user);
        // A user and a group come with a short default set unless every property is named; the rest come whole.
        Assert.Equal("https://graph.microsoft.com/v1.0/users/11111111-2222-3333-4444-555555555555", CloudObjectAttributesReading.UrlOf("user", id, named: false));
        Assert.Equal("https://graph.microsoft.com/v1.0/devices/11111111-2222-3333-4444-555555555555", CloudObjectAttributesReading.UrlOf("device", id));
        Assert.Equal("https://graph.microsoft.com/v1.0/servicePrincipals/11111111-2222-3333-4444-555555555555", CloudObjectAttributesReading.UrlOf("serviceprincipal", id));
        Assert.Null(CloudObjectAttributesReading.UrlOf("user", Guid.Empty));
    }

    [Fact]
    public void Properties_that_would_refuse_the_whole_read_or_hold_a_secret_are_not_asked_for()
    {
        var asked = CloudObjectAttributesReading.SelectedProperties("user").Concat(CloudObjectAttributesReading.SelectedProperties("group")).ToList();
        foreach (var left in new[] { "passwordProfile", "signInActivity", "employeeLeaveDateTime", "customSecurityAttributes", "mailboxSettings", "aboutMe", "mySite", "skills" })
            Assert.DoesNotContain(left, asked, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(asked.Count, asked.Distinct(StringComparer.OrdinalIgnoreCase).Count() + CloudObjectAttributesReading.SelectedProperties("user").Intersect(CloudObjectAttributesReading.SelectedProperties("group"), StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(asked, name => Assert.Matches("^[A-Za-z][A-Za-z0-9]*$", name));   // a name can never carry a second query option
        Assert.Empty(CloudObjectAttributesReading.SelectedProperties("device"));
    }

    [Theory]
    [InlineData("passwordProfile", true)]
    [InlineData("someSecretText", true)]
    [InlineData("passwordPolicies", false)]              // a policy name, not a password
    [InlineData("lastPasswordChangeDateTime", false)]    // a time
    [InlineData("passwordCredentials", false)]           // Graph gives a secret's name, id and dates, never its text
    [InlineData("keyCredentials", false)]
    [InlineData("displayName", false)]
    public void A_property_that_holds_a_secret_is_never_read_out(string name, bool withheld) =>
        Assert.Equal(withheld, CloudObjectAttributesReading.IsWithheld(name));

    [Fact]
    public void An_object_becomes_one_row_per_property_with_unset_ones_listed()
    {
        using var doc = JsonDocument.Parse("""
        {
          "@odata.context": "https://graph.microsoft.com/v1.0/$metadata#users/$entity",
          "displayName": "John Smith",
          "accountEnabled": true,
          "employeeId": null,
          "businessPhones": ["+1 555 0100", "+1 555 0101"],
          "otherMails": [],
          "assignedLicenses": [{"skuId":"aaaa","disabledPlans":[]}],
          "onPremisesExtensionAttributes": {"extensionAttribute1":"red","extensionAttribute2":null},
          "passwordProfile": {"forceChangePasswordNextSignIn": true},
          "passwordPolicies": "DisablePasswordExpiration",
          "manager@odata.navigationLink": "https://example.com/x"
        }
        """);
        var rows = CloudObjectAttributesReading.Rows(doc.RootElement).ToDictionary(r => r.Name);

        Assert.DoesNotContain("@odata.context", rows.Keys);
        Assert.DoesNotContain("manager@odata.navigationLink", rows.Keys);
        Assert.Equal(new[] { "John Smith" }, rows["displayName"].Values);
        Assert.Equal(new[] { "true" }, rows["accountEnabled"].Values);
        Assert.Equal(0, rows["employeeId"].Count);                    // not set: listed, with no value
        Assert.Empty(rows["employeeId"].Values);
        Assert.False(rows["employeeId"].Withheld);
        Assert.Equal(2, rows["businessPhones"].Count);
        Assert.Equal(0, rows["otherMails"].Count);
        Assert.Equal("""{"skuId":"aaaa","disabledPlans":[]}""", Assert.Single(rows["assignedLicenses"].Values));
        Assert.Contains("extensionAttribute1", Assert.Single(rows["onPremisesExtensionAttributes"].Values));
        Assert.True(rows["passwordProfile"].Withheld);                // named, counted, never read out
        Assert.Empty(rows["passwordProfile"].Values);
        Assert.Equal(new[] { "DisablePasswordExpiration" }, rows["passwordPolicies"].Values);
        Assert.Equal(rows.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase), CloudObjectAttributesReading.Rows(doc.RootElement).Select(r => r.Name));
    }

    [Fact]
    public void A_long_value_and_a_long_list_are_cut()
    {
        var many = string.Join(",", Enumerable.Range(0, ObjectAttributesReading.MaxValuesPerAttribute + 15).Select(i => "\"v" + i + "\""));
        using var doc = JsonDocument.Parse("{\"description\":\"" + new string('x', ObjectAttributesReading.MaxValueLength + 50) + "\",\"proxyAddresses\":[" + many + "],\"note\":\"a\\tb\"}");
        var rows = CloudObjectAttributesReading.Rows(doc.RootElement).ToDictionary(r => r.Name);
        Assert.Equal(ObjectAttributesReading.MaxValueLength + 3, rows["description"].Values[0].Length);
        Assert.EndsWith("...", rows["description"].Values[0]);
        Assert.Equal(ObjectAttributesReading.MaxValuesPerAttribute + 15, rows["proxyAddresses"].Count);
        Assert.Equal(ObjectAttributesReading.MaxValuesPerAttribute, rows["proxyAddresses"].Values.Count);
        Assert.Equal("a b", rows["note"].Values[0]);   // a control character would break a line of the list
    }

    [Fact]
    public void The_executor_reads_only_and_takes_nothing_from_the_request_but_the_object()
    {
        // Refusals, in order, before any credential is read.
        foreach (var refusal in new[] { "empty payload.", "payload is too large.", "malformed payload JSON.", "the request carries a field this read does not take.",
                     "sourceConnectionName is missing.", "objectGuid is missing or not a GUID.", "this kind of object is not read this way." })
            Assert.Contains(refusal, Executor);
        Assert.True(Executor.IndexOf("this kind of object is not read this way.", StringComparison.Ordinal) < Executor.IndexOf("_credentialMap.GetTenantIdByNameAsync(", StringComparison.Ordinal));
        Assert.Contains("is not a Microsoft Entra connection.", Executor);
        // The addresses are built here from the class and the id.
        Assert.Contains("CloudObjectAttributesReading.UrlOf(p.ObjectClass, objectId)!", Executor);
        // An exception's own text never leaves the job server.
        Assert.Contains("return Fail(\"the read failed (see the Conduit agent log).\");", Executor);
        Assert.DoesNotContain("ex.Message", Executor);

        // The reader makes GET requests to Graph v1.0 and nothing else.
        Assert.Contains("url.StartsWith(\"https://graph.microsoft.com/v1.0/\", StringComparison.Ordinal)", Reader);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(Reader, "GraphRead\\.GetJsonAsync\\(").Count);
        foreach (var write in new[] { "PatchAsync", "PostAsync", "DeleteAsync", "PutAsync", "Method.POST", "Method.PATCH", "Method.DELETE" })
            Assert.DoesNotContain(write, Reader);
        Assert.DoesNotContain("ex.Message", Reader);   // Graph's own message can name the tenant

        Assert.Contains("CloudObjectAttributesReading.Operation, StringComparison.OrdinalIgnoreCase", Poller);
        Assert.Contains("GetRequiredService<Conduit.Web.Services.EntraAgentObjectAttributesExecutor>()", Poller);
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace("\r\n", "\n");
}
