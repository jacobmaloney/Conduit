using System.Diagnostics;
using System.Text;

namespace Conduit.Web.Services;

/// <summary>What one Windows PowerShell run left behind. <see cref="StdOut"/> and <see cref="StdErr"/> are bounded.</summary>
/// <param name="RanAs">
/// The Windows account of a process started as a named account, read from the token that process ran under; null for
/// a process started as this service's own account.
/// </param>
/// <param name="SignInError">Why Windows would not sign the named account in, in words; null when that was not the failure.</param>
public sealed record PowerShellProcessResult(bool Started, string? StartError, bool TimedOut, int ExitCode, string StdOut, string StdErr,
    string? RanAs = null, string? SignInError = null);

/// <summary>
/// A Windows account to start a process as, and its secret as characters that are cleared when the run is over. A
/// class and not a record on purpose: nothing prints its members.
/// </summary>
public sealed class PowerShellAccount : IDisposable
{
    private readonly char[] _secret;
    private bool _disposed;

    public PowerShellAccount(string username, char[] secret)
    {
        Username = username;
        _secret = secret;
    }

    /// <summary>DOMAIN\user, user@domain, or a bare local name.</summary>
    public string Username { get; }

    /// <summary>The secret, for the one call that signs the account in. Empty once disposed.</summary>
    public ReadOnlySpan<char> Secret => _disposed ? ReadOnlySpan<char>.Empty : _secret;

    /// <summary>Clears the secret's characters. Safe to call more than once.</summary>
    public void Dispose()
    {
        _disposed = true;
        Array.Clear(_secret);
    }

    public override string ToString() => Username;
}

/// <summary>A started process as the one collecting loop sees it, however it was started.</summary>
public interface IStartedProcess : IDisposable
{
    /// <summary>The account read from the process's own token when it was started as a named account; otherwise null.</summary>
    string? RanAs { get; }
    StreamWriter StandardInput { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    int ExitCode { get; }
    Task WaitForExitAsync(CancellationToken ct);
    /// <summary>Ends the process and every process it started.</summary>
    void KillTree();
    void WaitForExit(int milliseconds);
}

/// <summary>What starting a process as a named account came to: the process, or why there is none.</summary>
public sealed record AccountProcessStart(IStartedProcess? Process, string? SignInError, string? StartError);

/// <summary>The seam under the run: start this one command line as this account. Faked in tests.</summary>
public interface IAccountProcessStarter
{
    /// <summary>
    /// <paramref name="startInfo"/> is the same file, arguments and redirection the service-account path starts;
    /// nothing of the account is ever added to its arguments.
    /// </summary>
    AccountProcessStart Start(ProcessStartInfo startInfo, PowerShellAccount account);
}

/// <summary>A process this service started itself through <see cref="Process"/>.</summary>
public sealed class OwnStartedProcess : IStartedProcess
{
    private readonly Process _process;

    public OwnStartedProcess(Process process, string? ranAs = null)
    {
        _process = process;
        RanAs = ranAs;
    }

    public string? RanAs { get; }
    public StreamWriter StandardInput => _process.StandardInput;
    public StreamReader StandardOutput => _process.StandardOutput;
    public StreamReader StandardError => _process.StandardError;
    public int ExitCode => _process.ExitCode;
    public Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);
    public void KillTree() => _process.Kill(entireProcessTree: true);
    public void WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);
    public void Dispose() => _process.Dispose();
}

/// <summary>
/// The one way this product starts Windows PowerShell 5.1 with a FIXED script: the script is a constant of the product
/// and is the only thing on the command line (<c>-EncodedCommand</c>); everything that varies travels on standard
/// input and is read by the fixed script as data. Shared by the Exchange recipient runner and the script runner.
/// A run that outlives its time, or whose caller cancels, is killed with every process it started.
/// <para>A run as a named Windows account is the same run: the same file, the same command line, the same input and
/// output, the same time limit. Only who starts the process differs (<see cref="IAccountProcessStarter"/>).</para>
/// </summary>
public static class PowerShellProcess
{
    /// <summary>The whole command line besides the encoded fixed script.</summary>
    public const string FixedArguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand ";

    /// <summary>What is kept of each output stream; the rest is read and dropped so the process never blocks on a full pipe.</summary>
    public const int MaxStreamChars = 4 * 1024 * 1024;

