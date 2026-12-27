using System.Text.Json;
using Conduit.Connectors.ActiveDirectory;
using Conduit.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>FIRST-SIGN-IN-01: a password handed over by a link is set only on an account nobody has used yet, read from the directory at that moment.</summary>
public class AccountFirstUseTests
{
    private static readonly DateTime Created = new(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);
    private const string CreatedText = "20261227090000.0Z";
    private static string At(DateTime utc) => utc.ToFileTimeUtc().ToString();

    private static string? Why(string? uac = "512", string? pwdLastSet = "0", string? lastLogon = null, string? lastLogonTimestamp = null, string? whenCreated = CreatedText)
    {
        var values = new Dictionary<string, string?>
        {
            ["userAccountControl"] = uac, ["pwdLastSet"] = pwdLastSet, ["lastLogon"] = lastLogon,
            ["lastLogonTimestamp"] = lastLogonTimestamp, ["whenCreated"] = whenCreated,
        };
        return AccountFirstUse.WhyUsed(name => values[name]);
    }

    [Fact]
    public void An_enabled_account_nobody_used_is_waiting_for_its_first_use()
    {
        Assert.Null(Why());
        Assert.Null(Why(lastLogon: "0", lastLogonTimestamp: "0"));
        // Created without "must change the password": the password is as old as the account.
        Assert.Null(Why(pwdLastSet: At(Created.AddSeconds(4))));
    }

    [Fact]
    public void Everything_else_counts_as_used_and_says_why()
    {
        Assert.Contains("disabled", Why(uac: "514"));
        Assert.Contains("already signed in", Why(lastLogon: At(Created.AddHours(1))));
        Assert.Contains("already signed in", Why(lastLogonTimestamp: At(Created.AddHours(1))));
        // The person signed in and chose a password; the sign-in itself is not on this domain controller yet.
        Assert.Contains("a password was already set", Why(pwdLastSet: At(Created.AddHours(1))));
        // What cannot be read is never taken for "not used".
        Assert.NotNull(Why(uac: null));
        Assert.NotNull(Why(pwdLastSet: null));
        Assert.NotNull(Why(lastLogon: "soon"));
        Assert.NotNull(Why(pwdLastSet: At(Created), whenCreated: null));
        Assert.NotNull(AccountFirstUse.WhyUsed(_ => null));   // a service account that may read none of them
    }

    [Fact]
    public void A_missing_last_sign_in_reads_as_never_and_a_password_somebody_chose_still_refuses()
    {
        Assert.Null(Why(lastLogon: null, lastLogonTimestamp: null));
        Assert.Contains("a password was already set", Why(pwdLastSet: At(Created.AddDays(1)), lastLogon: null, lastLogonTimestamp: null));
    }

    // Refused before anything outside the payload is looked at, so nothing else is needed here.
    private static Task<(bool Success, string Message)> RunAsync(string payload) =>
        new AdAgentWriteExecutor([], null!, null!, null!, NullLogger<AdAgentWriteExecutor>.Instance).ExecuteAsync(Guid.NewGuid(), payload, CancellationToken.None);

    [Theory]
    [InlineData("""{"schemaVersion":3,"operation":"ResetPasswordSealed"}""")]                                   // the version without its condition
    [InlineData("""{"schemaVersion":3,"operation":"ResetPasswordSealed","firstUseOnly":false}""")]
    [InlineData("""{"schemaVersion":3,"operation":"ResetPasswordScramble","firstUseOnly":true}""")]             // another operation
    [InlineData("""{"schemaVersion":3,"operation":"Enable","firstUseOnly":true}""")]
    [InlineData("""{"schemaVersion":4,"operation":"ResetPasswordSealed","firstUseOnly":true}""")]
    public async Task A_version_that_is_not_exactly_the_condition_it_stands_for_is_refused(string payload)
    {
        var (success, message) = await RunAsync(payload);
        Assert.False(success);
        Assert.Contains("unsupported schemaVersion", message);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"operation":"ResetPasswordSealed","firstUseOnly":true}""")]
    [InlineData("""{"schemaVersion":2,"operation":"DeleteObject","requireDisabled":true,"firstUseOnly":true}""")]
    public async Task The_condition_in_another_version_is_refused_and_never_overlooked(string payload)
    {
        var (success, message) = await RunAsync(payload);
        Assert.False(success);
        Assert.Contains("firstUseOnly is only taken", message);
    }

    [Fact]
    public async Task A_sealed_reset_for_the_first_use_is_known_and_goes_on_to_the_ordinary_checks()
    {
        var (success, message) = await RunAsync("""{"schemaVersion":3,"operation":"ResetPasswordSealed","firstUseOnly":true,"objectGuid":"not-a-guid"}""");
        Assert.False(success);
        Assert.DoesNotContain("schemaVersion", message);
        Assert.DoesNotContain("firstUseOnly", message);
    }

    [Fact]
    public void The_directory_is_asked_after_the_guards_and_before_the_password_is_made()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Conduit.Web"))) root = root.Parent;
        var source = File.ReadAllText(Path.Combine(root!.FullName, "src", "Conduit.Web", "Services", "AdAgentWriteExecutor.cs"));
        var body = source[source.IndexOf("private async Task<(bool, string)> DoResetPasswordAsync(", StringComparison.Ordinal)..];
        int At(string text) => body.IndexOf(text, StringComparison.Ordinal);
        Assert.True(At("sink.IsPasswordResetGuardedAsync(") > 0);
        Assert.True(At("p.FirstUseOnly == true && await sink.WhyNotFirstUseAsync(p.ObjectGuid!, ct) is { } used") > At("sink.IsPasswordResetGuardedAsync("));
        Assert.True(At("AgentPasswordGenerator.Generate(") > At("sink.WhyNotFirstUseAsync("));
    }

    [Fact]
    public void The_result_says_so_when_the_password_does_not_have_to_be_changed()
    {
        const string box = """{"alg":"A","sealedPassword":"abc"}""";
        Assert.Equal(box, AdAgentWriteExecutor.WithMustChange(box, failed: false));
        using var said = JsonDocument.Parse(AdAgentWriteExecutor.WithMustChange(box, failed: true));
        Assert.True(said.RootElement.GetProperty("mustChangeFailed").GetBoolean());
        Assert.Equal("abc", said.RootElement.GetProperty("sealedPassword").GetString());
    }
}
