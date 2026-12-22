using System.Runtime.CompilerServices;
using Conduit.Readers.ActiveDirectory;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ADDRESS-LIST-WRITE-01 (Jacob 2026-12-21: the address list is a list to add to and remove from, with one made
/// primary): one e-mail address of a directory object's address list. No LDAP in a unit test, so the rule that works
/// out the new list is tested directly and the agent's checks and their order are pinned by source.
/// </summary>
public class AddressListWriteTests
{
    private static readonly string Executor = Read("src/Conduit.Web/Services/AdAgentWriteExecutor.cs");
    private static readonly string Sink = Read("src/Conduit.Connectors.ActiveDirectory/ActiveDirectorySink.cs");

    [Theory]
    [InlineData("john.smith@example.com", true)]
    [InlineData("o'brien+news@mail.example.co.uk", true)]
    [InlineData("a_b-c@example-site.com", true)]
    [InlineData("john.smith", false)]
    [InlineData("@example.com", false)]
    [InlineData("john@", false)]
    [InlineData("john@example", false)]                      // no dot in the domain
    [InlineData("john@@example.com", false)]
    [InlineData("john smith@example.com", false)]
    [InlineData("smtp:john@example.com", false)]             // the address alone, never a type
    [InlineData("john@example.com;mary@example.com", false)] // the catalog joins a list with a semicolon
    [InlineData("john@example.com)(objectClass=*", false)]
    [InlineData("john*@example.com", false)]
    [InlineData(".john@example.com", false)]
    [InlineData("john..smith@example.com", false)]
    [InlineData("john@-example.com", false)]
    [InlineData("john@exаmple.com", false)]                  // a Cyrillic letter that looks like a Latin one
    [InlineData("", false)]
    [InlineData(null, false)]
    public void An_address_is_a_name_and_a_domain_and_nothing_else(string? address, bool expected) =>
        Assert.Equal(expected, AddressListChange.IsAddress(address));

    [Fact]
    public void An_address_is_within_the_length_taken()
    {
        var domain = "@example.com";
        Assert.True(AddressListChange.IsAddress(new string('a', AddressListChange.MaxAddressLength - domain.Length) + domain));
        Assert.False(AddressListChange.IsAddress(new string('a', AddressListChange.MaxAddressLength - domain.Length + 1) + domain));
    }

    [Fact]
    public void The_first_address_of_a_list_is_its_primary_and_the_next_is_an_alias()
    {
        var first = AddressListChange.Apply(Array.Empty<string>(), AddressListChangeKind.Add, "john.smith@example.com");
        Assert.Equal(new[] { "SMTP:john.smith@example.com" }, first.NewList);
        var second = AddressListChange.Apply(first.NewList, AddressListChangeKind.Add, "jsmith@example.com");
        Assert.Equal(new[] { "SMTP:john.smith@example.com", "smtp:jsmith@example.com" }, second.NewList);
    }

    [Fact]
    public void An_add_keeps_every_other_entry_as_read_and_an_address_already_held_changes_nothing()
    {
        var list = new[] { "X500:/o=Example/cn=John", "SMTP:john.smith@example.com", "SIP:john.smith@example.com" };
        var added = AddressListChange.Apply(list, AddressListChangeKind.Add, "jsmith@example.com");
        Assert.Equal(new[] { "X500:/o=Example/cn=John", "SMTP:john.smith@example.com", "SIP:john.smith@example.com", "smtp:jsmith@example.com" }, added.NewList);

        var again = AddressListChange.Apply(list, AddressListChangeKind.Add, "JOHN.SMITH@example.com");   // the directory compares without case
        Assert.False(again.Changed);
        Assert.Null(again.Refusal);
    }

    [Fact]
    public void A_removal_takes_an_alias_and_never_the_primary_while_another_address_remains()
    {
        var list = new[] { "SMTP:john.smith@example.com", "smtp:jsmith@example.com", "SIP:john.smith@example.com" };
        Assert.Equal(new[] { "SMTP:john.smith@example.com", "SIP:john.smith@example.com" },
            AddressListChange.Apply(list, AddressListChangeKind.Remove, "jsmith@example.com").NewList);

        var primary = AddressListChange.Apply(list, AddressListChangeKind.Remove, "john.smith@example.com");
        Assert.False(primary.Changed);
        Assert.Contains("primary", primary.Refusal);

        // The last e-mail address may go, the SIP entry of the same value stays.
        Assert.Equal(new[] { "SIP:john.smith@example.com" },
            AddressListChange.Apply(new[] { "SMTP:john.smith@example.com", "SIP:john.smith@example.com" }, AddressListChangeKind.Remove, "john.smith@example.com").NewList);

        var absent = AddressListChange.Apply(list, AddressListChangeKind.Remove, "nobody@example.com");
        Assert.False(absent.Changed);
        Assert.Null(absent.Refusal);
    }

    [Fact]
    public void Making_an_address_primary_makes_every_other_e_mail_address_an_alias_and_leaves_the_rest()
    {
        var list = new[] { "SMTP:john.smith@example.com", "smtp:jsmith@example.com", "X500:/o=Example/cn=John" };
        Assert.Equal(new[] { "smtp:john.smith@example.com", "SMTP:jsmith@example.com", "X500:/o=Example/cn=John" },
            AddressListChange.Apply(list, AddressListChangeKind.MakePrimary, "jsmith@example.com").NewList);

        var already = AddressListChange.Apply(list, AddressListChangeKind.MakePrimary, "john.smith@example.com");
        Assert.False(already.Changed);
        Assert.Null(already.Refusal);

        var notHeld = AddressListChange.Apply(list, AddressListChangeKind.MakePrimary, "nobody@example.com");
        Assert.False(notHeld.Changed);
        Assert.Contains("not on the list", notHeld.Refusal);

        // Two primaries, as a hand edit can leave them: the chosen one is the only primary afterwards.
        Assert.Equal(new[] { "SMTP:a@example.com", "smtp:b@example.com" },
            AddressListChange.Apply(new[] { "SMTP:a@example.com", "SMTP:b@example.com" }, AddressListChangeKind.MakePrimary, "a@example.com").NewList);
    }

    [Fact]
    public void A_stored_list_is_split_on_semicolons_and_line_breaks()
    {
        Assert.Equal(new[] { "SMTP:a@example.com", "smtp:b@example.com" }, AddressListChange.Split("SMTP:a@example.com; smtp:b@example.com;"));
        Assert.Empty(AddressListChange.Split(null));
    }

    [Fact]
    public void The_three_operations_are_in_the_closed_set_and_the_attribute_is_never_one_of_SetAttributes()
    {
        var allowed = Executor[Executor.IndexOf("private static readonly HashSet<string> AllowedOperations", StringComparison.Ordinal)..];
        allowed = allowed[..allowed.IndexOf("};", StringComparison.Ordinal)];
        Assert.Contains("AddressListChange.OpAdd, AddressListChange.OpRemove, AddressListChange.OpMakePrimary", allowed);
        Assert.Contains("_ when AddressListChange.TryReadKind(operation, out var addressChange) => await DoAddressListAsync(sink, target, p, operation, addressChange, sourceConnectionName, ct),", Executor);
        // A replace of the whole attribute from the caller's copy would drop the addresses it did not know of.
        Assert.DoesNotContain("[\"proxyAddresses\"] = \"proxyAddresses\"", Executor);
    }

    [Fact]
    public void It_refuses_in_this_order_before_it_writes()
    {
        var method = Executor[Executor.IndexOf("private async Task<(bool, string)> DoAddressListAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("public static bool IsValidServicePrincipalName", StringComparison.Ordinal)];
        int At(string text)
        {
            var i = method.IndexOf(text, StringComparison.Ordinal);
            Assert.True(i >= 0, "missing: " + text);
            return i;
        }
        var order = new[]
        {
            At("target is not a user, a group or a contact"),
            At("IsPrivilegedGroup(target, out var why)"),
            At("BaseDnContainment.IsContained(target.DistinguishedName, permitted)"),
            At("sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct)"),
            At("sink.IsServicePrincipalNameGuardedAsync(p.ObjectGuid!, ServicePrincipalNamePrivilegedRids, ct)"),
            At("p.Attributes is { Count: > 0 }"),
            At("AddressListChange.IsAddress(address)"),
            At("sink.ModifyAddressListByGuidAsync(p.ObjectGuid!, address!, kind, ct)")
        };
        Assert.Equal(order.OrderBy(i => i), order);
        Assert.Contains("var account = target.IsClass(\"user\") && !target.IsClass(\"computer\");", method);
    }

    [Fact]
    public void The_sink_works_from_the_list_it_reads_and_refuses_an_address_another_object_holds()
    {
        var method = Sink[Sink.IndexOf("ModifyAddressListByGuidAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("ModifyServicePrincipalNameByGuidAsync(", StringComparison.Ordinal)];
        var read = method.IndexOf("SearchScope.Base, AddressListChange.Attribute", StringComparison.Ordinal);
        var apply = method.IndexOf("AddressListChange.Apply(current, kind, address)", StringComparison.Ordinal);
        var search = method.IndexOf("(|(proxyAddresses=smtp:{a})(mail={a})(userPrincipalName={a})(targetAddress=smtp:{a}))", StringComparison.Ordinal);
        var write = method.IndexOf("new ModifyRequest(target.DistinguishedName, mods.ToArray())", StringComparison.Ordinal);
        // The difference is sent, never the whole list: a replace would drop an address another tool added after the read.
        Assert.DoesNotContain("DirectoryAttributeOperation.Replace", method);
        Assert.Contains("the address list changed in the directory while this change was being made. Try again.", method);
        Assert.True(read >= 0 && read < apply && apply < search && search < write);
        Assert.Contains("var a = EscapeFilter(address);", method);
        Assert.Contains("the address already belongs to another object in this domain.", method);
        Assert.Contains("the directory could not be searched for the address, so it was not added.", method);
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace(string.Concat((char)13, (char)10), ((char)10).ToString());
}
