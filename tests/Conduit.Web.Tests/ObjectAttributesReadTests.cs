using System.Runtime.CompilerServices;
using Conduit.Readers.ActiveDirectory;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ATTRIBUTE-EDITOR-01 (Jacob 2026-12-22: the attributes page of any object lists every attribute): the read-only
/// ReadObjectAttributes verb. No LDAP in a unit test, so what is withheld and how a value is worded are tested
/// directly and the executor's refusals are pinned by source.
/// </summary>
public class ObjectAttributesReadTests
{
    private static readonly string Executor = Read("src/Conduit.Web/Services/AdAgentObjectAttributesExecutor.cs");
    private static readonly string Sink = Read("src/Conduit.Connectors.ActiveDirectory/ActiveDirectorySink.cs");

    [Theory]
    [InlineData("unicodePwd", true)]
    [InlineData("userPassword", true)]
    [InlineData("unixUserPassword", true)]
    [InlineData("ms-Mcs-AdmPwd", true)]
    [InlineData("msLAPS-Password", true)]
    [InlineData("msLAPS-EncryptedPassword", true)]
    [InlineData("msDS-ManagedPassword", true)]
    [InlineData("msFVE-RecoveryPassword", true)]
    [InlineData("supplementalCredentials", true)]
    [InlineData("trustAuthIncoming", true)]
    [InlineData("msDS-KeyCredentialLink", true)]
    [InlineData("someVendorPasswordField", true)]     // a name this list does not know says password: withheld
    [InlineData("applicationSecret", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("pwdLastSet", false)]
    [InlineData("badPwdCount", false)]
    [InlineData("badPasswordTime", false)]
    [InlineData("msDS-MinimumPasswordLength", false)]
    [InlineData("msLAPS-PasswordExpirationTime", false)]
    [InlineData("proxyAddresses", false)]
    [InlineData("displayName", false)]
    public void An_attribute_that_holds_a_secret_is_never_read_out(string? name, bool withheld) =>
        Assert.Equal(withheld, ObjectAttributesReading.IsWithheld(name));

    [Fact]
    public void A_withheld_attribute_keeps_its_count_and_no_value()
    {
        var row = ObjectAttributesReading.Row("ms-Mcs-AdmPwd", "a local administrator password");
        Assert.True(row.Withheld);
        Assert.Equal(1, row.Count);
        Assert.Empty(row.Values);
    }

    [Fact]
    public void Text_is_given_as_read_and_bytes_as_an_identifier_or_their_size()
    {
        Assert.Equal(new[] { "John Smith" }, ObjectAttributesReading.Row("displayName", "John Smith").Values);
        Assert.Equal(new[] { "SMTP:john.smith@example.com", "smtp:jsmith@example.com" },
            ObjectAttributesReading.Row("proxyAddresses", new object?[] { "SMTP:john.smith@example.com", "smtp:jsmith@example.com" }).Values);

        var guid = Guid.Parse("4f045770-e263-460a-9728-8bcf6c2b293a");
        Assert.Equal(new[] { guid.ToString() }, ObjectAttributesReading.Row("objectGUID", guid.ToByteArray()).Values);

        var photo = ObjectAttributesReading.Row("thumbnailPhoto", new byte[2048]);
        Assert.Equal(new[] { "(binary, 2048 bytes)" }, photo.Values);   // never the content
    }

    [Fact]
    public void A_long_value_and_a_long_list_are_cut_and_the_count_says_how_many_there_are()
    {
        var longText = ObjectAttributesReading.Row("info", new string('a', ObjectAttributesReading.MaxValueLength + 50));
        Assert.Equal(ObjectAttributesReading.MaxValueLength + 3, longText.Values[0].Length);
        Assert.EndsWith("...", longText.Values[0]);

        var members = Enumerable.Range(0, 500).Select(i => (object?)$"CN=Person {i},OU=People,DC=example,DC=test").ToArray();
        var row = ObjectAttributesReading.Row("member", members);
        Assert.Equal(500, row.Count);
        Assert.Equal(ObjectAttributesReading.MaxValuesPerAttribute, row.Values.Count);

        Assert.Equal(new[] { "line one line two" }, ObjectAttributesReading.Row("info", "line one\nline two").Values);
    }

    [Fact]
    public void The_read_takes_the_object_and_the_connection_and_nothing_else_and_writes_nothing()
    {
        Assert.Contains("p.Unexpected.Keys.Any(k => !string.Equals(k, \"connectionId\", StringComparison.OrdinalIgnoreCase))", Executor);
        Assert.Contains("the request carries a field this read does not take.", Executor);
        Assert.Contains("sink.ReadAllAttributesByGuidAsync(objectGuid.ToString(), ct)", Executor);
        Assert.Contains("ObjectAttributesReading.Row(name, raw)", Executor);
        Assert.DoesNotContain("ModifyRequest", Executor);
        Assert.DoesNotContain("SetAttribute", Executor);

        var method = Sink[Sink.IndexOf("ReadAllAttributesByGuidAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("ModifyAddressListByGuidAsync(", StringComparison.Ordinal)];
        Assert.Contains("SearchScope.Base, \"*\"", method);
        Assert.DoesNotContain("ModifyRequest", method);
    }

    [Fact]
    public void An_address_is_also_looked_for_in_the_rest_of_the_forest_and_an_unreadable_forest_refuses()
    {
        Assert.Equal(3268, Conduit.Connectors.ActiveDirectory.ActiveDirectorySink.GlobalCatalogPort(389));
        Assert.Equal(3269, Conduit.Connectors.ActiveDirectory.ActiveDirectorySink.GlobalCatalogPort(636));

        var add = Sink[Sink.IndexOf("ModifyAddressListByGuidAsync(", StringComparison.Ordinal)..];
        add = add[..add.IndexOf("ModifyServicePrincipalNameByGuidAsync(", StringComparison.Ordinal)];
        var domain = add.IndexOf("the address already belongs to another object in this domain.", StringComparison.Ordinal);
        var forest = add.IndexOf("AddressHeldElsewhereInTheForest(conn, tenant.Domain, creds, EscapeFilter(address), target.DistinguishedName)", StringComparison.Ordinal);
        var write = add.IndexOf("new ModifyRequest(target.DistinguishedName, mods.ToArray())", StringComparison.Ordinal);
        Assert.True(domain >= 0 && domain < forest && forest < write);

        var check = Sink[Sink.IndexOf("private string? AddressHeldElsewhereInTheForest(", StringComparison.Ordinal)..];
        check = check[..check.IndexOf("ReadAllAttributesByGuidAsync(", StringComparison.Ordinal)];
        Assert.Contains("(&(objectClass=crossRef)(systemFlags:1.2.840.113556.1.4.803:=2))", check);
        Assert.Contains("if (domains == 1) return null;", check);
        Assert.Contains("if (domains < 1) return unreadable;", check);
        Assert.Contains("GlobalCatalogPort(port)", check);
        Assert.Contains("the address already belongs to an object in another domain of this forest.", check);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(check, "return unreadable;").Count);   // no configuration, no domain count, no domains, no catalog
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace(string.Concat((char)13, (char)10), ((char)10).ToString());
}
