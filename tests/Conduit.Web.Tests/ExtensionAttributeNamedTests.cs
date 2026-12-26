using System;
using System.IO;
using System.Runtime.CompilerServices;
using Conduit.Readers.ActiveDirectory;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// EXTENSION-NAMED-01 (security review 2026-12-25): an attribute added to the directory's schema after installation is
/// changed from IdentityCenter only when an administrator of the job server has named it.
/// </summary>
public class ExtensionAttributeNamedTests
{
    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    [Theory]
    [InlineData("exampleSshKey", false, "", false)]                      // an extension, nothing named
    [InlineData("exampleSshKey", false, "exampleCostCentre", false)]     // an extension, another one named
    [InlineData("exampleSshKey", false, "EXAMPLESSHKEY", true)]          // named, in any casing
    [InlineData("division", true, "", true)]                              // shipped: the list does not apply
    public void An_extension_attribute_is_changed_only_when_named(string name, bool shipped, string stored, bool allowed) =>
        Assert.Equal(allowed, DirectoryAttributeWriteRule.WhyExtensionRefused(name, shipped, DirectoryAttributeWriteRule.ParseNamedExtensions(stored)) is null);

    [Theory]
    [InlineData("1.2.840.113556.1.4.261", true)]        // division: Microsoft's own
    [InlineData("2.16.840.1.113730.3.1.4", true)]       // employeeType: the inetOrgPerson set (the schema's base flag does not mark it)
    [InlineData("0.9.2342.19200300.100.1.6", true)]     // roomNumber
    [InlineData("2.5.4.20", true)]                      // telephoneNumber
    [InlineData("1.3.6.1.4.1.250.1.57", true)]          // labeledURI
    [InlineData("1.2.840.113556.1.8000.2554.1", false)] // issued by Microsoft to a customer for an extension
    [InlineData("1.3.6.1.4.1.99999.1.1", false)]        // another organisation's own arc
    [InlineData("1.2.840.1135567.1", false)]            // not Microsoft's arc, only starts like it
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Shipped_is_told_from_who_issued_the_identifier(string? attributeId, bool shipped) =>
        Assert.Equal(shipped, DirectoryAttributeWriteRule.IsShippedIdentifier(attributeId));

    [Fact]
    public void The_stored_list_keeps_only_attribute_names_once_each()
    {
        var names = DirectoryAttributeWriteRule.ParseNamedExtensions("exampleCostCentre\r\n exampleBadge, examplecostcentre; bad!name ;)(objectClass=*)\n9lives");
        Assert.Equal(new[] { "exampleCostCentre", "exampleBadge" }, names);
        Assert.Empty(DirectoryAttributeWriteRule.ParseNamedExtensions(null));
    }

    [Fact]
    public void The_schema_reader_reads_the_identifier_and_asks_the_one_rule()
    {
        var reader = Source("Conduit.Connectors.ActiveDirectory/ActiveDirectorySchemaReader.cs");
        Assert.Contains("\"systemFlags\", \"attributeID\" }", reader);
        Assert.Contains("Shipped: Conduit.Readers.ActiveDirectory.DirectoryAttributeWriteRule.IsShippedIdentifier(First(entry, \"attributeID\")));", reader);
    }

    [Fact]
    public void Every_attribute_change_passes_the_check_after_the_schema_is_read_and_no_list_means_none()
    {
        var executor = Source("Conduit.Web/Services/AdAgentWriteExecutor.cs");
        var guard = executor[executor.IndexOf("GuardDirectoryAttributeAsync(\n        string op,", StringComparison.Ordinal)..];
        guard = guard[..guard.IndexOf("private async Task<(bool, string)> DoSetDirectoryAttributeAsync(", StringComparison.Ordinal)];
        Assert.Contains("var named = _extensionAttributes is null ? Array.Empty<string>() : await _extensionAttributes.ReadNamedAsync();", guard);
        Assert.Contains("DirectoryAttributeWriteRule.WhyExtensionRefused(definition.Name, definition.Shipped, named)", guard);
        // The one guard serves the set and the value operation (add and remove are one method).
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(executor, @"await GuardDirectoryAttributeAsync\(op, sink, target, p, tenantId, sourceConnectionName, ct\)").Count);

        var list = Source("Conduit.Web/Services/DirectoryExtensionAttributes.cs");
        Assert.Contains("return Array.Empty<string>();", list);   // unreadable is empty
        Assert.Contains("builder.Services.AddScoped<Conduit.Web.Services.DirectoryExtensionAttributes>();", Source("Conduit.Web/Program.cs"));
    }

    // ── EXTENSION-PENCIL-01: a read of an object says which of its class's attributes the job server refuses now ──

    [Fact]
    public void The_read_names_each_refused_extension_once_and_no_shipped_or_named_one()
    {
        var refused = DirectoryAttributeWriteRule.RefusedExtensions(new[]
        {
            ("exampleSshKey", false), ("division", true), ("exampleCostCentre", false), ("EXAMPLESSHKEY", false), ("exampleBadge", false), ("", false),
        }, DirectoryAttributeWriteRule.ParseNamedExtensions("examplecostcentre"));
        Assert.Equal(new[] { "exampleBadge", "exampleSshKey" }, refused);
        Assert.Empty(DirectoryAttributeWriteRule.RefusedExtensions(new[] { ("division", true) }, Array.Empty<string>()));
    }

    [Fact]
    public void The_reading_carries_the_list_and_without_it_says_nothing_either_way()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ObjectAttributesReading { ExtensionsRefused = new() { "exampleSshKey" } });
        Assert.Contains("\"extensionsRefused\":[\"exampleSshKey\"]", json);
        var back = System.Text.Json.JsonSerializer.Deserialize<ObjectAttributesReading>(json)!;
        Assert.True(back.RefusesExtension("EXAMPLESSHKEY"));
        Assert.False(back.RefusesExtension("division"));
        Assert.False(back.RefusesExtension(null));
        // An older job server's answer has no list: nothing is said to be refused, and the write still checks.
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<ObjectAttributesReading>("{\"attributes\":[]}")!.RefusesExtension("exampleSshKey"));
    }

    [Fact]
    public void The_object_read_asks_the_one_rule_with_the_stored_list_and_answers_without_it_when_the_schema_fails()
    {
        var executor = Source("Conduit.Web/Services/AdAgentObjectAttributesExecutor.cs");
        Assert.Contains("reading.ExtensionsRefused = await ExtensionsRefusedAsync(adapter, tenantId.Value, reading, ct);", executor);
        Assert.Contains("var named = _extensionAttributes is null ? Array.Empty<string>() : await _extensionAttributes.ReadNamedAsync();", executor);
        Assert.Contains("return DirectoryAttributeWriteRule.RefusedExtensions(ofClass.Attributes.Select(a => (a.Name, a.Shipped)), named);", executor);
        Assert.Contains("catch (Exception ex) when (ex is not OperationCanceledException)", executor);
    }
}
