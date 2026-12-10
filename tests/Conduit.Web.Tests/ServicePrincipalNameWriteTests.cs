using System.Runtime.CompilerServices;
using Conduit.Web.Services;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SPN-WRITE-01 (IdentityCenter UC040-F87; Jacob 2026-12-10: "write through job server"): one service principal name
/// added to or removed from an account, as a delta. No LDAP in a unit test, so the name rule is tested directly and
/// the checks, their order and the delta are pinned by source.
/// </summary>
public class ServicePrincipalNameWriteTests
{
    private static readonly string Executor = Read("src/Conduit.Web/Services/AdAgentWriteExecutor.cs");
    private static readonly string Sink = Read("src/Conduit.Connectors.ActiveDirectory/ActiveDirectorySink.cs");

    [Theory]
    [InlineData("HTTP/web01.example.test", true)]
    [InlineData("MSSQLSvc/sql01.example.test:1433", true)]
    [InlineData("MSSQLSvc/sql01.example.test/INSTANCE", true)]
    [InlineData("host/server-1", true)]
    [InlineData("my_svc.v2/host", true)]
    [InlineData("HTTP", false)]                              // no host
    [InlineData("HTTP/", false)]
    [InlineData("/host", false)]
    [InlineData("HTTP/host/name/extra", false)]              // more than two slashes
    [InlineData("HTTP//name", false)]
    [InlineData("HTTP/web 01", false)]                       // a space
    [InlineData("HT TP/web01", false)]
    [InlineData("HT*TP/web01", false)]                       // a class is letters, digits, dash, underscore, dot
    [InlineData("HTTP)(objectClass=*/web01", false)]
    [InlineData("HTTP/web01;MSSQLSvc/sql01", false)]         // a semicolon: the catalog joins an account's names with one
    [InlineData("HTTP/web01/a;b", false)]
    [InlineData("HTTP/web*", false)]                         // the host and the service name are letters, digits and - . _ : $
    [InlineData("HTTP/web(01)", false)]
    [InlineData("HTTP/wеb01", false)]                        // a Cyrillic letter that looks like a Latin one
    [InlineData("MSSQLSvc/sql01$:1433", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_name_is_a_service_class_a_host_and_at_most_one_more_part(string? name, bool expected) =>
        Assert.Equal(expected, AdAgentWriteExecutor.IsValidServicePrincipalName(name));

    [Fact]
    public void A_name_is_within_the_length_taken_and_holds_no_control_or_invisible_character()
    {
        Assert.True(AdAgentWriteExecutor.IsValidServicePrincipalName("HTTP/" + new string('a', AdAgentWriteExecutor.MaxServicePrincipalNameLength - 5)));
        Assert.False(AdAgentWriteExecutor.IsValidServicePrincipalName("HTTP/" + new string('a', AdAgentWriteExecutor.MaxServicePrincipalNameLength - 4)));
        Assert.False(AdAgentWriteExecutor.IsValidServicePrincipalName(string.Concat("HTTP/web", (char)9, "01")));
        Assert.False(AdAgentWriteExecutor.IsValidServicePrincipalName(string.Concat("HTTP/web", (char)0x200B, "01")));   // zero-width space
    }

    [Fact]
    public void Both_operations_are_in_the_closed_set_and_are_never_an_attribute_of_SetAttributes()
    {
        var allowed = Executor[Executor.IndexOf("private static readonly HashSet<string> AllowedOperations", StringComparison.Ordinal)..];
        allowed = allowed[..allowed.IndexOf("};", StringComparison.Ordinal)];
        Assert.Contains("OpAddServicePrincipalName", allowed);
        Assert.Contains("OpRemoveServicePrincipalName", allowed);
        Assert.Contains("OpAddServicePrincipalName => await DoServicePrincipalNameAsync(sink, target, p, add: true, sourceConnectionName, ct),", Executor);
        Assert.Contains("OpRemoveServicePrincipalName => await DoServicePrincipalNameAsync(sink, target, p, add: false, sourceConnectionName, ct),", Executor);
        // A replace of the whole attribute would drop the names the caller did not list.
        Assert.DoesNotContain("[\"servicePrincipalName\"] = \"servicePrincipalName\"", Executor);
    }

    [Fact]
    public void It_refuses_in_this_order_before_it_writes()
    {
        var method = Executor[Executor.IndexOf("private async Task<(bool, string)> DoServicePrincipalNameAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("public static bool IsValidServicePrincipalName", StringComparison.Ordinal)];
        int At(string text)
        {
            var i = method.IndexOf(text, StringComparison.Ordinal);
            Assert.True(i >= 0, "missing: " + text);
            return i;
        }
        var account = At("if (!target.IsClass(\"user\"))");
        var contained = At("if (!BaseDnContainment.IsContained(target.DistinguishedName, permitted))");
        var guarded = At("if (guarded)");
        var memberComputer = At("!IsMemberComputerAccount(uac, primaryGroup)");
        var nothingElse = At("if (p.Attributes is { Count: > 0 })");
        var shape = At("if (!IsValidServicePrincipalName(name))");
        var reservedClass = At("if (add && ReservedServiceClass(name!) is { } reserved && !(reserved.Equals(\"HOST\", StringComparison.OrdinalIgnoreCase) && target.IsClass(\"computer\")))");
        var spnGuard = At("await sink.IsServicePrincipalNameGuardedAsync(p.ObjectGuid!, ServicePrincipalNamePrivilegedRids, ct)");
        var write = At("await sink.ModifyServicePrincipalNameByGuidAsync(p.ObjectGuid!, name!, add, ct)");
        Assert.True(account < contained && contained < guarded && guarded < memberComputer && memberComputer < nothingElse && nothingElse < shape
                    && shape < reservedClass && reservedClass < spnGuard && spnGuard < write);
        // Every class is contained here, a plain user included: no exemption is read.
        Assert.DoesNotContain("plainUser", method);
    }

    [Fact]
    public void The_sink_changes_one_value_and_refuses_a_name_another_object_holds_or_a_search_it_cannot_make()
    {
        var method = Sink[Sink.IndexOf("public async Task<SinkWriteResult> ModifyServicePrincipalNameByGuidAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("public static string ServicePrincipalNameHost(", StringComparison.Ordinal)];
        Assert.Contains("Operation = add ? DirectoryAttributeOperation.Add : DirectoryAttributeOperation.Delete", method);
        Assert.DoesNotContain("DirectoryAttributeOperation.Replace", method);
        Assert.Contains("$\"(servicePrincipalName={EscapeFilter(servicePrincipalName)})\"", method);
        Assert.Contains("return SinkWriteResult.Fail(\"the name is already registered on another object in this domain.\");", method);
        // The search failing, or no search base, refuses the add: never added unchecked.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(method, "could not be searched for the name, so it was not added").Count);
        Assert.True(method.IndexOf("already registered on another object", StringComparison.Ordinal) < method.IndexOf("conn.SendRequest(new ModifyRequest(", StringComparison.Ordinal));
        // Already so is not an error, either way.
        Assert.Contains("when (add && dex.Response is { ResultCode: ResultCode.AttributeOrValueExists })", method);
        Assert.Contains("when (!add && dex.Response is { ResultCode: ResultCode.NoSuchAttribute })", method);
    }

    [Theory]
    [InlineData("krbtgt/EXAMPLE.TEST", "krbtgt")]
    [InlineData("kadmin/changepw", "kadmin")]
    [InlineData("LDAP/dc01.example.test", "LDAP")]
    [InlineData("gc/dc01.example.test", "gc")]
    [InlineData("DNS/dc01.example.test", "DNS")]
    [InlineData("RestrictedKrbHost/dc01", "RestrictedKrbHost")]
    [InlineData("HOST/web01", "HOST")]
    [InlineData("E3514235-4B06-11D1-AB04-00C04FC2DCD2/abc/example.test", "E3514235-4B06-11D1-AB04-00C04FC2DCD2")]
    [InlineData("HTTP/web01", null)]
    [InlineData("MSSQLSvc/sql01:1433", null)]
    [InlineData("cifs/files01", null)]
    public void The_directorys_own_service_classes_are_named(string name, string? reserved) =>
        Assert.Equal(reserved, AdAgentWriteExecutor.ReservedServiceClass(name));

    [Theory]
    [InlineData("MSSQLSvc/sql01.example.test:1433", "sql01.example.test")]
    [InlineData("HTTP/web01", "web01")]
    [InlineData("MSSQLSvc/sql01.example.test/INSTANCE", "sql01.example.test")]
    public void The_host_of_a_name_is_the_part_after_the_class_without_a_port(string name, string host) =>
        Assert.Equal(host, Conduit.Connectors.ActiveDirectory.ActiveDirectorySink.ServicePrincipalNameHost(name));

    [Fact]
    public void The_guard_reads_the_account_itself_and_refuses_what_it_cannot_read()
    {
        var guard = Sink[Sink.IndexOf("public async Task<(bool Guarded, string Reason)> IsServicePrincipalNameGuardedAsync(", StringComparison.Ordinal)..];
        guard = guard[..guard.IndexOf("private async Task<SinkWriteResult> ModifyMembershipByGuidAsync(", StringComparison.Ordinal)];
        Assert.Contains("new[] { \"userAccountControl\", \"msDS-AllowedToDelegateTo\", \"objectClass\", \"tokenGroups\" }", guard);
        Assert.Contains("msDS-GroupManagedServiceAccount", guard);
        Assert.Contains("TrustedForDelegation = 0x80000, TrustedToAuthForDelegation = 0x1000000, InterdomainTrust = 0x0800", guard);
        Assert.Contains("e.Attributes.Contains(\"msDS-AllowedToDelegateTo\")", guard);
        Assert.Contains("if (privilegedRids.Contains(rid))", guard);
        // Fail closed: flags, token groups or the whole read missing all refuse.
        Assert.Contains("return (true, \"the account's flags could not be read.\");", guard);
        Assert.Contains("return (true, \"the account's group membership could not be read.\");", guard);
        Assert.Contains("return (true, \"the account could not be read, so the change is refused.\");", guard);
        // Domain, Schema and Enterprise Admins, Group Policy Creator Owners, the controller groups and the built-in operators.
        Assert.Equal(new uint[] { 512, 516, 518, 519, 520, 521, 544, 548, 549, 550, 551 }, AdAgentWriteExecutor.ServicePrincipalNamePrivilegedRids.OrderBy(r => r));
    }

    [Fact]
    public void A_name_whose_host_is_a_domain_controller_is_refused_and_the_search_is_the_whole_domain_or_nothing()
    {
        var method = Sink[Sink.IndexOf("public async Task<SinkWriteResult> ModifyServicePrincipalNameByGuidAsync(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("public static string ServicePrincipalNameHost(", StringComparison.Ordinal)];
        Assert.Contains("var searchBase = QueryRootDseDefaultNamingContext(conn);", method);
        Assert.DoesNotContain("_defaultBaseDn", method);
        Assert.Contains("(|(userAccountControl:1.2.840.113556.1.4.803:=8192)(userAccountControl:1.2.840.113556.1.4.803:=67108864))", method);
        Assert.Contains("(dNSHostName={EscapeFilter(host)})(sAMAccountName={EscapeFilter(shortHost)}$)", method);
        Assert.True(method.IndexOf("the host in the name is a domain controller.", StringComparison.Ordinal) < method.IndexOf("conn.SendRequest(new ModifyRequest(", StringComparison.Ordinal));
    }

    private static string Read(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace(string.Concat((char)13, (char)10), ((char)10).ToString());
}
