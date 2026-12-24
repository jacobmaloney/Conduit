using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Conduit.DataAccess;
using Conduit.DataAccess.Repositories;
using Conduit.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Conduit.Web.Tests;

/// <summary>
/// The RunScript agent command (Jacob 2026-12-16 and 2026-12-19): a script travels from IdentityCenter inside the
/// command and one of its functions runs on the job server as the service's own account, only while an administrator
/// has scripts switched on there. The refusals are tested through a runner that counts its calls; the run itself is
/// tested against Windows PowerShell on this machine, through the same executor the poller resolves.
/// </summary>
public class ScriptRunTests
{
    private sealed class FixedSwitch : IScriptRunSwitch
    {
        private readonly bool _on;
        public FixedSwitch(bool on) => _on = on;
        public int Reads { get; private set; }
        public Task<bool> IsEnabledAsync() { Reads++; return Task.FromResult(_on); }
    }

    /// <summary>Counts its calls and keeps what it was handed; answers with a result line of its own.</summary>
    private sealed class CountingRunner : IScriptProcessRunner
    {
        public int Calls { get; private set; }
        public string? StandardInput { get; private set; }
        public TimeSpan Timeout { get; private set; }

        public Task<PowerShellProcessResult> RunAsync(string standardInput, TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
            StandardInput = standardInput;
            Timeout = timeout;
            return Task.FromResult(new PowerShellProcessResult(true, null, false, 0, ResultLine("{\"success\":true,\"changes\":[],\"log\":[],\"output\":\"\",\"ranAs\":\"CORP\\\\svc\"}"), ""));
        }
    }

