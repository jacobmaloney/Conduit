using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Conduit.Web.Services;

/// <summary>
/// The fixed Windows PowerShell text that runs one function of a script IdentityCenter handed down (the RunScript
/// agent command). It is the same for every script and is the only thing on the command line. The command's payload
/// arrives on standard input as base64 of UTF-8 JSON; the result leaves on standard output as one line, the marker
/// followed by base64 of UTF-8 JSON, so no character of a script or a value is ever read as part of the command or
/// changed by the console code page. The text builds <c>$Request</c> and <c>$Constants</c>, loads the script body,
/// checks the named function is one the body defined, and calls it with <c>$Request</c>. Nothing here writes to a
/// directory: the changes a script makes on <c>$Request</c> are only handed back.
/// <para>Keep it short: the encoded text must fit the 32,767 character command line of a Windows process.</para>
/// </summary>
public static class ScriptRunBootstrap
{
    /// <summary>Starts the one line of standard output that carries the result; the last such line is the result.</summary>
    public const string ResultMarker = "ic-script-result:";

    public const string Text = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
class IcEnd : System.Exception {
 IcEnd([string]$m) : base($m) {}
}
class IcRequest {
 [string]$DN; [string]$Class; [string]$Name; [object]$Parent
 [object]$Person; [object]$Account; [object]$Workflow; [object]$Parameters; [object]$Steps; [object]$JobServer
 hidden [hashtable]$_stored = [hashtable]::new([System.StringComparer]::OrdinalIgnoreCase)
 hidden [hashtable]$_requested = [hashtable]::new([System.StringComparer]::OrdinalIgnoreCase)
 hidden [hashtable]$_put = [hashtable]::new([System.StringComparer]::OrdinalIgnoreCase)
 hidden [System.Collections.ArrayList]$_order = [System.Collections.ArrayList]::new()
 hidden [System.Collections.ArrayList]$_log = [System.Collections.ArrayList]::new()
 hidden [bool]$_stopped; hidden [bool]$_failed; hidden [string]$_reason

