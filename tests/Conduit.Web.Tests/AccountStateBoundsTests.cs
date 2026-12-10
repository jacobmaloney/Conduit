using System.Runtime.CompilerServices;
using Conduit.Readers.ActiveDirectory;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// ACCOUNT-STATE-BOUNDS-01 and MOVE-SOURCE-BOUNDS-01 (security review 2026-12-10). Enable, Disable and the object a
/// Move takes had no refusal by place, protection or domain-controller status: they reached whatever the bind
/// account can write. The decisions are pure and tested as such; that each check is made before the write is pinned
/// by source (no LDAP in a unit test, the convention of GroupOwnerWriteTests).
/// </summary>
public class AccountStateBoundsTests
{
    private static readonly string Executor = Read("src/Conduit.Web/Services/AdAgentWriteExecutor.cs").Replace("\r\n", "\n");

    private static Dictionary<string, string?> Facts(string? adminCount = null, string? uac = "512", string? primaryGroup = "513") =>
        new(StringComparer.OrdinalIgnoreCase) { ["adminCount"] = adminCount, ["userAccountControl"] = uac, ["primaryGroupID"] = primaryGroup };

    [Fact]
    public void An_ordinary_account_is_enabled_and_disabled()
    {
        Assert.Null(AdAgentWriteExecutor.AccountStateRefusal(true, false, Facts(), 1104, "j.doe"));
        Assert.Null(AdAgentWriteExecutor.AccountStateRefusal(false, false, Facts(), 1104, "j.doe"));
        Assert.Null(AdAgentWriteExecutor.AccountStateRefusal(false, false, Facts(adminCount: "0"), 1104, "j.doe"));
    }

    [Fact]
    public void A_protected_account_is_disabled_but_never_enabled()
    {
        // Jacob 2026-12-10: an administrator who leaves is cut off; re-enabling one is a way to gain privilege.
        Assert.Null(AdAgentWriteExecutor.AccountStateRefusal(false, false, Facts(adminCount: "1"), 1104, "adm.jdoe"));
        var refusal = AdAgentWriteExecutor.AccountStateRefusal(true, false, Facts(adminCount: " 1 "), 1104, "adm.jdoe");
        Assert.Contains("adminCount is 1", refusal);
    }

    [Theory]
    [InlineData(500u, "renamed-admin")]
    [InlineData(501u, "renamed-guest")]
    [InlineData(502u, "anything")]
    [InlineData(1104u, "Administrator")]
    [InlineData(1104u, "KRBTGT")]
    [InlineData(1104u, "guest")]
    public void A_built_in_account_is_refused_both_ways_by_rid_or_by_name(uint rid, string sam)
    {
        Assert.Contains("built-in", AdAgentWriteExecutor.AccountStateRefusal(true, false, Facts(), rid, sam));
        Assert.Contains("built-in", AdAgentWriteExecutor.AccountStateRefusal(false, false, Facts(), rid, sam));
    }

    [Theory]
    [InlineData("4096", "515", true)]       // a member computer
    [InlineData("532480", "516", false)]    // a domain controller
    [InlineData("83890176", "521", false)]  // a read-only domain controller
    [InlineData(null, "515", false)]        // flags not read
    [InlineData("4096", null, false)]
    public void A_computer_must_be_a_member_computer_both_ways(string? uac, string? primaryGroup, bool allowed)
    {
        foreach (var enabling in new[] { true, false })
        {
            var refusal = AdAgentWriteExecutor.AccountStateRefusal(enabling, true, Facts(uac: uac, primaryGroup: primaryGroup), 1200, "SRV01$");
            if (allowed) Assert.Null(refusal); else Assert.NotNull(refusal);
            if (primaryGroup is "516" or "521") Assert.Contains("domain controller", refusal);
        }
    }

    [Fact]
    public void Facts_that_could_not_be_read_refuse()
    {
        Assert.NotNull(AdAgentWriteExecutor.AccountStateRefusal(true, false, null, 1104, "j.doe"));
        Assert.NotNull(AdAgentWriteExecutor.AccountStateRefusal(false, false, null, 1104, "j.doe"));
    }

    [Fact]
    public void Enable_and_Disable_check_place_and_protection_before_the_write()
    {
        var method = Slice("private async Task<(bool, string)> DoEnableAsync(", "private async Task<(bool, string)> DoUnlockAccountAsync(");
        var contained = method.IndexOf("if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))", StringComparison.Ordinal);
        var refusal = method.IndexOf("if (AccountStateRefusal(enabled, target.IsClass(\"computer\"), facts, target.Rid, target.SamAccountName) is string refusal)", StringComparison.Ordinal);
        var write = method.IndexOf("sink.SetEnabledByGuidAsync(", StringComparison.Ordinal);
        Assert.True(contained > 0 && refusal > contained && write > refusal, "the checks are missing or come after the write");
        Assert.Contains("new[] { \"adminCount\", \"userAccountControl\", \"primaryGroupID\" }", method);
        // Both operations are sent the connection, so neither can skip the scope.
        Assert.Contains("OpEnable => await DoEnableAsync(sink, target, p.ObjectGuid!, enabled: true, sourceConnectionName, ct),", Executor);
        Assert.Contains("OpDisable => await DoEnableAsync(sink, target, p.ObjectGuid!, enabled: false, sourceConnectionName, ct),", Executor);
    }

