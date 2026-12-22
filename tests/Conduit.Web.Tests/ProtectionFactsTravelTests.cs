using Conduit.Sync.Connectors;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// PROTECTED-MARKS-01: the directory's protection facts reach IdentityCenter whether or not a step's saved rules name
/// them. A step saved before the templates carried them sent none, and no group was ever marked protected.
/// </summary>
public class ProtectionFactsTravelTests
{
    [Fact]
    public void A_fact_the_rules_left_out_is_carried()
    {
        var source = new Dictionary<string, object?> { ["adminCount"] = "1", ["isCriticalSystemObject"] = "TRUE", ["objectSid"] = "S-1-5-21-1-2-3-512", ["description"] = "x" };
        var mapped = new Dictionary<string, object?> { ["Description"] = "x" };

        Assert.Equal(3, MemberScopeRule.CarryProtectionFacts(source, mapped));
        Assert.Equal("1", mapped["adminCount"]);
        Assert.Equal("TRUE", mapped["isCriticalSystemObject"]);
        Assert.Equal("S-1-5-21-1-2-3-512", mapped["objectSid"]);
        Assert.False(mapped.ContainsKey("description"));
    }

    [Fact]
    public void A_value_the_rules_produced_is_left_alone_and_an_unread_fact_is_not_invented()
    {
        var source = new Dictionary<string, object?> { ["adminCount"] = "1", ["isCriticalSystemObject"] = null };
        var mapped = new Dictionary<string, object?> { ["adminCount"] = "0" };

        Assert.Equal(0, MemberScopeRule.CarryProtectionFacts(source, mapped));
        Assert.Equal("0", mapped["adminCount"]);
        Assert.False(mapped.ContainsKey("isCriticalSystemObject"));
        Assert.False(mapped.ContainsKey("objectSid"));
    }

    [Fact]
    public void The_directory_source_reads_them_and_only_a_directory_to_IdentityCenter_step_carries_them()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Conduit.sln"))) root = Path.GetDirectoryName(root)!;
        var source = File.ReadAllText(Path.Combine(root, "src", "Conduit.Connectors.ActiveDirectory", "ActiveDirectorySource.cs"));
        var orchestrator = File.ReadAllText(Path.Combine(root, "src", "Conduit.Sync", "Orchestration", "SyncProjectOrchestrator.cs")).Replace("\r\n", "\n");

        var structural = source[source.IndexOf("StructuralAttributes =", StringComparison.Ordinal)..];
        structural = structural[..structural.IndexOf("};", StringComparison.Ordinal)];
        foreach (var fact in MemberScopeRule.ProtectionFacts)
            Assert.Contains($"\"{fact}\"", structural);

        Assert.Contains("var protectionFactsTravel = sourceIsActiveDirectory\n            && string.Equals(sinkAdapter.SystemType, \"IdentityCenter\", StringComparison.OrdinalIgnoreCase);", orchestrator);
        var carry = orchestrator.IndexOf("MemberScopeRule.CarryProtectionFacts(sourceObj.Attributes, sinkObj.Attributes);", StringComparison.Ordinal);
        Assert.True(carry > 0);
        // Before the unchanged check, or an object whose only news is its protection is skipped.
        Assert.True(carry < orchestrator.IndexOf("Capture group membership BEFORE skip-unchanged", StringComparison.Ordinal));
    }
}
