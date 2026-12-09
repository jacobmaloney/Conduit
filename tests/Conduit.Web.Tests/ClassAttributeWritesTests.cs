using Conduit.Readers.ActiveDirectory;
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// CLASS-ATTRIBUTE-WRITES-01 (UC040-F53): SetAttributes refused every object that was not a user, so a group's
/// description typed on its page was queued, refused and reverted. Each class now has its own short allow-list.
/// </summary>
public class ClassAttributeWritesTests
{
    private static Func<string, bool> Classes(params string[] held) => c => held.Contains(c, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("group", "description", true)]
    [InlineData("group", "info", true)]
    [InlineData("group", "mail", false)]
    [InlineData("group", "sAMAccountName", false)]
    [InlineData("group", "managedBy", false)]
    [InlineData("group", "member", false)]
    [InlineData("contact", "telephoneNumber", true)]
    [InlineData("contact", "targetAddress", false)]
    [InlineData("organizationalUnit", "description", true)]
    [InlineData("organizationalUnit", "gPLink", false)]
    [InlineData("container", "description", true)]
    [InlineData("container", "displayName", false)]
    public void A_class_accepts_only_its_own_attributes(string objectClass, string attribute, bool accepted)
    {
        var allowed = AdAgentWriteExecutor.WritableAttributesFor(Classes(objectClass), out _);
        Assert.NotNull(allowed);
        Assert.Equal(accepted, allowed!.ContainsKey(attribute));
    }