    [Fact]
    public void A_move_checks_the_object_it_takes_before_the_write()
    {
        Assert.Contains("OpMoveObject => await DoMoveObjectAsync(sink, target, p, sourceConnectionName, ct),", Executor);
        var method = Slice("private async Task<(bool, string)> DoMoveObjectAsync(", "private async Task<(bool, string)> DoSetAttributesAsync(");
        var write = method.IndexOf("sink.MoveAsync(", StringComparison.Ordinal);
        Assert.True(write > 0);
        foreach (var check in new[]
        {
            "if (!BaseDnContainment.IsStrictlyBelow(target.DistinguishedName, permitted))",
            "if (HoldsBlockedContainer(target.DistinguishedName, permitted))",
            "if (target.IsClass(\"group\") && IsPrivilegedGroup(target, out var whyGroup))",
            "await sink.IsPasswordResetGuardedAsync(p.ObjectGuid!, ct);",
            "if (target.Rid is 500 or 501 or 502)",
            "await sink.SubtreeHoldsProtectedObjectAsync(p.ObjectGuid!, ct);",
            "|| !IsMemberComputerAccount(uac, primaryGroup))",
        })
        {
            var at = method.IndexOf(check, StringComparison.Ordinal);
            Assert.True(at > 0 && at < write, "missing or after the write: " + check);
        }
    }

    [Fact]
    public void A_move_refuses_on_every_check_and_looks_through_what_it_carries()
    {
        var method = Slice("private async Task<(bool, string)> DoMoveObjectAsync(", "private async Task<(bool, string)> DoSetAttributesAsync(");
        var checks = method[method.IndexOf("MOVE-SOURCE-BOUNDS-01", StringComparison.Ordinal)..method.IndexOf("sink.MoveAsync(", StringComparison.Ordinal)];
        // Seven checks, each of which ends the move: a check whose body stopped returning would lower this count.
        Assert.Equal(7, System.Text.RegularExpressions.Regex.Matches(checks, "return [(]false, ").Count);
        // The protection check is not limited to user-class objects.
        Assert.DoesNotContain("if (target.IsClass(\"user\"))", checks);

        var sink = Read("src/Conduit.Connectors.ActiveDirectory/ActiveDirectorySink.cs").Replace("\r\n", "\n");
        Assert.Contains("\"(|(adminCount=1)(userAccountControl:1.2.840.113556.1.4.803:=8192)(userAccountControl:1.2.840.113556.1.4.803:=67108864)(primaryGroupID=516)(primaryGroupID=521))\";", sink);
        var search = sink[sink.IndexOf("public async Task<(bool Held, string Reason)> SubtreeHoldsProtectedObjectAsync(", StringComparison.Ordinal)..];
        search = search[..search.IndexOf("public async Task<(bool Guarded, string Reason)> IsPasswordResetGuardedAsync(", StringComparison.Ordinal)];
        Assert.Contains("new SearchRequest(target.DistinguishedName, ProtectedObjectFilter, SearchScope.Subtree,", search);
        // Fail closed: every way of not knowing answers "held".
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(search, "[(]false, \"\"[)]"));
        Assert.Contains("return (true, \"what it holds could not be read, so nothing was moved.\");", search);
    }

    [Fact]
    public void An_account_whose_flags_were_not_read_is_refused()
    {
        var noFlags = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["adminCount"] = null, ["userAccountControl"] = null, ["primaryGroupID"] = null };
        Assert.Contains("could not be read", AdAgentWriteExecutor.AccountStateRefusal(true, false, noFlags, 1104, "j.doe"));
        Assert.Contains("could not be read", AdAgentWriteExecutor.AccountStateRefusal(false, false, noFlags, 1104, "j.doe"));
        Assert.Contains("could not be read", AdAgentWriteExecutor.AccountStateRefusal(true, false, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase), 1104, "j.doe"));
    }

    [Fact]
    public void An_object_that_holds_a_blocked_container_is_not_moved()
    {
        var scope = new CreationScope(new[] { "OU=Org,DC=d,DC=local" }, new[] { "OU=Admins,OU=Staff,OU=Org,DC=d,DC=local" });
        Assert.True(AdAgentWriteExecutor.HoldsBlockedContainer("OU=Staff,OU=Org,DC=d,DC=local", scope));            // the block is below it
        Assert.True(AdAgentWriteExecutor.HoldsBlockedContainer("ou=admins,ou=staff,ou=org,dc=d,dc=local", scope));  // it is the block
        Assert.False(AdAgentWriteExecutor.HoldsBlockedContainer("OU=Sales,OU=Org,DC=d,DC=local", scope));
        Assert.False(AdAgentWriteExecutor.HoldsBlockedContainer("CN=J Doe,OU=Sales,OU=Org,DC=d,DC=local", scope));
        Assert.False(AdAgentWriteExecutor.HoldsBlockedContainer("OU=Sales,OU=Org,DC=d,DC=local", new CreationScope(new[] { "OU=Org,DC=d,DC=local" }, null)));
        // A block that cannot be read is never skipped.
        Assert.True(AdAgentWriteExecutor.HoldsBlockedContainer("OU=Sales,OU=Org,DC=d,DC=local", new CreationScope(new[] { "OU=Org,DC=d,DC=local" }, new[] { "not a dn" })));
    }

    private static string Slice(string from, string to)
    {
        var start = Executor.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, from + " is gone.");
        var rest = Executor[start..];
        var end = rest.IndexOf(to, StringComparison.Ordinal);
        Assert.True(end > 0, to + " does not follow " + from);
        return rest[..end];
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar))));
}
