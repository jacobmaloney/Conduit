using System.IO;
using System.Runtime.CompilerServices;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// SQL-DROP-GUARD-01: the job server never drops the login its own connection signed in as. No SQL Server stands
/// behind these tests, so they hold the order of the checks in the source.
/// </summary>
public class SqlDropLoginGuardTests
{
    private static string Executor([CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "Conduit.Web", "Services",
            "SqlAgentWriteExecutor.cs")).Replace("\r\n", "\n");

    [Fact]
    public void The_connections_own_login_is_refused_whatever_the_sign_in_kind_and_before_the_drop()
    {
        var source = Executor();
        var drop = source.Substring(source.IndexOf("private async Task<(bool, string)> DoDropLoginAsync(", System.StringComparison.Ordinal));
        var builtIn = drop.IndexOf("if (ProtectedLogins.Contains(login))", System.StringComparison.Ordinal);
        var own = drop.IndexOf("if (await IsConnectionsOwnLoginAsync(conn, login, ct))", System.StringComparison.Ordinal);
        var statement = drop.IndexOf("const string sql =", System.StringComparison.Ordinal);
        Assert.True(builtIn > 0 && own > builtIn && statement > own, "built-in list, then the connection's own login, then the statement");
    }

    [Fact]
    public void The_server_is_asked_who_the_connection_is_with_the_login_as_a_parameter()
    {
        var source = Executor();
        Assert.Contains("\"SELECT CASE WHEN SUSER_SNAME() = @login OR ORIGINAL_LOGIN() = @login \" +", source);
        // A scan account that signs in through a Windows group login: the group is the connection's login too.
        Assert.Contains("OR EXISTS (SELECT 1 FROM sys.login_token WHERE name = @login AND type <> 'SERVER ROLE')", source);
    }

    [Fact]
    public void Taking_a_role_from_the_scan_account_or_dropping_its_database_user_is_refused_too()
    {
        // Security review 2026-12-25: a role removal reaches the same end as a drop.
        var source = Executor();
        Assert.Contains("if (!add && await IsConnectionsOwnLoginAsync(conn, principal, ct))", source);
        Assert.Contains("if (!add && await IsConnectionsOwnDatabaseUserAsync(conn, principal, ct))", source);
        var dropUser = source.Substring(source.IndexOf("private async Task<(bool, string)> DoDropDbUserAsync(", System.StringComparison.Ordinal));
        Assert.True(dropUser.IndexOf("if (await IsConnectionsOwnDatabaseUserAsync(conn, principal, ct))", System.StringComparison.Ordinal)
            < dropUser.IndexOf("DROP USER", System.StringComparison.Ordinal));
    }
}