    private static readonly TimeSpan StreamGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Held around every process this service creates: the service-account start here, the whole start as a named
    /// account (from making its inheritable pipe ends to closing this service's copies of them) and the secondary
    /// sign-in start. While a process as another account is being made, its pipe ends are inheritable; no other
    /// process started by this service may be created in that moment and inherit them. Only the creation is held,
    /// never the waiting or the reading.
    /// </summary>
    internal static readonly object ProcessCreationLock = new();

    public static string ExecutablePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>The arguments for a fixed script. Only a constant of the product is ever passed here.</summary>
    public static string ArgumentsFor(string fixedScript) =>
        FixedArguments + Convert.ToBase64String(Encoding.Unicode.GetBytes(fixedScript));

    /// <summary>
    /// Runs <paramref name="fixedScript"/>, writes <paramref name="standardInput"/> to it and collects what it prints.
    /// Never throws for a process that cannot start or that runs too long (the result says so); a cancelled
    /// <paramref name="ct"/> kills the process tree and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static Task<PowerShellProcessResult> RunAsync(string fixedScript, string standardInput, TimeSpan timeout, CancellationToken ct) =>
        RunCoreAsync(fixedScript, null, null, standardInput, timeout, ct);

    /// <summary>
    /// The same run as <paramref name="account"/> instead of this service's own account. A sign-in Windows refuses,
    /// or a process that cannot be started as the account, is a result that says so; nothing is run then.
    /// </summary>
    public static Task<PowerShellProcessResult> RunAsAsync(string fixedScript, PowerShellAccount account, string standardInput, TimeSpan timeout,
        CancellationToken ct, IAccountProcessStarter? starter = null) =>
        RunCoreAsync(fixedScript, account, starter ?? WindowsAccountProcessStarter.Instance, standardInput, timeout, ct);

    private static async Task<PowerShellProcessResult> RunCoreAsync(string fixedScript, PowerShellAccount? account, IAccountProcessStarter? starter,
        string standardInput, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            Arguments = ArgumentsFor(fixedScript),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        IStartedProcess started;
        if (account is null)
        {
            var own = new Process { StartInfo = psi };
            try
            {
                lock (ProcessCreationLock) own.Start();
            }
            catch (Exception ex)
            {
                own.Dispose();
                return new PowerShellProcessResult(false, ex.Message, false, -1, "", "");
            }
            started = new OwnStartedProcess(own);
        }
        else
        {
            AccountProcessStart start;
            try
            {
                start = starter!.Start(psi, account);
            }
            finally
            {
                // The secret served the sign-in and nothing after it: cleared now, not when the run ends.
                account.Dispose();
            }
            if (start.Process is null)
                return new PowerShellProcessResult(false, start.StartError, false, -1, "", "", null, start.SignInError);
            started = start.Process;
        }

        using var process = started;
        var ranAs = process.RanAs;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var reads = Task.WhenAll(ReadBoundedAsync(process.StandardOutput, stdout), ReadBoundedAsync(process.StandardError, stderr));

        try
        {
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The process ended before it read its input; what it printed says why.
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.KillTree(); } catch { /* already gone */ }
            try { process.WaitForExit(5000); } catch { /* best effort */ }
            ct.ThrowIfCancellationRequested();
            await Task.WhenAny(reads, Task.Delay(StreamGrace, CancellationToken.None));
            return new PowerShellProcessResult(true, null, true, -1, Snapshot(stdout), Snapshot(stderr), ranAs);
        }

        // A process the script left running can hold the pipes open after PowerShell itself has ended: wait a
        // moment for the streams to close, then go with what was read.
        await Task.WhenAny(reads, Task.Delay(StreamGrace, CancellationToken.None));
        return new PowerShellProcessResult(true, null, false, process.ExitCode, Snapshot(stdout), Snapshot(stderr), ranAs);
    }

    private static string Snapshot(StringBuilder text)
    {
        lock (text) return text.ToString();
    }

    private static async Task ReadBoundedAsync(StreamReader reader, StringBuilder into)
    {
        var buffer = new char[8192];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
            {
                lock (into)
                {
                    var room = MaxStreamChars - into.Length;
                    if (room > 0) into.Append(buffer, 0, Math.Min(read, room));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The stream closed under the read (the process was killed, or disposed after the grace period).
        }
    }
}