 IcRequest([object]$r) {
  if ($null -eq $r) { return }
  $this.DN = [string]$r.dn; $this.Class = [string]$r.class; $this.Name = [string]$r.name; $this.Parent = $r.parent
  $this.Person = $r.person; $this.Account = $r.account; $this.Workflow = $r.workflow
  $this.Parameters = $r.parameters; $this.Steps = $r.steps; $this.JobServer = $r.jobServer
  [IcRequest]::Fill($this._stored, $r.stored)
  [IcRequest]::Fill($this._requested, $r.requested)
 }
 hidden static [void] Fill([hashtable]$into, [object]$from) {
  if ($null -eq $from) { return }
  foreach ($p in $from.PSObject.Properties) { $into[$p.Name] = [IcRequest]::Values($p.Value) }
 }
 hidden static [object] One([object]$item) {
  if ($null -eq $item) { return $null }
  $v = $item.PSObject.BaseObject
  if ($v -is [string]) { return [string]$v }
  if ($v -is [bool] -or $v -is [int] -or $v -is [long]) { return $v }
  if ($v -is [byte[]]) { return 'base64:' + [Convert]::ToBase64String($v) }
  if ($v -is [guid]) { return $v.ToString() }
  if ($v -is [System.Security.Principal.SecurityIdentifier]) { return $v.Value }
  if ($v -is [datetime]) { return $v.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ', [cultureinfo]::InvariantCulture) }
  if ($v -is [System.IFormattable]) { return $v.ToString($null, [cultureinfo]::InvariantCulture) }
  return [string]$item
 }
 hidden static [object[]] Values([object]$value) {
  $list = [System.Collections.ArrayList]::new()
  if ($null -eq $value) { return $list.ToArray() }
  $v = $value.PSObject.BaseObject
  if ($v -is [string] -or $v -is [byte[]] -or $v -isnot [System.Collections.IEnumerable]) { $v = @(, $v) }
  foreach ($item in $v) { $one = [IcRequest]::One($item); if ($null -ne $one) { [void]$list.Add($one) } }
  return $list.ToArray()
 }
 hidden static [bool] Same([object]$a, [object]$b) {
  if ($a -is [string] -and $b -is [string]) { return [string]::Equals($a, $b, [System.StringComparison]::OrdinalIgnoreCase) }
  if ($a -is [string] -or $b -is [string] -or $a -is [bool] -or $b -is [bool]) { return ($a.GetType() -eq $b.GetType()) -and $a.Equals($b) }
  return ([long]$a) -eq ([long]$b)
 }
 hidden static [bool] Has([System.Collections.IEnumerable]$list, [object]$value) {
  foreach ($x in $list) { if ([IcRequest]::Same($x, $value)) { return $true } }
  return $false
 }
 hidden [object[]] Current([string]$name) {
  if ($this._put.ContainsKey($name)) { return $this._put[$name] }
  if ($this._requested.ContainsKey($name)) { return $this._requested[$name] }
  if ($this._stored.ContainsKey($name)) { return $this._stored[$name] }
  return @()
 }
 hidden static [object] Shape([object[]]$v, [bool]$always) {
  if ($null -eq $v -or $v.Count -eq 0) { return $null }
  if ($v.Count -eq 1 -and -not $always) { return $v[0] }
  return $v.Clone()
 }
 hidden [void] Set([string]$name, [object[]]$values) {
  if ([string]::IsNullOrWhiteSpace($name)) { throw 'An attribute name is required.' }
  if ($null -eq $values) { $values = @() }
  if (-not $this._put.ContainsKey($name)) { [void]$this._order.Add($name) }
  $this._put[$name] = $values
 }
 [object] Get([string]$name) { return [IcRequest]::Shape($this.Current($name), $false) }
 [object] GetEx([string]$name) { return [IcRequest]::Shape($this.Current($name), $true) }
 [object] Stored([string]$name) {
  if ($this._stored.ContainsKey($name)) { return [IcRequest]::Shape($this._stored[$name], $false) }
  return $null
 }
 [bool] IsChanging([string]$name) { return $this._put.ContainsKey($name) -or $this._requested.ContainsKey($name) }
 [void] Put([string]$name, [object]$value) { $this.Set($name, [IcRequest]::Values($value)) }
 [void] Clear([string]$name) { $this.Set($name, @()) }
 [void] PutEx([int]$code, [string]$name, [object]$values) {
  if ($code -eq 1) { $this.Set($name, @()) }
  elseif ($code -ge 2 -and $code -le 4) { $this.Set($name, [IcRequest]::Values($values)) }
  else { throw ('PutEx does not know the control code ' + $code + '. Use 1 (clear), 2 (update), 3 (append) or 4 (delete).') }
 }
 [void] Add([string]$name, [object]$value) {
  $list = [System.Collections.ArrayList]::new()
  $list.AddRange($this.Current($name))
  $changed = $false
  foreach ($v in [IcRequest]::Values($value)) {
   if (-not [IcRequest]::Has($list, $v)) { [void]$list.Add($v); $changed = $true }
  }
  if ($changed) { $this.Set($name, $list.ToArray()) }
 }
 [void] Remove([string]$name, [object]$value) {
  $gone = [IcRequest]::Values($value)
  $list = [System.Collections.ArrayList]::new()
  $changed = $false
  foreach ($v in $this.Current($name)) {
   if ([IcRequest]::Has($gone, $v)) { $changed = $true } else { [void]$list.Add($v) }
  }
  if ($changed) { $this.Set($name, $list.ToArray()) }
 }
 hidden [hashtable] AllChanges() {
  $all = [hashtable]::new([System.StringComparer]::OrdinalIgnoreCase)
  foreach ($k in $this._requested.Keys) { $all[$k] = $this._requested[$k].Clone() }
  foreach ($k in $this._put.Keys) { $all[$k] = $this._put[$k].Clone() }
  return $all
 }
 [void] Log([string]$message) { $this.Log($message, 'Info') }
 [void] Log([string]$message, [string]$level) {
  if ($this._log.Count -ge 200) { return }
  $known = 'Info'
  foreach ($k in 'Info', 'Warning', 'Error') { if ($k -ieq $level) { $known = $k } }
  if ($null -eq $message) { $message = '' }
  if ($message.Length -gt 1000) { $message = $message.Substring(0, 1000) }
  [void]$this._log.Add([ordered]@{ level = $known; message = $message })
 }
 [void] Stop() { $this.Stop('') }
 [void] Stop([string]$reason) { $this._stopped = $true; $this._reason = $reason; throw [IcEnd]::new($reason) }
 [void] Fail() { $this.Fail('') }
 [void] Fail([string]$reason) { $this._failed = $true; $this._reason = $reason; throw [IcEnd]::new($reason) }
 hidden [System.Collections.ArrayList] Report() {
  $out = [System.Collections.ArrayList]::new()
  foreach ($k in $this._order) { [void]$out.Add([ordered]@{ name = $k; values = $this._put[$k] }) }
  return $out
 }
}
Update-TypeData -TypeName IcRequest -MemberType ScriptProperty -MemberName Changes -Value { $this.AllChanges() } -Force
$__icResult = [ordered]@{ success = $false; error = $null; stopped = $false; stopReason = $null; changes = @(); log = @(); output = '' }
$Request = $null
$__icError = $null
$__icOut = $null
$__icLoad = $null
$__icStage = 'The script request could not be read'
try {
 $__icIn = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd().Trim())) | ConvertFrom-Json
 $Request = [IcRequest]::new($__icIn.request)
 $Constants = @{ ADS_PROPERTY_CLEAR = 1; ADS_PROPERTY_UPDATE = 2; ADS_PROPERTY_APPEND = 3; ADS_PROPERTY_DELETE = 4 }
 $__icName = [string]$__icIn.function
 $__icBody = [string]$__icIn.script.body
 Remove-Variable -Name __icIn
 if ($__icName -notmatch '\A[A-Za-z0-9_-]+\z') { throw 'The function name is not a plain function name.' }
 $__icBefore = @{}
 foreach ($f in (Get-ChildItem -LiteralPath function:)) { $__icBefore[$f.Name] = $f.ScriptBlock }
 $__icStage = 'The script could not be loaded'
 $__icLoad = . ([scriptblock]::Create($__icBody)) *>&1
 $__icStage = $null
 $__icFn = Get-Item -LiteralPath ('function:' + $__icName) -ErrorAction SilentlyContinue
 if ($null -eq $__icFn -or [object]::ReferenceEquals($__icBefore[$__icName], $__icFn.ScriptBlock)) { throw ('The script has no function named ' + $__icName + '.') }
 $__icOut = & $__icFn $Request *>&1
}
catch {
 $__icError = $_.Exception
 $__icEnd = $__icError
 while ($null -ne $__icEnd -and $__icEnd -isnot [IcEnd]) { $__icEnd = $__icEnd.InnerException }
 if ($null -eq $__icEnd) {
  $__icInner = $__icError
  while ($null -ne $__icInner.InnerException) { $__icInner = $__icInner.InnerException }
  $__icResult.error = [string]$__icInner.Message
  if ($__icInner -is [System.Management.Automation.ParseException] -and $__icInner.Errors.Count -gt 0) {
   $__icResult.error = 'line ' + $__icInner.Errors[0].Extent.StartLineNumber + ': ' + $__icInner.Errors[0].Message
  }
  if ($__icStage) { $__icResult.error = $__icStage + ': ' + $__icResult.error }
  if ([string]::IsNullOrWhiteSpace($__icResult.error)) { $__icResult.error = 'The script failed.' }
 }
}
$__icText = New-Object System.Collections.ArrayList
foreach ($o in (@($__icLoad) + @($__icOut))) {
 if ($o -is [System.Management.Automation.ErrorRecord]) { if (-not $__icResult.error) { $__icResult.error = [string]$o.Exception.Message } }
 elseif ($o -is [System.Management.Automation.WarningRecord]) { if ($null -ne $Request) { $Request.Log([string]$o.Message, 'Warning') } }
 elseif ($o -is [System.Management.Automation.InformationRecord]) { [void]$__icText.Add([string]$o) }
 elseif ($o -is [System.Management.Automation.VerboseRecord] -or $o -is [System.Management.Automation.DebugRecord]) { }
 elseif ($null -ne $o) { [void]$__icText.Add($o) }
}
try { $__icResult.output = [string]($__icText | Out-String -Width 4000).TrimEnd() } catch { }
if ($__icResult.output.Length -gt 4000) { $__icResult.output = $__icResult.output.Substring(0, 4000) }
if ($null -ne $Request) {
 $__icResult.log = $Request._log
 if ($Request._failed) { $__icResult.error = $Request._reason; if ([string]::IsNullOrWhiteSpace($__icResult.error)) { $__icResult.error = 'The script failed.' } }
 elseif (-not $__icResult.error) {
  $__icResult.success = $true
  $__icResult.changes = $Request.Report()
  if ($Request._stopped) { $__icResult.stopped = $true; $__icResult.stopReason = $Request._reason }
 }
}
$__icJson = ConvertTo-Json -InputObject $__icResult -Depth 6 -Compress
[Console]::Out.WriteLine()
[Console]::Out.WriteLine('ic-script-result:' + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($__icJson)))
""";
}

/// <summary>Whether this job server runs scripts from IdentityCenter. Off unless an administrator switched it on here.</summary>
public interface IScriptRunSwitch
{
    /// <summary>False when the setting is absent, is anything but "true", or cannot be read.</summary>
    Task<bool> IsEnabledAsync();
}

/// <summary>The switch as the Configuration page shows it: its position, and who moved it last and when.</summary>
public sealed record ScriptRunSwitchState(bool Enabled, string? ChangedBy, DateTime? ChangedAtUtc);

/// <summary>
/// The switch, kept in the SystemConfiguration table on this job server and never set from IdentityCenter. It is read
/// from the table for every command and every heartbeat, so switching it off takes effect at once.
/// </summary>
public sealed class ScriptRunSwitch : IScriptRunSwitch
{
    public const string Key = "Scripts.Enabled";
    /// <summary>Who moved the switch last and when, as "ISO 8601 UTC|name": the table has no column for it.</summary>
    public const string LastChangeKey = "Scripts.Enabled.LastChange";

    private readonly SystemConfigurationService _configuration;
    private readonly ILogger<ScriptRunSwitch> _logger;

    public ScriptRunSwitch(SystemConfigurationService configuration, ILogger<ScriptRunSwitch> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>Only the stored word "true" switches scripts on.</summary>
    public static bool IsOn(string? stored) => string.Equals(stored?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> IsEnabledAsync()
    {
        try
        {
            return IsOn(await _configuration.GetAsync(Key));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The scripts setting could not be read; scripts are treated as switched off.");
            return false;
        }
    }

    /// <summary>For the page. Throws when the table cannot be read, so the page says so instead of showing a position it did not read.</summary>
    public async Task<ScriptRunSwitchState> ReadAsync()
    {
        var enabled = IsOn(await _configuration.GetAsync(Key));
        var (by, at) = ParseLastChange(await _configuration.GetAsync(LastChangeKey));
        return new ScriptRunSwitchState(enabled, by, at);
    }

    public async Task SetAsync(bool enabled, string changedBy)
    {
        await _configuration.SetAsync(Key, enabled ? "true" : "false", "Boolean",
            "Run scripts from IdentityCenter on this job server, as this service's Windows account, when true.");
        await _configuration.SetAsync(LastChangeKey, FormatLastChange(DateTime.UtcNow, changedBy), "String",
            "Who last switched scripts on or off on this job server, and when.");
        _logger.LogWarning("Scripts from IdentityCenter switched {Position} on this job server by {User}.", enabled ? "ON" : "OFF", changedBy);
    }

    public static string FormatLastChange(DateTime utc, string changedBy) =>
        string.Concat(utc.ToUniversalTime().ToString("O"), "|", changedBy);

    public static (string? By, DateTime? AtUtc) ParseLastChange(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return (null, null);
        var bar = stored.IndexOf('|');
        if (bar <= 0) return (null, null);
        if (!DateTime.TryParse(stored[..bar], null,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at))
            return (null, null);
        var by = stored[(bar + 1)..].Trim();
        return (by.Length == 0 ? null : by, at);
    }
}

/// <summary>The seam between the executor and Windows PowerShell: the fixed text, one input, one time limit.</summary>
public interface IScriptProcessRunner
{
    Task<PowerShellProcessResult> RunAsync(string standardInput, TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// The same fixed text, input and time limit, as <paramref name="account"/> instead of this service's own account.
    /// A runner that does not know how starts nothing and says so.
    /// </summary>
    Task<PowerShellProcessResult> RunAsAsync(PowerShellAccount account, string standardInput, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult(new PowerShellProcessResult(false, "This runner does not start a process as another account.", false, -1, "", ""));
}

/// <summary>
/// Runs <see cref="ScriptRunBootstrap.Text"/> through <see cref="PowerShellProcess"/>: as this service's own Windows
/// account, or as the account a step named. Either way the fixed text is the whole command line.
/// </summary>
public sealed class PowerShellScriptProcessRunner : IScriptProcessRunner
{
    private readonly IAccountProcessStarter? _starter;

    /// <param name="starter">How a process is started as a named account; Windows' own way when none is given.</param>
    public PowerShellScriptProcessRunner(IAccountProcessStarter? starter = null) => _starter = starter;

    public Task<PowerShellProcessResult> RunAsync(string standardInput, TimeSpan timeout, CancellationToken ct) =>
        PowerShellProcess.RunAsync(ScriptRunBootstrap.Text, standardInput, timeout, ct);

    public Task<PowerShellProcessResult> RunAsAsync(PowerShellAccount account, string standardInput, TimeSpan timeout, CancellationToken ct) =>
        PowerShellProcess.RunAsAsync(ScriptRunBootstrap.Text, account, standardInput, timeout, ct, _starter);
}

public sealed record ScriptRunScriptInfo(string? Name, int? Version, string? Sha256);
public sealed record ScriptRunChange(string Name, IReadOnlyList<JsonElement> Values);
public sealed record ScriptRunLogEntry(string Level, string Message);

/// <summary>
/// The RunScript result, as it travels in the command's ResultJson (camelCase). <see cref="Changes"/> is the final
/// value list of every attribute the script changed, in first-change order; an empty list clears the attribute. A
/// binary value is the string "base64:" followed by the bytes in base64. A run that failed or was stopped for running
/// too long reports no changes.
/// </summary>
public sealed record ScriptRunResult(
    bool Success, string? Error, bool Stopped, string? StopReason,
    IReadOnlyList<ScriptRunChange> Changes, IReadOnlyList<ScriptRunLogEntry> Log, string Output,
    long DurationMs, string RanAs, ScriptRunScriptInfo? Script);

/// <summary>What a readable RunScript payload asks for. The body and the function name are never logged.</summary>
/// <param name="RunAs">The account the step named, its secret still sealed; null runs as this service's own account.</param>
/// <param name="NotAfterUtcText">
/// The payload's <c>notAfterUtc</c> string exactly as it arrived; a step's sealed account is bound to these characters,
/// never to a time parsed from them and written again. Always present when <paramref name="RunAs"/> is.
/// </param>
/// <param name="TimeoutText">RUN-AS-REPLAY-01: the payload's <c>timeoutSeconds</c> as its JSON text; present when <paramref name="RunAs"/> is.</param>
/// <param name="RequestSha256">RUN-AS-REPLAY-01: lower-case hex SHA-256 of the payload's <c>request</c> object's text as it arrived; present when <paramref name="RunAs"/> is.</param>
public sealed record ScriptRunRequest(ScriptRunScriptInfo Script, string Function, int TimeoutSeconds, DateTime? NotAfterUtc = null, ScriptRunAs? RunAs = null,
    string? NotAfterUtcText = null, string? TimeoutText = null, string? RequestSha256 = null)
{
    /// <summary>The longest account name taken.</summary>
    public const int MaxUsernameChars = 256;

    public const int MinTimeoutSeconds = 5;
    public const int MaxTimeoutSeconds = 3600;
    public const int DefaultTimeoutSeconds = 120;
    /// <summary>The largest payload handed to Windows PowerShell 5.1, whose JSON reader has its own limit.</summary>
    public const int MaxPayloadChars = 1_500_000;

    public const string Unreadable = "The script request could not be read.";
    public const string TooLarge = "The script request is too large for this job server to run.";
    public const string NoBody = "The script request carries no script text.";
    public const string NoFunction = "The script request names no function.";
    public const string BadFunction = "The function name may hold only letters, digits, dashes and underscores.";
    public const string HashMismatch = "The script was not run: the script text does not match its recorded hash.";
    public const string RunAsOldForm =
        "The step's account arrived in an older form that this job server no longer opens. Update IdentityCenter, then run the step again.";

    /// <summary>Letters, digits, dash and underscore only, so the name can never be read as code.</summary>
    private static readonly Regex PlainFunctionName = new(@"\A[A-Za-z0-9_-]{1,100}\z", RegexOptions.CultureInvariant);

    public static bool IsPlainFunctionName(string? name) => name is not null && PlainFunctionName.IsMatch(name);

    /// <summary>An account name that can be handed to Windows and written into a sentence: not empty, not over-long, no control character.</summary>
    public static bool IsUsableUsername(string? username) =>
        !string.IsNullOrWhiteSpace(username) && username.Length <= MaxUsernameChars && !username.Any(c => c < '\u0020');

    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>True when an object gives one name twice, comparing without regard to case.</summary>
    private static bool HasRepeatedNames(JsonElement obj)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in obj.EnumerateObject())
            if (!seen.Add(member.Name)) return true;
        return false;
    }

    /// <summary>The request, or the one sentence that says why nothing is run. The checks run in the contract's order.</summary>
    public static (ScriptRunRequest? Request, string? Refusal) Parse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return (null, Unreadable);
        if (payloadJson.Length > MaxPayloadChars) return (null, TooLarge);
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, Unreadable);
            // RUN-AS-REPLAY-01: a name given twice (in any casing) could be read one way here and another by Windows
            // PowerShell's own JSON reader, which matches names without regard to case; such a payload is not read at all.
            if (HasRepeatedNames(root)) return (null, Unreadable);

            string? Text(JsonElement parent, string name) =>
                parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var script = root.TryGetProperty("script", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
            if (script.ValueKind == JsonValueKind.Object && HasRepeatedNames(script)) return (null, Unreadable);
            var body = Text(script, "body");
            if (string.IsNullOrWhiteSpace(body)) return (null, NoBody);

            var function = Text(root, "function");
            if (string.IsNullOrWhiteSpace(function)) return (null, NoFunction);
            if (!IsPlainFunctionName(function)) return (null, BadFunction);

            var sha256 = Text(script, "sha256");
            if (sha256 is null || !string.Equals(sha256.Trim(), Sha256Hex(body), StringComparison.OrdinalIgnoreCase))
                return (null, HashMismatch);

            int? version = script.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.Number && ver.TryGetInt32(out var n) ? n : null;
            var timeout = DefaultTimeoutSeconds;
            if (root.TryGetProperty("timeoutSeconds", out var t) && t.ValueKind == JsonValueKind.Number)
                timeout = t.TryGetInt32(out var seconds) ? seconds : (t.GetDouble() < MinTimeoutSeconds ? MinTimeoutSeconds : MaxTimeoutSeconds);
            timeout = Math.Clamp(timeout, MinTimeoutSeconds, MaxTimeoutSeconds);

            // Optional: the moment IdentityCenter stops waiting. Present but not a time is unreadable, never "no limit".
            DateTime? notAfterUtc = null;
            string? notAfterText = null;
            if (root.TryGetProperty("notAfterUtc", out var na) && na.ValueKind != JsonValueKind.Null)
            {
                if (na.ValueKind != JsonValueKind.String
                    || !DateTime.TryParse(notAfterText = na.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
                    return (null, Unreadable);
                notAfterUtc = parsed;
            }

            // Optional: the account the step named. Present but not readable is unreadable, never "the service's own account".
            // Its sealed password is bound to the notAfterUtc string, so a step account without one is unreadable too.
            // RUN-AS-REPLAY-01: it is bound to the time limit and the request as well, so it needs both, as they arrived,
            // and it must say it is in the form this job server opens.
            ScriptRunAs? runAs = null;
            string? timeoutText = null, requestSha256 = null;
            if (root.TryGetProperty("runAs", out var ra) && ra.ValueKind != JsonValueKind.Null)
            {
                if (ra.ValueKind != JsonValueKind.Object || notAfterText is null || HasRepeatedNames(ra)) return (null, Unreadable);
                if (!ra.TryGetProperty("v", out var form) || form.ValueKind != JsonValueKind.Number
                    || !form.TryGetInt32(out var formNumber) || formNumber != ScriptRunAsSealing.Version)
                    return (null, RunAsOldForm);
                if (!root.TryGetProperty("timeoutSeconds", out var limit) || limit.ValueKind != JsonValueKind.Number
                    || !root.TryGetProperty("request", out var target) || target.ValueKind != JsonValueKind.Object)
                    return (null, Unreadable);
                timeoutText = limit.GetRawText();
                requestSha256 = ScriptRunAsSealing.RequestSha256(target.GetRawText());
                var username = Text(ra, "username");
                if (!IsUsableUsername(username)) return (null, Unreadable);
                if (Text(ra, "keyId") is not { } keyId || Text(ra, "epk") is not { } epk || Text(ra, "nonce") is not { } nonce
                    || Text(ra, "ciphertext") is not { } sealedText || Text(ra, "tag") is not { } tag)
                    return (null, Unreadable);
                runAs = new ScriptRunAs(username!, keyId, epk, nonce, sealedText, tag);
            }

            return (new ScriptRunRequest(new ScriptRunScriptInfo(Text(script, "name"), version, sha256.Trim()), function, timeout, notAfterUtc, runAs, notAfterText, timeoutText, requestSha256), null);
        }
        catch (JsonException)
        {
            return (null, Unreadable);
        }
    }
}

/// <summary>
/// The RunScript agent command: runs one function of a script IdentityCenter stored and handed down, as this
/// service's own Windows account or as the account the step named, and hands back what the function changed on <c>$Request</c>. Nothing is written to a
/// directory here. In order, each for every command: the switch (off unless an administrator switched it on, on this
/// job server), open access (never while the portal asks nobody to sign in), where the command came from (HTTPS or
/// this same machine), the payload's shape, the function name's shape, the body's hash, whether IdentityCenter is
/// still waiting, the time limit (5 to 3600 seconds), then the fixed text in Windows PowerShell. The account in the
/// result and the script's name, version and hash are this executor's own, never what the process printed. Neither the payload, the body, a value nor a script's own
/// words are logged, and the completion message never carries them: they travel in the result only.
/// <para>A step's own account: its secret arrives sealed to this job server's script key
/// (<see cref="ScriptRunAsSealing"/>), bound to the account, the script's hash, the function and the payload's
/// <c>notAfterUtc</c> string. It is opened here, in memory, only after every check above passed; handed to the runner
/// for the one sign-in; and cleared as soon as the process has started or failed to. It is never
/// stored, logged, put on a command line, or written into a result or a message. The account in the result is the one
/// Windows reports for the process that ran.</para>
/// </summary>
public sealed class ScriptRunExecutor
{
    public const string SwitchedOff =
        "Scripts are switched off on this job server. An administrator switches them on in Conduit on that server: Configuration, General, Scripts from IdentityCenter.";
    public const string OpenAccessOn = "Scripts do not run while open access is on at this job server.";
    public const string UntrustedTransport = "Scripts are only taken from IdentityCenter over HTTPS or from this same machine.";
    public const string TooLate = "The script was not started: IdentityCenter had stopped waiting for it.";
    public const string NotWindows = "Scripts run only on a job server installed on Windows.";
    public const string NotStarted = "Windows PowerShell could not be started on this job server.";
    public const string RunAsDifferentKey =
        "The account's password was sealed for a different job server key. Save the account again in the workflow step.";
    public const string RunAsNotOpened = "The account's password could not be opened on this job server.";
    public const string RunAsAlreadyUsed =
        "The account's sealed password was already used once on this job server, and it is never opened twice. Run the step again from IdentityCenter.";
    public const string NoResult = "The script ended without reporting a result.";
    public const string UnreadableResult = "The script's result could not be read.";
    public const string WroteToErrorStream = "The script wrote to the error stream.";
    public const string ResultTooLarge = "The script's changes are too large to hand back from this job server.";
    public const int MaxErrorChars = 500;
    public const int MaxOutputChars = 4000;
    public const int MaxLogEntries = 200;
    public const int MaxLogMessageChars = 1000;

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    private readonly IScriptRunSwitch _switch;
    private readonly IOpenAccessReading _openAccess;
    private readonly IScriptProcessRunner _runner;
    private readonly ILogger<ScriptRunExecutor> _logger;
    private readonly IScriptRunKey? _key;
    private readonly IScriptRunAsLedger? _ledger;

    /// <param name="key">This job server's script key. Without one, a step that names its own account is refused.</param>
    /// <param name="ledger">Where each opened sealed value is recorded (RUN-AS-REPLAY-01). Without one, a step that names its own account is refused.</param>
    public ScriptRunExecutor(IScriptRunSwitch scriptSwitch, IOpenAccessReading openAccess, IScriptProcessRunner runner, ILogger<ScriptRunExecutor> logger,
        IScriptRunKey? key = null, IScriptRunAsLedger? ledger = null)
    {
        _switch = scriptSwitch;
        _openAccess = openAccess;
        _runner = runner;
        _logger = logger;
        _key = key;
        _ledger = ledger;
    }

    /// <summary>The clock the "still waiting" check reads; a test sets it.</summary>
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>
    /// The one reading of where a command came from: an IdentityCenter address is taken scripts from only when it is
    /// HTTPS, or HTTP to this same machine. "This same machine" is localhost, 127.0.0.1, ::1, or a name or address
    /// that leads ONLY to addresses this machine itself holds (an IdentityCenter installed beside the job server and
    /// reached by the server's own name): the request never leaves the machine, so nobody on the network can read or
    /// answer it. A name that resolves to nothing, or to any address that is not this machine's, is not trusted.
    /// </summary>
    public static bool IsTrustedEndpoint(string? endpointBaseUrl,
        Func<string, IReadOnlyCollection<System.Net.IPAddress>>? resolve = null,
        Func<IReadOnlyCollection<System.Net.IPAddress>>? ownAddresses = null)
    {
        if (!Uri.TryCreate(endpointBaseUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        if (uri.Scheme != Uri.UriSchemeHttp) return false;
        if (uri.IsLoopback) return true;
        try
        {
            var leadsTo = (resolve ?? ResolveHost)(uri.DnsSafeHost);
            if (leadsTo.Count == 0) return false;
            var own = (ownAddresses ?? OwnAddresses)();
            return leadsTo.All(address => System.Net.IPAddress.IsLoopback(address) || own.Contains(address));
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException or System.Net.NetworkInformation.NetworkInformationException)
        {
            return false;   // a name nobody can resolve is not known to be this machine
        }
    }

    private static IReadOnlyCollection<System.Net.IPAddress> ResolveHost(string host) =>
        System.Net.IPAddress.TryParse(host, out var literal) ? new[] { literal } : System.Net.Dns.GetHostAddresses(host);

    private static IReadOnlyCollection<System.Net.IPAddress> OwnAddresses() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses.Select(a => a.Address))
            .ToList();

    /// <summary>What the heartbeat announces: scripts are on here, and open access is not.</summary>
    public static async Task<bool> AnnouncedAsync(IScriptRunSwitch scriptSwitch, IOpenAccessReading openAccess) =>
        !openAccess.IsEnabled && await scriptSwitch.IsEnabledAsync();

    public static string TimedOut(int seconds) => $"The script ran longer than {seconds} seconds and was stopped.";

    /// <param name="reason">Windows' refusal in words (<see cref="WindowsAccountProcessStarter.SignInReason"/>).</param>
    public static string RunAsNotSignedIn(string username, string reason) =>
        $"The account {username} could not be signed in on this job server: {reason}.";

    public static string RunAsNotStarted(string username, string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? $"Windows PowerShell could not be started as the account {username} on this job server."
            : $"Windows PowerShell could not be started as the account {username} on this job server: {Clip(reason.Trim().TrimEnd('.'), 300)}.";

    /// <summary>
    /// The step's account with its secret opened, or the one sentence that says why not. The key id is compared
    /// first, so an account saved for another job server (or for a key since replaced) is told apart from a sealed
    /// value that does not open here: wrong key, a changed byte, or sealed for another account, script or function.
    /// </summary>
    private async Task<(PowerShellAccount? Account, string? Refusal)> OpenAccountAsync(Guid commandId, ScriptRunRequest request)
    {
        var runAs = request.RunAs!;
        if (_key is null) return (null, RunAsDifferentKey);

        ScriptRunKeyPair pair;
        try
        {
            pair = await _key.GetOrCreateAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RunScript {Id}: this job server's script key could not be read.", commandId);
            return (null, RunAsNotOpened);
        }

        using (pair)
        {
            if (!string.Equals(runAs.KeyId, pair.Id, StringComparison.OrdinalIgnoreCase)) return (null, RunAsDifferentKey);
            if (request.NotAfterUtcText is not { } notAfterText || request.NotAfterUtc is not { } notAfterUtc
                || request.TimeoutText is not { } timeoutText || request.RequestSha256 is not { } requestSha256)
                return (null, RunAsNotOpened);
            var characters = ScriptRunAsSealing.Open(pair.Key, runAs, request.Script.Sha256 ?? "", request.Function, notAfterText, timeoutText, requestSha256);
            if (characters is null) return (null, RunAsNotOpened);
            var account = new PowerShellAccount(runAs.Username, characters);

            // RUN-AS-REPLAY-01: opened once. Recorded only after it opened (a value that does not open cannot use up a real
            // one's name) and before anything runs; a ledger that is missing or cannot be written refuses, never runs.
            if (_ledger is null || ScriptRunAsSealing.SealId(runAs) is not { } sealId)
            {
                _logger.LogWarning("RunScript {Id}: refused, this job server has no record of opened sealed accounts.", commandId);
                account.Dispose();
                return (null, RunAsNotOpened);
            }
            bool first;
            try
            {
                first = await _ledger.TryRecordFirstUseAsync(sealId, commandId, notAfterUtc);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RunScript {Id}: refused, the record of opened sealed accounts could not be written.", commandId);
                account.Dispose();
                return (null, RunAsNotOpened);
            }
            if (!first)
            {
                _logger.LogWarning("RunScript {Id}: refused, its sealed account was opened on this job server before.", commandId);
                account.Dispose();
                return (null, RunAsAlreadyUsed);
            }
            return (account, null);
        }
    }

    /// <param name="endpointBaseUrl">The IdentityCenter address the poller claimed this command from.</param>
    public async Task<(bool Success, string Message, string? ResultJson)> ExecuteAsync(Guid commandId, string? payloadJson, string? endpointBaseUrl, CancellationToken ct)
    {
        if (!await _switch.IsEnabledAsync())
        {
            _logger.LogWarning("RunScript {Id}: refused, scripts are switched off on this job server.", commandId);
            return Refused(SwitchedOff, null);
        }
        if (_openAccess.IsEnabled)
        {
            _logger.LogWarning("RunScript {Id}: refused, open access is on at this job server.", commandId);
            return Refused(OpenAccessOn, null);
        }
        if (!IsTrustedEndpoint(endpointBaseUrl))
        {
            _logger.LogWarning("RunScript {Id}: refused, the command did not come over HTTPS or from this same machine.", commandId);
            return Refused(UntrustedTransport, null);
        }

        var (request, refusal) = ScriptRunRequest.Parse(payloadJson);
        if (request is null)
        {
            _logger.LogWarning("RunScript {Id}: refused before anything ran ({Reason})", commandId, refusal);
            return Refused(refusal!, null);
        }
        if (!OperatingSystem.IsWindows())
            return Refused(NotWindows, request.Script);
        if (request.NotAfterUtc is { } notAfter && UtcNow() > notAfter)
        {
            _logger.LogWarning("RunScript {Id}: not started, IdentityCenter had stopped waiting for it.", commandId);
            return Refused(TooLate, request.Script);
        }

        // A step's own account: opened last, after every refusal above, and held only for this run.
        PowerShellAccount? account = null;
        if (request.RunAs is not null)
        {
            (account, var notOpened) = await OpenAccountAsync(commandId, request);
            if (account is null)
            {
                _logger.LogWarning("RunScript {Id}: refused before anything ran ({Reason})", commandId, notOpened);
                return Refused(notOpened!, request.Script);
            }
        }

        // The whole payload, as it came, is the fixed text's only input. It is never part of the command line.
        var standardInput = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson!));
        var clock = Stopwatch.StartNew();
        PowerShellProcessResult run;
        using (account)
        {
            run = account is null
                ? await _runner.RunAsync(standardInput, TimeSpan.FromSeconds(request.TimeoutSeconds), ct)
                : await _runner.RunAsAsync(account, standardInput, TimeSpan.FromSeconds(request.TimeoutSeconds), ct);
        }
        clock.Stop();
        if (!run.Started)
            _logger.LogWarning("RunScript {Id}: Windows PowerShell did not start ({Reason})", commandId, run.SignInError ?? run.StartError);
        if (!run.Started && request.RunAs is { } named)
        {
            // Nothing ran. The sentence names the account and Windows' reason, which hold nothing secret.
            return Refused(run.SignInError is { } why ? RunAsNotSignedIn(named.Username, why) : RunAsNotStarted(named.Username, run.StartError), request.Script);
        }

        var result = Interpret(run, request, clock.ElapsedMilliseconds);
        var json = Serialize(result);
        if (Encoding.UTF8.GetByteCount(json) > AdAgentDynamicGroupExecutor.MaxResultBytes)
        {
            result = Failed(ResultTooLarge, request.Script, clock.ElapsedMilliseconds, result.RanAs);
            json = Serialize(result);
        }

        _logger.LogInformation("RunScript {Id}: script version {Version}, success {Success}, stopped {Stopped}, {Changes} attribute change(s), {Duration} ms.",
            commandId, request.Script.Version, result.Success, result.Stopped, result.Changes.Count, result.DurationMs);
        return (result.Success, Describe(result, request.Function), json);
    }

    /// <summary>One plain sentence for the completion: counts and the function's name, never a value or a script's own words.</summary>
    public static string Describe(ScriptRunResult result, string function)
    {
        var changes = result.Changes.Count == 1 ? "1 attribute change" : $"{result.Changes.Count} attribute changes";
        if (result.Success)
            return result.Stopped
                ? $"The script function {function} stopped itself and handed back {changes}."
                : $"The script function {function} ran and handed back {changes}.";
        return IsOwnSentence(result.Error)
            ? result.Error!
            : $"The script function {function} failed; the reason is in the result.";
    }

    /// <summary>True for the sentences this product words itself, which hold nothing of a script.</summary>
    private static bool IsOwnSentence(string? error) =>
        error is NotStarted or NoResult or UnreadableResult or WroteToErrorStream or ResultTooLarge
        || (error is not null && error.StartsWith("The script ran longer than ", StringComparison.Ordinal));

    /// <summary>The pure half: what a finished (or stopped) process means. Public so it is tested without a process.</summary>
    public static ScriptRunResult Interpret(PowerShellProcessResult run, ScriptRunRequest request, long durationMs)
    {
        // A process started as a named account says whose it was (read from its token); otherwise it was this service's.
        var ranAs = run.RanAs ?? ServiceAccount();
        if (!run.Started) return Failed(NotStarted, request.Script, durationMs, ranAs);
        if (run.TimedOut) return Failed(TimedOut(request.TimeoutSeconds), request.Script, durationMs, ranAs);

        var line = run.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith(ScriptRunBootstrap.ResultMarker, StringComparison.Ordinal));
        var stderr = FirstLine(run.StdErr);
        if (line is null)
            return Failed(stderr ?? NoResult, request.Script, durationMs, ranAs);

        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(line[ScriptRunBootstrap.ResultMarker.Length..])));
            var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            var log = new List<ScriptRunLogEntry>();
            if (root.TryGetProperty("log", out var logEl) && logEl.ValueKind == JsonValueKind.Array)
                foreach (var entry in logEl.EnumerateArray().Take(MaxLogEntries))
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var level = entry.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.String ? lv.GetString() : null;
                    var message = entry.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                    log.Add(new ScriptRunLogEntry(level is "Warning" or "Error" ? level : "Info", Clip(message, MaxLogMessageChars)));
                }
            var output = Clip(Text("output") ?? "", MaxOutputChars);

            // What reached the error stream outside the function's own streams fails the run, as a throw does.
            var error = Flag("success") ? null : FirstLine(Text("error")) ?? "The script failed.";
            if (error is null && stderr is not null) error = stderr;
            if (error is not null)
                return new ScriptRunResult(false, error, false, null, Array.Empty<ScriptRunChange>(), log, output, durationMs, ranAs, request.Script);

            var changes = new List<ScriptRunChange>();
            if (root.TryGetProperty("changes", out var changesEl) && changesEl.ValueKind == JsonValueKind.Array)
                foreach (var change in changesEl.EnumerateArray())
                {
                    var name = change.ValueKind == JsonValueKind.Object && change.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) return Failed(UnreadableResult, request.Script, durationMs, ranAs);
                    var values = change.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array
                        ? v.EnumerateArray().Select(x => x.Clone()).ToList()
                        : new List<JsonElement>();
                    changes.Add(new ScriptRunChange(name, values));
                }
            var stopped = Flag("stopped");
            return new ScriptRunResult(true, null, stopped, stopped ? Text("stopReason") ?? "" : null, changes, log, output, durationMs, ranAs, request.Script);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return Failed(UnreadableResult, request.Script, durationMs, ranAs);
        }
    }

    /// <summary>The result as it travels; the log is shortened first when the whole would not fit IdentityCenter's limit.</summary>
    public static string Serialize(ScriptRunResult result) =>
        AdAgentDynamicGroupExecutor.FitUnderWireCap(listed => JsonSerializer.Serialize(result with { Log = result.Log.Take(listed).ToList() }, Wire));

    private (bool Success, string Message, string? ResultJson) Refused(string reason, ScriptRunScriptInfo? script) =>
        (false, reason, Serialize(Failed(reason, script, 0, ServiceAccount())));

    private static ScriptRunResult Failed(string error, ScriptRunScriptInfo? script, long durationMs, string ranAs) =>
        new(false, error, false, null, Array.Empty<ScriptRunChange>(), Array.Empty<ScriptRunLogEntry>(), "", durationMs, ranAs, script);

    /// <summary>
    /// The Windows account this service runs as, and so a script: Windows PowerShell is started by this process
    /// without other credentials. Read here, from this process, and never from what a script's process printed.
    /// </summary>
    public static string ServiceAccount()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (!string.IsNullOrWhiteSpace(identity.Name)) return identity.Name;
            }
            catch (System.Security.SecurityException) { /* fall through to the environment's reading */ }
        }
        return string.Concat(Environment.UserDomainName, "\\", Environment.UserName);
    }

    /// <summary>The first line that says something, at most <see cref="MaxErrorChars"/> characters; null when there is none.</summary>
    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(line)) return null;
        // Windows PowerShell wraps some streams in an XML envelope on standard error; that is not a sentence.
        if (line.StartsWith("#< CLIXML", StringComparison.Ordinal)) return WroteToErrorStream;
        return Clip(line, MaxErrorChars);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