    [Fact]
    public void A_computer_never_gets_the_users_list()
    {
        // The directory reports a computer as a user too; it is tested first.
        var allowed = AdAgentWriteExecutor.WritableAttributesFor(Classes("user", "computer"), out _);
        Assert.NotNull(allowed);
        Assert.Equal(new[] { "description", "displayName", "location" }, allowed!.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.False(allowed.ContainsKey("accountExpires"));
    }

    [Fact]
    public void A_user_keeps_its_list_and_an_unlisted_class_is_refused()
    {
        var user = AdAgentWriteExecutor.WritableAttributesFor(Classes("user"), out _);
        Assert.True(user!.ContainsKey("accountExpires"));
        Assert.True(user.ContainsKey("manager"));

        Assert.Null(AdAgentWriteExecutor.WritableAttributesFor(Classes("domainDNS"), out var refusal));
        Assert.Contains("not a class whose attributes can be written", refusal);
    }

    [Fact]
    public void A_privileged_groups_attributes_are_refused_before_any_read_or_write()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "AdAgentWriteExecutor.cs")).Replace("\r\n", "\n");
        var method = source[source.IndexOf("private async Task<(bool, string)> DoSetAttributesAsync(", StringComparison.Ordinal)..];
        var guard = method.IndexOf("if (target.IsClass(\"group\") && IsPrivilegedGroup(target, out var whyGroup))", StringComparison.Ordinal);
        var read = method.IndexOf("await sink.ReadAttributesByGuidAsync(", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < read);
        Assert.Contains("allowedForClass.TryGetValue(kvp.Key, out var canonical)", method[..read]);
    }

    [Fact]
    public void An_object_that_is_not_a_plain_user_is_written_only_inside_the_permitted_base_and_never_when_protected()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "AdAgentWriteExecutor.cs")).Replace("\r\n", "\n");
        var method = source[source.IndexOf("private async Task<(bool, string)> DoSetAttributesAsync(", StringComparison.Ordinal)..];
        var read = method.IndexOf("await sink.ReadAttributesByGuidAsync(", StringComparison.Ordinal);
        var guards = method[..read];
        Assert.Contains("var plainUser = target.IsClass(\"user\") && !target.IsClass(\"computer\");", guards);
        Assert.Contains("if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))", guards);
        Assert.Contains("await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);", guards);
    }

    [Theory]
    [InlineData("Finance Team", true)]
    [InlineData("Finance\u202ETeam", false)]
    [InlineData("Finance\u200BTeam", false)]
    [InlineData("Finance\nTeam", false)]
    public void A_display_name_with_invisible_characters_is_refused(string value, bool accepted) =>
        Assert.Equal(accepted, AdAgentWriteExecutor.DisplayNameRefusal(value) is null);

    private static string Root([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    // CONTACT-MANAGER-01 (UC040-F63): a contact's manager is set through the same operation as a user's.
    [Theory]
    [InlineData("user", true)]
    [InlineData("contact", true)]
    [InlineData("group", false)]
    [InlineData("organizationalUnit", false)]
    [InlineData("container", false)]
    public void Only_a_user_or_a_contact_has_a_manager(string objectClass, bool expected)
        => Assert.Equal(expected, AdAgentWriteExecutor.CanHaveManager(c => string.Equals(c, objectClass, StringComparison.OrdinalIgnoreCase)));

    [Fact]
    public void A_contacts_manager_is_set_only_inside_the_permitted_containers_and_never_on_a_protected_object()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "AdAgentWriteExecutor.cs")).Replace("\r\n", "\n");
        var start = source.IndexOf("private async Task<(bool, string)> DoSetManagerAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("public static bool CanHaveManager(", start, StringComparison.Ordinal);
        var body = source.Substring(start, end - start);
        // A plain user is the only target written without them; both guards sit in the branch for everything else, before the write.
        Assert.Contains("var plainUser = target.IsClass(\"user\") && !target.IsClass(\"computer\");", body);
        var branch = body.IndexOf("if (!plainUser)", StringComparison.Ordinal);
        var contained = body.IndexOf("BaseDnContainment.IsContained(target.DistinguishedName, permitted)", StringComparison.Ordinal);
        var guarded = body.IndexOf("sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct)", StringComparison.Ordinal);
        var write = body.IndexOf("sink.SetAttributeByGuidAsync(p.ObjectGuid!, \"manager\", managerDn, ct)", StringComparison.Ordinal);
        Assert.True(branch > 0 && branch < contained && contained < guarded && guarded < write);
        // The operation still writes nothing but the manager.
        Assert.Contains("SetManager only writes 'manager'", body);
        // The value is read by the same case-insensitive name the key check accepts, so a miscased key cannot clear a manager.
        Assert.Contains("string.Equals(entry.Key, \"manager\", StringComparison.OrdinalIgnoreCase)", body);
        Assert.DoesNotContain("TryGetValue(\"manager\"", body);
    }

    // MANAGER-RESOLVED-01 (UC040-F76): who can be named as a manager.
    [Theory]
    [InlineData("user", true)]
    [InlineData("contact", true)]
    [InlineData("group", false)]
    [InlineData("organizationalUnit", false)]
    public void Only_a_user_account_or_a_contact_can_be_named_as_a_manager(string objectClass, bool expected)
        => Assert.Equal(expected, AdAgentWriteExecutor.CanBeManager(c => string.Equals(c, objectClass, StringComparison.OrdinalIgnoreCase)));

    [Fact]
    public void A_computer_cannot_be_named_as_a_manager_though_its_class_chain_carries_user()
        => Assert.False(AdAgentWriteExecutor.CanBeManager(c => c is "user" or "computer"));

    [Fact]
    public void The_manager_named_is_looked_up_in_the_directory_before_it_is_written()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "AdAgentWriteExecutor.cs")).Replace("\r\n", "\n");
        var start = source.IndexOf("private async Task<(bool, string)> DoSetManagerAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("public static bool CanHaveManager(", start, StringComparison.Ordinal);
        var body = source.Substring(start, end - start);
        var lookup = body.IndexOf("await ResolveManagerAsync(sink, managerDn, ct)", StringComparison.Ordinal);
        var refused = body.IndexOf("if (managerRefusal is not null)", StringComparison.Ordinal);
        var resolved = body.IndexOf("managerDn = resolvedDn;", StringComparison.Ordinal);
        var write = body.IndexOf("sink.SetAttributeByGuidAsync(p.ObjectGuid!, \"manager\", managerDn, ct)", StringComparison.Ordinal);
        // Looked up, refused with the reason when it fails, the directory's own name taken, and only then the write.
        Assert.True(lookup > 0 && lookup < refused && refused < resolved && resolved < write);
        // A manager named twice (keys differing only in case) is refused before anything is read.
        Assert.Contains("SetManager names the manager more than once.", body);

        // The rule itself: found, of a class that can manage, and the directory's name for it. A miss refuses.
        var ruleStart = source.IndexOf("private static async Task<(string? Dn, string? Refusal)> ResolveManagerAsync(", StringComparison.Ordinal);
        var rule = source.Substring(ruleStart, source.IndexOf("public static bool CanBeManager(", ruleStart, StringComparison.Ordinal) - ruleStart);
        var read = rule.IndexOf("sink.ReadObjectGuidByDnAsync(managerDn, ct)", StringComparison.Ordinal);
        var notFound = rule.IndexOf("if (manager is null)", StringComparison.Ordinal);
        var classCheck = rule.IndexOf("if (!CanBeManager(manager.IsClass))", StringComparison.Ordinal);
        var given = rule.IndexOf("return (manager.DistinguishedName, null);", StringComparison.Ordinal);
        Assert.True(read > 0 && read < notFound && notFound < classCheck && classCheck < given);

        // The other door: a manager among SetAttributes goes through the same rule before the value is kept.
        var attrStart = source.IndexOf("private async Task<(bool, string)> DoSetAttributesAsync(", StringComparison.Ordinal);
        var attrs = source.Substring(attrStart, source.IndexOf("sink.ReadAttributesByGuidAsync(p.ObjectGuid!, resolved.Select", attrStart, StringComparison.Ordinal) - attrStart);
        var viaRule = attrs.IndexOf("await ResolveManagerAsync(sink, shaped, ct)", StringComparison.Ordinal);
        var kept = attrs.IndexOf("resolved.Add((canonical, shaped));", StringComparison.Ordinal);
        Assert.True(viaRule > 0 && viaRule < kept);
    }

    [Fact]
    public void A_computers_password_is_not_reset_through_the_user_channel()
    {
        // Security review 2026-12-09: the reset tested only "is a user", which a computer is by inheritance.
        var source = File.ReadAllText(Path.Combine(Root(), "src", "Conduit.Web", "Services", "AdAgentWriteExecutor.cs"));
        var start = source.IndexOf("private async Task<(bool, string)> DoResetPasswordAsync(", StringComparison.Ordinal);
        var body = source.Substring(start, source.IndexOf("_baseDnPolicy.GetScopeAsync", start, StringComparison.Ordinal) - start);
        Assert.Contains("if (!target.IsClass(\"user\") || target.IsClass(\"computer\"))", body);
    }
}