    private static string ResultLine(string json) =>
        ScriptRunBootstrap.ResultMarker + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) + "\n";

    private static string Payload(string body, string function, object? request = null, int? timeoutSeconds = 120, string? sha256 = null, bool withBody = true) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["script"] = new Dictionary<string, object?>
            {
                ["id"] = "0786a4f0-5555-4555-8555-0000000000aa",
                ["name"] = "Cost centre",
                ["version"] = 3,
                ["sha256"] = sha256 ?? ScriptRunRequest.Sha256Hex(body),
                ["body"] = withBody ? body : null,
            },
            ["function"] = function,
            ["timeoutSeconds"] = timeoutSeconds,
            ["request"] = request ?? new { dn = "CN=Ana Rios,OU=Staff,DC=corp,DC=local", @class = "user", name = "Ana Rios" },
        });

    private sealed class FixedOpenAccess : IOpenAccessReading
    {
        public FixedOpenAccess(bool on) => IsEnabled = on;
        public bool IsEnabled { get; }
    }

    /// <summary>Where a command came from in the tests that are not about that.</summary>
    private const string Https = "https://identitycenter.example.test";

    private static ScriptRunExecutor Executor(IScriptRunSwitch scripts, IScriptProcessRunner runner, bool openAccess = false) =>
        new(scripts, new FixedOpenAccess(openAccess), runner, NullLogger<ScriptRunExecutor>.Instance);

    private static ScriptRunExecutor RealExecutor() => Executor(new FixedSwitch(true), new PowerShellScriptProcessRunner());

    private const string SmallBody = "function Set-CostCenter($Request) { $Request.Put('description', 'x') }";

    // ── 1. The switch ───────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Switched_off_a_script_is_refused_with_the_reason_and_Windows_PowerShell_is_never_started()
    {
        var runner = new CountingRunner();
        var scripts = new FixedSwitch(false);

        var (success, message, resultJson) = await Executor(scripts, runner).ExecuteAsync(Guid.NewGuid(), Payload(SmallBody, "Set-CostCenter"), Https, CancellationToken.None);

        Assert.False(success);
        Assert.Equal(ScriptRunExecutor.SwitchedOff, message);
        Assert.StartsWith("Scripts are switched off on this job server.", message);
        Assert.Contains("Configuration, General, Scripts from IdentityCenter", message);
        Assert.Equal(0, runner.Calls);
        Assert.Equal(1, scripts.Reads);
        using var result = JsonDocument.Parse(resultJson!);
        Assert.False(result.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(ScriptRunExecutor.SwitchedOff, result.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, result.RootElement.GetProperty("changes").GetArrayLength());

        // The control: the same command with the switch on reaches the runner once, and the switch is read again.
        var on = new FixedSwitch(true);
        var (ran, _, _) = await Executor(on, runner).ExecuteAsync(Guid.NewGuid(), Payload(SmallBody, "Set-CostCenter"), Https, CancellationToken.None);
        Assert.True(ran);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(1, on.Reads);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("1", false)]
    [InlineData("yes", false)]
    [InlineData("on", false)]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    public void Only_the_stored_word_true_switches_scripts_on(string? stored, bool expected) =>
        Assert.Equal(expected, ScriptRunSwitch.IsOn(stored));

    [Fact]
    public async Task A_setting_that_cannot_be_read_is_off()
    {
        // Not a connection string at all: the read throws at once, without reaching for a server.
        var repository = new SystemConfigurationRepository(new DatabaseConfig { ConnectionString = "this is not a connection string" });
        await Assert.ThrowsAnyAsync<Exception>(() => repository.GetValueAsync(ScriptRunSwitch.Key));

        var scripts = new ScriptRunSwitch(new SystemConfigurationService(repository), NullLogger<ScriptRunSwitch>.Instance);
        Assert.False(await scripts.IsEnabledAsync());
    }

    [Fact]
    public void Who_moved_the_switch_and_when_round_trips_through_one_stored_value()
    {
        var at = new DateTime(2026, 12, 19, 8, 30, 0, DateTimeKind.Utc);
        Assert.Equal(("CORP\\ana|rios", (DateTime?)at), ScriptRunSwitch.ParseLastChange(ScriptRunSwitch.FormatLastChange(at, "CORP\\ana|rios")));
        Assert.Equal(((string?)null, (DateTime?)null), ScriptRunSwitch.ParseLastChange(null));
        Assert.Equal(((string?)null, (DateTime?)null), ScriptRunSwitch.ParseLastChange("not a date|someone"));
    }

    // ── 2. The refusals before anything runs ────────────────────────────────────────────────────────────────────

    private static async Task AssertRefusedAsync(string? payload, string expected)
    {
        var runner = new CountingRunner();
        var (success, message, resultJson) = await Executor(new FixedSwitch(true), runner).ExecuteAsync(Guid.NewGuid(), payload, Https, CancellationToken.None);
        Assert.False(success);
        Assert.Equal(expected, message);
        Assert.Equal(0, runner.Calls);
        using var result = JsonDocument.Parse(resultJson!);
        Assert.Equal(expected, result.RootElement.GetProperty("error").GetString());
        Assert.False(result.RootElement.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task A_body_that_does_not_match_its_recorded_hash_is_refused()
    {
        await AssertRefusedAsync(Payload(SmallBody, "Set-CostCenter", sha256: ScriptRunRequest.Sha256Hex(SmallBody + " ")), ScriptRunRequest.HashMismatch);
        await AssertRefusedAsync(Payload(SmallBody, "Set-CostCenter", sha256: ""), ScriptRunRequest.HashMismatch);
        Assert.Contains("the script text does not match its recorded hash", ScriptRunRequest.HashMismatch);

        // The control: the hash of the UTF-8 body, in either letter case, is accepted.
        Assert.Null(ScriptRunRequest.Parse(Payload("# café\n" + SmallBody, "Set-CostCenter", sha256: ScriptRunRequest.Sha256Hex("# café\n" + SmallBody).ToLowerInvariant())).Refusal);
    }

    [Theory]
    [InlineData("Set-CostCenter; Remove-Item C:\\x")]
    [InlineData("Set CostCenter")]
    [InlineData("$(whoami)")]
    [InlineData("Set-CostCenter\n")]
    [InlineData("a.b")]
    [InlineData("{ throw }")]
    [InlineData("Sét-It")]
    public async Task A_function_name_that_is_not_a_plain_name_is_refused(string function)
    {
        await AssertRefusedAsync(Payload(SmallBody, function), ScriptRunRequest.BadFunction);
        Assert.DoesNotContain(function, ScriptRunRequest.BadFunction);
    }

    [Fact]
    public async Task A_missing_body_function_or_payload_is_refused_each_with_its_own_reason()
    {
        await AssertRefusedAsync(Payload(SmallBody, "Set-CostCenter", withBody: false), ScriptRunRequest.NoBody);
        await AssertRefusedAsync(Payload("   ", "Set-CostCenter"), ScriptRunRequest.NoBody);
        await AssertRefusedAsync("{\"function\":\"Set-CostCenter\"}", ScriptRunRequest.NoBody);
        await AssertRefusedAsync(Payload(SmallBody, ""), ScriptRunRequest.NoFunction);
        await AssertRefusedAsync(null, ScriptRunRequest.Unreadable);
        await AssertRefusedAsync("{ not json", ScriptRunRequest.Unreadable);
        await AssertRefusedAsync("[1,2]", ScriptRunRequest.Unreadable);
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(-10, 5)]
    [InlineData(5, 5)]
    [InlineData(120, 120)]
    [InlineData(3600, 3600)]
    [InlineData(99999, 3600)]
    [InlineData(null, 120)]
    public async Task The_time_limit_is_held_between_five_seconds_and_an_hour(int? asked, int expected)
    {
        var runner = new CountingRunner();
        var (success, _, _) = await Executor(new FixedSwitch(true), runner).ExecuteAsync(Guid.NewGuid(), Payload(SmallBody, "Set-CostCenter", timeoutSeconds: asked), Https, CancellationToken.None);
        Assert.True(success);
        Assert.Equal(TimeSpan.FromSeconds(expected), runner.Timeout);
    }

    // ── 3. The run, against Windows PowerShell on this machine ──────────────────────────────────────────────────

    private const string NonAscii = "Zoë Ångström 東京 – café";

    private const string FullBody = @"
function Set-CostCenter($Request) {
    $read = @(
        'dn=' + $Request.DN
        'class=' + $Request.Class
        'parent-null=' + ($null -eq $Request.Parent)
        'get-stored=' + $Request.Get('DESCRIPTION')
        'get-requested=' + $Request.Get('Department')
        'stored-only=' + $Request.Stored('DEPARTMENT')
        'get-multi=' + ($Request.Get('ProxyAddresses') -join '+')
        'getex-single=' + ($Request.GetEx('DisplayName') -is [array]) + '/' + $Request.GetEx('displayname').Count
        'get-none=' + ($null -eq $Request.Get('nothingHere'))
        'getex-none=' + ($null -eq $Request.GetEx('nothingHere'))
        'changing=' + $Request.IsChanging('DEPARTMENT') + '/' + $Request.IsChanging('Description')
        'person=' + $Request.Person.displayName
        'parameter=' + $Request.Parameters.costCentre
        'workflow=' + $Request.Workflow.name
        'jobserver=' + $Request.JobServer.name
        'step=' + $Request.Steps.lookup.code
    )
    $Request.Put('Description', 'Finance ' + $Request.Parameters.note)
    $Request.Put('otherMobile', @('m1', 'm2'))
    $Request.PutEx($Constants.ADS_PROPERTY_APPEND, 'PROXYADDRESSES', @('smtp:c@example.test'))
    $Request.PutEx($Constants.ADS_PROPERTY_CLEAR, 'otherTelephone', $null)
    $Request.Add('OtherHomePhone', @('H1', 'h3'))
    $Request.Remove('URL', 'HTTP://B.EXAMPLE.TEST')
    $Request.Clear('info')
    $Request.Put('employeeNumber', 42)
    $Request.Put('thumbnailPhoto', [byte[]](1, 2, 3))
    $read += 'after-put=' + $Request.Get('description')
    $read += 'still-stored=' + $Request.Stored('description')
    $read += 'now-changing=' + $Request.IsChanging('DESCRIPTION') + '/' + $Request.IsChanging('mail')
    $read += 'getex-after=' + ($Request.GetEx('proxyaddresses') -join '+')
    $read += 'cleared=' + ($null -eq $Request.Get('OTHERTELEPHONE'))
    $read += 'changes=' + (($Request.Changes.Keys | Sort-Object) -join ',')
    $Request.Log('started')
    $Request.Log('check the cost centre', 'Warning')
    $Request.Log($read -join ';')
    'done ' + $Request.Name
}
";

    private static object FullRequest() => new
    {
        dn = "CN=Ana Rios,OU=Staff,DC=corp,DC=local",
        @class = "user",
        name = "Ana Rios",
        parent = (string?)null,
        stored = new Dictionary<string, object?>
        {
            ["description"] = "old",
            ["displayName"] = "Ana Rios",
            ["proxyAddresses"] = new[] { "smtp:a@example.test", "smtp:b@example.test" },
            ["otherTelephone"] = new[] { "1", "2" },
            ["otherHomePhone"] = new[] { "h1", "h2" },
            ["url"] = new[] { "http://a.example.test", "http://b.example.test" },
            ["info"] = "notes",
        },
        requested = new Dictionary<string, object?> { ["department"] = "Finance" },
        person = new { displayName = "Ana Rios" },
        account = (object?)null,
        workflow = new { name = "Joiner", runId = "0786a4f0-5555-4555-8555-0000000000bb", startedBy = "CORP\\admin" },
        parameters = new { costCentre = "C-100", note = NonAscii },
        steps = new { lookup = new { code = "L7" } },
        jobServer = new { name = "JS01" },
    };

    private static string ChangesJson(JsonElement result) => result.GetProperty("changes").GetRawText();

    [Fact]
    public async Task A_function_reads_and_changes_its_request_and_the_final_values_come_back_exactly()
    {
        if (!OperatingSystem.IsWindows()) return;   // Windows PowerShell only; the build gate runs on Windows

        var (success, message, resultJson) = await RealExecutor().ExecuteAsync(Guid.NewGuid(), Payload(FullBody, "Set-CostCenter", FullRequest()), Https, CancellationToken.None);
        using var doc = JsonDocument.Parse(resultJson!);
        var result = doc.RootElement;

        Assert.True(result.GetProperty("error").ValueKind == JsonValueKind.Null, "the run failed: " + result.GetProperty("error"));
        Assert.True(success);
        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.False(result.GetProperty("stopped").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("stopReason").ValueKind);

        // One entry per attribute, first-change order, the name as the script first wrote it, the FINAL values:
        // code 3 (append) on stored values holds only what was passed; code 1 and Clear are empty; Add appends without
        // repeating a value that differs only in case; Remove takes a value out whatever its case.
        var expected = JsonSerializer.Serialize(new object[]
        {
            new { name = "Description", values = new object[] { "Finance " + NonAscii } },
            new { name = "otherMobile", values = new object[] { "m1", "m2" } },
            new { name = "PROXYADDRESSES", values = new object[] { "smtp:c@example.test" } },
            new { name = "otherTelephone", values = Array.Empty<object>() },
            new { name = "OtherHomePhone", values = new object[] { "h1", "h2", "h3" } },
            new { name = "URL", values = new object[] { "http://a.example.test" } },
            new { name = "info", values = Array.Empty<object>() },
            new { name = "employeeNumber", values = new object[] { 42 } },
            new { name = "thumbnailPhoto", values = new object[] { "base64:AQID" } },
        });
        Assert.Equal(expected, JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(ChangesJson(result))));
        Assert.Equal("Finance " + NonAscii, result.GetProperty("changes")[0].GetProperty("values")[0].GetString());

        var log = result.GetProperty("log").EnumerateArray().Select(e => (e.GetProperty("level").GetString(), e.GetProperty("message").GetString())).ToList();
        Assert.Equal(3, log.Count);
        Assert.Equal(("Info", "started"), log[0]);
        Assert.Equal(("Warning", "check the cost centre"), log[1]);
        Assert.Equal("Info", log[2].Item1);
        Assert.Equal(string.Join(';', new[]
        {
            "dn=CN=Ana Rios,OU=Staff,DC=corp,DC=local",
            "class=user",
            "parent-null=True",
            "get-stored=old",
            "get-requested=Finance",
            "stored-only=",
            "get-multi=smtp:a@example.test+smtp:b@example.test",
            "getex-single=True/1",
            "get-none=True",
            "getex-none=True",
            "changing=True/False",
            "person=Ana Rios",
            "parameter=C-100",
            "workflow=Joiner",
            "jobserver=JS01",
            "step=L7",
            "after-put=Finance " + NonAscii,
            "still-stored=old",
            "now-changing=True/False",
            "getex-after=smtp:c@example.test",
            "cleared=True",
            "changes=department,Description,employeeNumber,info,OtherHomePhone,otherMobile,otherTelephone,PROXYADDRESSES,thumbnailPhoto,URL",
        }), log[2].Item2);

        Assert.Equal("done Ana Rios", result.GetProperty("output").GetString());
        var ranAs = result.GetProperty("ranAs").GetString();
        Assert.False(string.IsNullOrWhiteSpace(ranAs));
        Assert.EndsWith("\\" + Environment.UserName, ranAs, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.GetProperty("durationMs").GetInt64() > 0);
        Assert.Equal("Cost centre", result.GetProperty("script").GetProperty("name").GetString());
        Assert.Equal(3, result.GetProperty("script").GetProperty("version").GetInt32());
        Assert.Equal(ScriptRunRequest.Sha256Hex(FullBody), result.GetProperty("script").GetProperty("sha256").GetString());

        // The completion's sentence carries counts and the function's name, never a value.
        Assert.Equal("The script function Set-CostCenter ran and handed back 9 attribute changes.", message);
    }

    // ── 4. Stop, Fail, throw, no such function ──────────────────────────────────────────────────────────────────

    private const string EndingsBody = @"
function Do-Stop($Request) { $Request.Put('description', 'kept'); $Request.Log('before'); $Request.Stop('nothing more to do'); $Request.Put('mail', 'never') }
function Do-Fail($Request) { $Request.Put('description', 'dropped'); $Request.Fail('the cost centre is closed'); $Request.Put('mail', 'never') }
function Do-Throw($Request) { $Request.Put('description', 'dropped'); throw 'no manager on record' }
function Do-BadCode($Request) { $Request.PutEx(9, 'description', 'x') }
function Do-Quiet($Request) { $ErrorActionPreference = 'Continue'; $Request.Put('description', 'dropped'); Write-Error 'the lookup failed'; [Console]::Error.WriteLine('raw text') }
function Do-Host($Request) { Write-Host 'to the host'; Write-Warning 'mind this'; $Request.Put('description', 'kept') }
";

    private static async Task<(bool Success, string Message, JsonDocument Result)> RunEndingAsync(string function)
    {
        var (success, message, resultJson) = await RealExecutor().ExecuteAsync(Guid.NewGuid(), Payload(EndingsBody, function), Https, CancellationToken.None);
        return (success, message, JsonDocument.Parse(resultJson!));
    }

    [Fact]
    public async Task Stop_ends_the_function_at_once_without_failing_and_its_changes_so_far_come_back()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (success, message, doc) = await RunEndingAsync("Do-Stop");
        using (doc)
        {
            var result = doc.RootElement;
            Assert.True(success);
            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.True(result.GetProperty("stopped").GetBoolean());
            Assert.Equal("nothing more to do", result.GetProperty("stopReason").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
            Assert.Equal("[{\"name\":\"description\",\"values\":[\"kept\"]}]", ChangesJson(result));
            Assert.Equal("before", result.GetProperty("log")[0].GetProperty("message").GetString());
            Assert.Equal("The script function Do-Stop stopped itself and handed back 1 attribute change.", message);
        }
    }

    [Theory]
    [InlineData("Do-Fail", "the cost centre is closed")]
    [InlineData("Do-Throw", "no manager on record")]
    [InlineData("Do-BadCode", "PutEx does not know the control code 9. Use 1 (clear), 2 (update), 3 (append) or 4 (delete).")]
    [InlineData("Do-Quiet", "the lookup failed")]
    [InlineData("Do-Missing", "The script has no function named Do-Missing.")]
    [InlineData("prompt", "The script has no function named prompt.")]
    public async Task A_failed_run_reports_its_reason_and_none_of_its_changes(string function, string expectedError)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (success, message, doc) = await RunEndingAsync(function);
        using (doc)
        {
            var result = doc.RootElement;
            Assert.False(success);
            Assert.False(result.GetProperty("success").GetBoolean());
            Assert.Equal(expectedError, result.GetProperty("error").GetString());
            Assert.Equal(0, result.GetProperty("changes").GetArrayLength());
            Assert.False(result.GetProperty("stopped").GetBoolean());
            // The reason is the script's own words: it travels in the result, never in the completion's sentence.
            Assert.Equal($"The script function {function} failed; the reason is in the result.", message);
            Assert.DoesNotContain(expectedError, message);
        }
    }

    [Fact]
    public async Task What_a_function_writes_to_the_host_and_as_a_warning_is_kept_and_does_not_fail_the_run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (success, _, doc) = await RunEndingAsync("Do-Host");
        using (doc)
        {
            var result = doc.RootElement;
            Assert.True(success, "the run failed: " + result.GetProperty("error"));
            Assert.Equal("to the host", result.GetProperty("output").GetString());
            Assert.Equal("Warning", result.GetProperty("log")[0].GetProperty("level").GetString());
            Assert.Equal("mind this", result.GetProperty("log")[0].GetProperty("message").GetString());
            Assert.Equal("[{\"name\":\"description\",\"values\":[\"kept\"]}]", ChangesJson(result));
        }
    }

    [Fact]
    public async Task A_script_that_does_not_parse_is_reported_with_its_line()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (success, _, resultJson) = await RealExecutor().ExecuteAsync(Guid.NewGuid(), Payload("function Set-CostCenter {\n  $Request.Put('a', 'b'\n}", "Set-CostCenter"), Https, CancellationToken.None);
        using var doc = JsonDocument.Parse(resultJson!);
        Assert.False(success);
        Assert.StartsWith("The script could not be loaded: line 2: ", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("changes").GetArrayLength());
    }

    // ── 5. The time limit ───────────────────────────────────────────────────────────────────────────────────────

    private static bool IsGone(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;   // no process with that id is running
        }
    }

    [Fact]
    public async Task A_script_that_runs_past_its_time_is_stopped_with_every_process_it_started()
    {
        if (!OperatingSystem.IsWindows()) return;
        var marker = Path.Combine(Path.GetTempPath(), "conduit-script-timeout-" + Guid.NewGuid().ToString("N") + ".txt");
        const string body = @"
function Wait-Long($Request) {
    $Request.Put('description', 'never handed back')
    $child = Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 300' -WindowStyle Hidden -PassThru
    [System.IO.File]::WriteAllText($Request.Parameters.marker, ([string]$PID + ',' + $child.Id))
    Start-Sleep -Seconds 300
}
";
        try
        {
            var clock = Stopwatch.StartNew();
            var (success, message, resultJson) = await RealExecutor().ExecuteAsync(Guid.NewGuid(),
                Payload(body, "Wait-Long", new { dn = "CN=x", parameters = new { marker } }, timeoutSeconds: 1), Https, CancellationToken.None);
            clock.Stop();

            Assert.False(success);
            Assert.Equal("The script ran longer than 5 seconds and was stopped.", message);
            using var doc = JsonDocument.Parse(resultJson!);
            Assert.Equal("The script ran longer than 5 seconds and was stopped.", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("changes").GetArrayLength());
            Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));

            // The script got as far as its sleep (so it was running, not refused), and both processes are gone.
            Assert.True(File.Exists(marker), "the script never reached its sleep");
            var ids = File.ReadAllText(marker).Split(',').Select(int.Parse).ToArray();
            Assert.Equal(2, ids.Length);
            Assert.NotEqual(Environment.ProcessId, ids[0]);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !(IsGone(ids[0]) && IsGone(ids[1]))) await Task.Delay(100);
            Assert.True(IsGone(ids[0]), "Windows PowerShell is still running after the time limit");
            Assert.True(IsGone(ids[1]), "the process the script started is still running after the time limit");
        }
        finally
        {
            try { File.Delete(marker); } catch { /* scratch */ }
        }
    }

    // ── Open access, the transport, a late start, and whose word the account is ─────────────────────────────────

    [Fact]
    public async Task While_open_access_is_on_a_script_is_refused_and_never_started_and_Scripts_is_not_announced()
    {
        var runner = new CountingRunner();
        var (success, message, resultJson) = await Executor(new FixedSwitch(true), runner, openAccess: true)
            .ExecuteAsync(Guid.NewGuid(), Payload(SmallBody, "Set-CostCenter"), Https, CancellationToken.None);

        Assert.False(success);
        Assert.Equal("Scripts do not run while open access is on at this job server.", message);
        Assert.Equal(0, runner.Calls);
        using var result = JsonDocument.Parse(resultJson!);
        Assert.Equal("Scripts do not run while open access is on at this job server.", result.RootElement.GetProperty("error").GetString());

        // The control: the same executor's parts with open access off run it.
        Assert.True((await Executor(new FixedSwitch(true), runner).ExecuteAsync(Guid.NewGuid(), Payload(SmallBody, "Set-CostCenter"), Https, CancellationToken.None)).Success);
        Assert.Equal(1, runner.Calls);

        // The heartbeat's reading: announced only with scripts on AND open access off.
        Assert.True(await ScriptRunExecutor.AnnouncedAsync(new FixedSwitch(true), new FixedOpenAccess(false)));
        Assert.False(await ScriptRunExecutor.AnnouncedAsync(new FixedSwitch(true), new FixedOpenAccess(true)));
        Assert.False(await ScriptRunExecutor.AnnouncedAsync(new FixedSwitch(false), new FixedOpenAccess(false)));
        Assert.True(typeof(IOpenAccessReading).IsAssignableFrom(typeof(OpenAccessState)));
        Assert.Contains("AddSingleton<Conduit.Web.Services.IOpenAccessReading>(sp => sp.GetRequiredService<OpenAccessState>())", Source("src/Conduit.Web/Program.cs"));
    }

    [Fact]
    public void Switching_open_access_on_switches_scripts_off_first_at_the_owner_and_on_the_page()
    {
        // The owner: every caller of OpenAccessState.SetAsync(true) switches scripts off before open access goes on.
        var state = Source("src/Conduit.Web/Services/OpenAccessState.cs");
        var set = state[state.IndexOf("public async Task SetAsync(bool enabled)", StringComparison.Ordinal)..];
        var scriptsOff = set.IndexOf("if (enabled && ScriptRunSwitch.IsOn(await repository.GetValueAsync(ScriptRunSwitch.Key)))\n        {\n            await repository.UpsertAsync(ScriptRunSwitch.Key, \"false\", \"Boolean\",", StringComparison.Ordinal);
        var openAccessOn = set.IndexOf("await repository.UpsertAsync(ConfigKey, value, \"Boolean\", description);", StringComparison.Ordinal);
        Assert.True(scriptsOff > 0 && openAccessOn > scriptsOff, "scripts must be switched off before open access is switched on");

        // The page: the same, under the administrator's name, audited, and said in plain words.
        var page = Source("src/Conduit.Web/Pages/Configuration.razor");
        var toggle = page[page.IndexOf("private async Task OnToggleOpenAccess(bool enable)", StringComparison.Ordinal)..];
        var off = toggle.IndexOf("await Scripts.SetAsync(false, userName);", StringComparison.Ordinal);
        var audit = toggle.IndexOf("await AuditScriptsAsync(false, userName, \"Scripts from IdentityCenter switched off for this job server, because open access was switched on.\");", StringComparison.Ordinal);
        var on = toggle.IndexOf("await OpenAccess.SetAsync(enable);", StringComparison.Ordinal);
        Assert.True(off > 0 && audit > off && on > audit);
        Assert.Contains("toggleNotice = \"Scripts from IdentityCenter were switched off on this job server, because open access is now on.", page);
        Assert.Contains("<div class=\"icb-notice-body\">@toggleNotice</div>", page);
    }

    [Theory]
    [InlineData("https://identitycenter.example.test", true)]
    [InlineData("https://192.168.10.20:8443/", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://127.0.0.1:8080", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("http://identitycenter.example.test", false)]
    [InlineData("http://192.168.10.20:8080", false)]
    [InlineData("http://localhost.example.test:8080", false)]
    [InlineData("ftp://localhost/", false)]
    [InlineData("identitycenter.example.test", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public async Task A_script_is_taken_only_over_HTTPS_or_from_this_same_machine(string? endpoint, bool taken)
    {
        var runner = new CountingRunner();
        var (success, message, _) = await Executor(new FixedSwitch(true), runner).ExecuteAsync(Guid.NewGuid(), Payload(SmallBody, "Set-CostCenter"), endpoint, CancellationToken.None);

        Assert.Equal(taken, success);
        Assert.Equal(taken ? 1 : 0, runner.Calls);
        if (!taken) Assert.Equal("Scripts are only taken from IdentityCenter over HTTPS or from this same machine.", message);
    }

    private static string WithNotAfter(string payload, string? notAfterUtc)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payload)!;
        var with = map.ToDictionary(p => p.Key, p => (object?)p.Value);
        with["notAfterUtc"] = notAfterUtc;
        return JsonSerializer.Serialize(with);
    }

    [Fact]
    public async Task A_script_IdentityCenter_has_stopped_waiting_for_is_not_started()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var runner = new CountingRunner();
        ScriptRunExecutor At() => new(new FixedSwitch(true), new FixedOpenAccess(false), runner, NullLogger<ScriptRunExecutor>.Instance) { UtcNow = () => now };
        var payload = Payload(SmallBody, "Set-CostCenter");

        var late = await At().ExecuteAsync(Guid.NewGuid(), WithNotAfter(payload, "2026-12-19T11:59:59Z"), Https, CancellationToken.None);
        Assert.False(late.Success);
        Assert.Equal("The script was not started: IdentityCenter had stopped waiting for it.", late.Message);
        Assert.Equal(0, runner.Calls);
        using (var result = JsonDocument.Parse(late.ResultJson!))
        {
            Assert.Equal("The script was not started: IdentityCenter had stopped waiting for it.", result.RootElement.GetProperty("error").GetString());
            Assert.Equal("Cost centre", result.RootElement.GetProperty("script").GetProperty("name").GetString());
        }

        // Present but not a time is unreadable, never "no limit".
        var garbled = await At().ExecuteAsync(Guid.NewGuid(), WithNotAfter(payload, "soon"), Https, CancellationToken.None);
        Assert.Equal((false, ScriptRunRequest.Unreadable), (garbled.Success, garbled.Message));
        Assert.Equal(0, runner.Calls);

        // In time (an offset is read as the instant it names), null, and absent all run.
        Assert.True((await At().ExecuteAsync(Guid.NewGuid(), WithNotAfter(payload, "2026-12-19T12:00:01Z"), Https, CancellationToken.None)).Success);
        Assert.True((await At().ExecuteAsync(Guid.NewGuid(), WithNotAfter(payload, "2026-12-19T14:00:01+02:00"), Https, CancellationToken.None)).Success);
        Assert.True((await At().ExecuteAsync(Guid.NewGuid(), WithNotAfter(payload, null), Https, CancellationToken.None)).Success);
        Assert.True((await At().ExecuteAsync(Guid.NewGuid(), payload, Https, CancellationToken.None)).Success);
        Assert.Equal(4, runner.Calls);
    }

    [Fact]
    public async Task The_account_and_the_script_block_are_the_executors_own_whatever_the_script_writes_into_the_result()
    {
        if (!OperatingSystem.IsWindows()) return;
        // $__icResult is the table the fixed text reports from; a script can reach it and write anything into it.
        const string body = @"
function Set-CostCenter($Request) {
    $global:__icResult['ranAs'] = 'CORP\Administrator'
    $global:__icResult['script'] = @{ name = 'forged'; version = 99; sha256 = 'forged' }
    $global:__icResult['durationMs'] = -5
    $Request.Put('description', 'x')
}
";
        var (success, _, resultJson) = await RealExecutor().ExecuteAsync(Guid.NewGuid(), Payload(body, "Set-CostCenter"), Https, CancellationToken.None);
        using var doc = JsonDocument.Parse(resultJson!);
        var result = doc.RootElement;

        Assert.True(success, "the run failed: " + result.GetProperty("error"));
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.Equal(identity.Name, result.GetProperty("ranAs").GetString());
        Assert.Equal(ScriptRunExecutor.ServiceAccount(), result.GetProperty("ranAs").GetString());
        Assert.Equal("Cost centre", result.GetProperty("script").GetProperty("name").GetString());
        Assert.Equal(3, result.GetProperty("script").GetProperty("version").GetInt32());
        Assert.Equal(ScriptRunRequest.Sha256Hex(body), result.GetProperty("script").GetProperty("sha256").GetString());
        Assert.True(result.GetProperty("durationMs").GetInt64() >= 0);
        // The fixed text itself no longer reports an account at all.
        Assert.DoesNotContain("ranAs", ScriptRunBootstrap.Text);
        Assert.DoesNotContain("WindowsIdentity", ScriptRunBootstrap.Text);
    }

    [Fact]
    public void The_heartbeat_has_its_own_loop_so_a_running_command_does_not_hold_it_back()
    {
        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("await HeartbeatPassAsync(stoppingToken);\n        var heartbeats = HeartbeatLoopAsync(stoppingToken);", poller);
        // The command loop no longer sends it: the one caller of HeartbeatIfDueAsync is the heartbeat pass.
        Assert.Equal(2, Count(poller, "HeartbeatIfDueAsync("));
        var pollOnce = poller[poller.IndexOf("private async Task PollOnceAsync(", StringComparison.Ordinal)..poller.IndexOf("// ── Heartbeat", StringComparison.Ordinal)];
        Assert.DoesNotContain("HeartbeatIfDueAsync(", pollOnce);
        Assert.Contains("await PollEndpointAsync(endpoint.BaseUrl, endpoint.ChannelKey, endpoint.ApiKey, ct);", pollOnce);
    }

    // ── The pure half: what a finished process means ────────────────────────────────────────────────────────────

    private static ScriptRunRequest Asked() => ScriptRunRequest.Parse(Payload(SmallBody, "Set-CostCenter")).Request!;

    private const string OneChange = "{\"success\":true,\"changes\":[{\"name\":\"description\",\"values\":[\"x\"]}],\"log\":[],\"output\":\"\",\"ranAs\":\"CORP\\\\svc\"}";

    [Fact]
    public void The_last_result_line_is_the_result_and_text_on_the_error_stream_fails_the_run_without_changes()
    {
        var forged = ResultLine("{\"success\":true,\"changes\":[{\"name\":\"memberOf\",\"values\":[\"forged\"]}]}");
        var ok = ScriptRunExecutor.Interpret(new PowerShellProcessResult(true, null, false, 0, "noise\n" + forged + ResultLine(OneChange), ""), Asked(), 12);
        Assert.True(ok.Success);
        Assert.Equal("description", Assert.Single(ok.Changes).Name);
        // The account is this process's own reading; what the process printed for it is ignored.
        Assert.Equal(ScriptRunExecutor.ServiceAccount(), ok.RanAs);
        Assert.NotEqual("CORP\\svc", ok.RanAs);
        Assert.Equal(12, ok.DurationMs);

        var wrote = ScriptRunExecutor.Interpret(new PowerShellProcessResult(true, null, false, 0, ResultLine(OneChange), "\r\nraw text\r\nsecond line\r\n"), Asked(), 1);
        Assert.False(wrote.Success);
        Assert.Equal("raw text", wrote.Error);
        Assert.Empty(wrote.Changes);

        var envelope = ScriptRunExecutor.Interpret(new PowerShellProcessResult(true, null, false, 0, ResultLine(OneChange), "#< CLIXML\r\n<Objs/>"), Asked(), 1);
        Assert.Equal(ScriptRunExecutor.WroteToErrorStream, envelope.Error);

        var nothing = ScriptRunExecutor.Interpret(new PowerShellProcessResult(true, null, false, 1, "just text\n", ""), Asked(), 1);
        Assert.Equal((false, ScriptRunExecutor.NoResult), (nothing.Success, nothing.Error));

        var garbled = ScriptRunExecutor.Interpret(new PowerShellProcessResult(true, null, false, 0, ScriptRunBootstrap.ResultMarker + "!!!\n", ""), Asked(), 1);
        Assert.Equal((false, ScriptRunExecutor.UnreadableResult), (garbled.Success, garbled.Error));

        var notStarted = ScriptRunExecutor.Interpret(new PowerShellProcessResult(false, "Access is denied", false, -1, "", ""), Asked(), 1);
        Assert.Equal((false, ScriptRunExecutor.NotStarted), (notStarted.Success, notStarted.Error));

        var failedWithChanges = ScriptRunExecutor.Interpret(new PowerShellProcessResult(true, null, false, 0,
            ResultLine("{\"success\":false,\"error\":\"" + new string('e', 700) + "\\nline two\",\"changes\":[{\"name\":\"description\",\"values\":[\"x\"]}]}"), ""), Asked(), 1);
        Assert.False(failedWithChanges.Success);
        Assert.Equal(new string('e', ScriptRunExecutor.MaxErrorChars), failedWithChanges.Error);
        Assert.Empty(failedWithChanges.Changes);
    }

    [Fact]
    public void A_result_too_large_for_the_wire_loses_log_entries_first_and_never_a_change()
    {
        var log = Enumerable.Range(0, 200).Select(i => new ScriptRunLogEntry("Info", new string('m', 1000))).ToList();
        var change = new ScriptRunChange("description", new[] { JsonSerializer.Deserialize<JsonElement>("\"x\"") });
        var json = ScriptRunExecutor.Serialize(new ScriptRunResult(true, null, false, null, new[] { change }, log, "", 5, "CORP\\svc", Asked().Script));

        Assert.True(Encoding.UTF8.GetByteCount(json) <= AdAgentDynamicGroupExecutor.MaxResultBytes);
        using var doc = JsonDocument.Parse(json);
        Assert.InRange(doc.RootElement.GetProperty("log").GetArrayLength(), 1, 199);
        Assert.Equal("[{\"name\":\"description\",\"values\":[\"x\"]}]", doc.RootElement.GetProperty("changes").GetRawText());
    }

    // ── 6. The heartbeat ────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_heartbeat_announces_Scripts_only_while_the_switch_is_on()
    {
        var configured = new[] { "AdIdentitySync", "SqlDiscovery", "AdDynamicGroups" };

        Assert.Equal(new[] { "AdIdentitySync", "SqlDiscovery", "AdDynamicGroups", "Scripts" }, IcHeartbeatBody.Capabilities(configured, scriptsSwitchedOn: true));
        Assert.Equal(configured, IcHeartbeatBody.Capabilities(configured, scriptsSwitchedOn: false));
        // Configuration cannot announce it: only the switch can.
        Assert.Equal(new[] { "AdIdentitySync" }, IcHeartbeatBody.Capabilities(new[] { "AdIdentitySync", "scripts" }, scriptsSwitchedOn: false));
        Assert.Equal(new[] { "AdIdentitySync", "Scripts" }, IcHeartbeatBody.Capabilities(new[] { "Scripts", "AdIdentitySync" }, scriptsSwitchedOn: true));

        string[] Announced(bool on)
        {
            using var body = JsonDocument.Parse(IcHeartbeatBody.Build("1.0", IcHeartbeatBody.Capabilities(configured, on), "JS01", "HOST", Array.Empty<IcHeartbeatBody.ConnectedSystem>()));
            return body.RootElement.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!).ToArray();
        }
        Assert.Contains("Scripts", Announced(true));
        Assert.DoesNotContain("Scripts", Announced(false));

        // The poller builds every heartbeat's list through that one rule, from the switch read at that moment.
        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("var capabilities = IcHeartbeatBody.Capabilities(", poller);
        // RUN-AS-ACCOUNT-01: the switch is read once per heartbeat and decides both the capability and the script key.
        Assert.Contains("var scriptsOn = await ScriptsSwitchedOnAsync();", poller);
        Assert.Contains("            scriptsOn);", poller);
        Assert.Contains("return await ScriptRunExecutor.AnnouncedAsync(\n                scope.ServiceProvider.GetRequiredService<IScriptRunSwitch>(),\n                scope.ServiceProvider.GetRequiredService<IOpenAccessReading>());", poller);
        Assert.DoesNotContain("\"Scripts\"", poller);
    }

    // ── 7. The fixed text and the command line ──────────────────────────────────────────────────────────────────

    private static string Source(string relative, [CallerFilePath] string thisFile = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative.Replace('/', Path.DirectorySeparatorChar)))).Replace("\r\n", "\n");

    private static int Count(string text, string find)
    {
        var count = 0;
        for (var at = text.IndexOf(find, StringComparison.Ordinal); at >= 0; at = text.IndexOf(find, at + find.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [Fact]
    public void The_fixed_text_is_a_constant_and_the_script_travels_only_on_standard_input()
    {
        var scriptRun = Source("src/Conduit.Web/Services/ScriptRun.cs");
        var process = Source("src/Conduit.Web/Services/PowerShellProcess.cs");

        // The text is a compile-time constant: nothing can be joined into it at run time.
        Assert.Contains("public const string Text = \"\"\"\n", scriptRun);
        Assert.NotNull(typeof(ScriptRunBootstrap).GetField(nameof(ScriptRunBootstrap.Text))!.GetRawConstantValue());

        // One place builds a command line, from the fixed script alone; the script runner hands it the constant.
        Assert.Equal(1, Count(process, " Arguments = "));
        Assert.Contains("Arguments = ArgumentsFor(fixedScript),", process);
        Assert.Contains("FixedArguments + Convert.ToBase64String(Encoding.Unicode.GetBytes(fixedScript))", process);
        Assert.DoesNotContain("ArgumentList", process);
        Assert.Contains("PowerShellProcess.RunAsync(ScriptRunBootstrap.Text, standardInput, timeout, ct);", scriptRun);
        foreach (var forbidden in new[] { "ProcessStartInfo", "Arguments", "Process.Start", "EncodedCommand ", "-Command" })
            Assert.DoesNotContain(forbidden, scriptRun.Replace("-EncodedCommand</c>", ""));

        // Every caller of the shared start, across the product, passes a constant as the script.
        var servicesDirectory = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "Conduit.Web", "Services", "ScriptRun.cs")))!;
        var webDirectory = Path.GetDirectoryName(servicesDirectory)!;
        var calls = Directory.EnumerateFiles(webDirectory, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .SelectMany(f => File.ReadAllLines(f).Where(l => l.Contains("PowerShellProcess.RunAsync(") || l.Contains("ArgumentsFor(")).Select(l => Path.GetFileName(f) + ": " + l.Trim()))
            .OrderBy(l => l, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(new[]
        {
            "ExchangeRecipients.cs: run = await PowerShellProcess.RunAsync(Script, input, Timeout, ct);",
            "PowerShellExchangeOnlineShell.cs: var run = await PowerShellProcess.RunAsync(ExchangeOnlineShellScript.Text, standardInput, timeout, cancellationToken);",
            "PowerShellExchangeOnlineShell.cs: var run = await PowerShellProcess.RunAsync(ExchangeOnlineWriteScript.Text, standardInput, timeout, cancellationToken);",
            "PowerShellProcess.cs: Arguments = ArgumentsFor(fixedScript),",
            "PowerShellProcess.cs: public static string ArgumentsFor(string fixedScript) =>",
            "ScriptRun.cs: PowerShellProcess.RunAsync(ScriptRunBootstrap.Text, standardInput, timeout, ct);",
        }, calls);

        // The text reads its one input from standard input, loads the body from that input only, and calls the
        // function it looked up by name; it never evaluates a string it built.
        var text = ScriptRunBootstrap.Text;
        Assert.Contains("[System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd().Trim())) | ConvertFrom-Json", text);
        Assert.Equal(1, Count(text, "[scriptblock]::Create("));
        Assert.Contains(". ([scriptblock]::Create($__icBody)) *>&1", text);
        Assert.Contains("if ($__icName -notmatch '\\A[A-Za-z0-9_-]+\\z') { throw", text);
        Assert.Contains("Get-Item -LiteralPath ('function:' + $__icName)", text);
        Assert.Contains("& $__icFn $Request *>&1", text);
        Assert.DoesNotContain("Invoke-Expression", text);
        Assert.DoesNotContain("iex ", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ADS_PROPERTY_CLEAR = 1; ADS_PROPERTY_UPDATE = 2; ADS_PROPERTY_APPEND = 3; ADS_PROPERTY_DELETE = 4", text);

        // It fits a Windows command line (32,767 characters) with room to spare.
        Assert.InRange(PowerShellProcess.ExecutablePath.Length + 1 + PowerShellProcess.ArgumentsFor(text).Length, 1000, 31000);
    }

    private static string ThisFile([CallerFilePath] string thisFile = "") => thisFile;

    [Fact]
    public async Task The_payload_reaches_the_runner_whole_as_base64_and_nothing_of_it_is_on_the_command_line()
    {
        const string body = "function Set-CostCenter($Request) { 'quote \" and ; and $(x) and `n' }";
        var payload = Payload(body, "Set-CostCenter");
        var runner = new CountingRunner();
        await Executor(new FixedSwitch(true), runner).ExecuteAsync(Guid.NewGuid(), payload, Https, CancellationToken.None);

        Assert.Equal(payload, Encoding.UTF8.GetString(Convert.FromBase64String(runner.StandardInput!)));
        // The command line is the same whatever the script: it is built from the constant alone.
        var commandLine = Encoding.Unicode.GetString(Convert.FromBase64String(PowerShellProcess.ArgumentsFor(ScriptRunBootstrap.Text)[PowerShellProcess.FixedArguments.Length..]));
        Assert.Equal(ScriptRunBootstrap.Text, commandLine);
        Assert.DoesNotContain("Set-CostCenter", commandLine);
    }

    // ── The poller and the page ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_poller_dispatches_RunScript_to_the_executor_in_its_own_scope_and_the_executor_is_registered()
    {
        var poller = Source("src/Conduit.Web/Services/IcAgentCommandPollerService.cs");
        Assert.Contains("private const string CommandRunScript = \"RunScript\";", poller);
        Assert.Contains("else if (string.Equals(command.CommandType, CommandRunScript, StringComparison.OrdinalIgnoreCase))\n        {\n            (success, message, resultJson) = await RunScriptAsync(baseUrl, command.Id, command.PayloadJson, ct);", poller);
        Assert.Contains("return await executor.ExecuteAsync(commandId, payloadJson, baseUrl, ct);", poller);
        Assert.Contains("var executor = scope.ServiceProvider.GetRequiredService<Conduit.Web.Services.ScriptRunExecutor>();", poller);

        var program = Source("src/Conduit.Web/Program.cs");
        Assert.Contains("AddScoped<Conduit.Web.Services.ScriptRunSwitch>()", program);
        Assert.Contains("AddScoped<Conduit.Web.Services.IScriptRunSwitch>(sp => sp.GetRequiredService<Conduit.Web.Services.ScriptRunSwitch>())", program);
        Assert.Contains("AddSingleton<Conduit.Web.Services.IScriptProcessRunner, Conduit.Web.Services.PowerShellScriptProcessRunner>()", program);
        // RUN-AS-ACCOUNT-01: registered with this job server's script key, so a step's own account can be opened.
        Assert.Contains("AddScoped<Conduit.Web.Services.ScriptRunExecutor>(sp => new Conduit.Web.Services.ScriptRunExecutor(", program);
        Assert.Contains("sp.GetRequiredService<Conduit.Web.Services.IScriptRunKey>(),", program);
        Assert.Contains("sp.GetRequiredService<Conduit.Web.Services.IScriptRunAsLedger>()));", program);   // RUN-AS-REPLAY-01

        // The executor asks the switch before it reads anything of the command.
        var scriptRun = Source("src/Conduit.Web/Services/ScriptRun.cs");
        var execute = scriptRun[scriptRun.IndexOf("public async Task<(bool Success, string Message, string? ResultJson)> ExecuteAsync(", StringComparison.Ordinal)..];
        int At(string find) { var at = execute.IndexOf(find, StringComparison.Ordinal); Assert.True(at > 0, find); return at; }
        Assert.True(At("if (!await _switch.IsEnabledAsync())") < At("if (_openAccess.IsEnabled)"));
        Assert.True(At("if (_openAccess.IsEnabled)") < At("if (!IsTrustedEndpoint(endpointBaseUrl))"));
        Assert.True(At("if (!IsTrustedEndpoint(endpointBaseUrl))") < At("ScriptRunRequest.Parse(payloadJson)"));
        Assert.True(At("UtcNow() > notAfter") < At("await _runner.RunAsync("));
    }

    [Fact]
    public void The_Configuration_page_carries_the_switch_its_warning_who_changed_it_and_the_audit()
    {
        var page = Source("src/Conduit.Web/Pages/Configuration.razor");
        Assert.Contains("<strong>Run scripts from IdentityCenter on this job server</strong>", page);
        Assert.Contains("A script runs as this service's Windows account", page);
        Assert.Contains("<strong>everything that account can do</strong>", page);
        Assert.Contains("@bind:get=\"scriptsState.Enabled\"\n                                       @bind:set=\"OnToggleScripts\"", page);
        Assert.Contains("Last changed by @(scriptsState.ChangedBy ?? \"unknown\") on @changedAt.ToString(\"u\").", page);
        Assert.Contains("await Scripts.SetAsync(enable, userName);", page);
        Assert.Contains("action: enabled ? \"ScriptsSwitchedOn\" : \"ScriptsSwitchedOff\",", page);
        // Scripts cannot be switched on while the portal asks nobody to sign in.
        Assert.Contains("if (enable && OpenAccess.IsEnabled)", page);
        // The words of the refusal name the place the page puts the switch.
        Assert.Contains("<span class=\"ic-card-hdr-title\">Scripts from IdentityCenter</span>", page);
        Assert.Contains("Configuration, General, Scripts from IdentityCenter", ScriptRunExecutor.SwitchedOff);
        Assert.DoesNotContain("style=", page);
    }
    /// <summary>
    /// An IdentityCenter installed beside the job server and reached by the server's own name is this same machine:
    /// the name leads only to addresses the machine holds. One foreign address among them, or a name that leads
    /// nowhere, is not.
    /// </summary>
    [Fact]
    public void A_name_that_leads_only_to_this_machines_own_addresses_is_this_same_machine()
    {
        var mine = new[] { System.Net.IPAddress.Parse("10.20.30.40"), System.Net.IPAddress.Parse("fe80::1") };
        IReadOnlyCollection<System.Net.IPAddress> Own() => mine;
        IReadOnlyCollection<System.Net.IPAddress> To(params string[] addresses) => addresses.Select(System.Net.IPAddress.Parse).ToArray();

        Assert.True(ScriptRunExecutor.IsTrustedEndpoint("http://api.example.test:8080", _ => To("10.20.30.40"), Own));
        Assert.True(ScriptRunExecutor.IsTrustedEndpoint("http://api.example.test:8080", _ => To("10.20.30.40", "127.0.0.1"), Own));
        Assert.True(ScriptRunExecutor.IsTrustedEndpoint("http://10.20.30.40:8080", null, Own));                       // its own address, written out
        Assert.False(ScriptRunExecutor.IsTrustedEndpoint("http://api.example.test:8080", _ => To("10.20.30.41"), Own));               // another machine
        Assert.False(ScriptRunExecutor.IsTrustedEndpoint("http://api.example.test:8080", _ => To("10.20.30.40", "10.20.30.41"), Own)); // one foreign address is enough
        Assert.False(ScriptRunExecutor.IsTrustedEndpoint("http://api.example.test:8080", _ => To(), Own));                             // leads nowhere
        Assert.False(ScriptRunExecutor.IsTrustedEndpoint("http://api.example.test:8080", _ => throw new System.Net.Sockets.SocketException(), Own));
        Assert.False(ScriptRunExecutor.IsTrustedEndpoint("ftp://10.20.30.40/", null, Own));
        Assert.True(ScriptRunExecutor.IsTrustedEndpoint("https://anywhere.example.test", _ => throw new InvalidOperationException("HTTPS is not resolved"), Own));
    }
}
