using System.Diagnostics;
using System.Text;

namespace Conduit.Web.Services;

/// <summary>What one Windows PowerShell run left behind. <see cref="StdOut"/> and <see cref="StdErr"/> are bounded.</summary>
public sealed record PowerShellProcessResult(bool Started, string? StartError, bool TimedOut, int ExitCode, string StdOut, string StdErr);

/// <summary>
/// The one way this product starts Windows PowerShell 5.1 with a FIXED script: the script is a constant of the product
/// and is the only thing on the command line (<c>-EncodedCommand</c>); everything that varies travels on standard
/// input and is read by the fixed script as data. Shared by the Exchange recipient runner and the script runner.
/// A run that outlives its time, or whose caller cancels, is killed with every process it started.
/// </summary>
public static class PowerShellProcess
{
    /// <summary>The whole command line besides the encoded fixed script.</summary>
    public const string FixedArguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand ";

    /// <summary>What is kept of each output stream; the rest is read and dropped so the process never blocks on a full pipe.</summary>
    public const int MaxStreamChars = 4 * 1024 * 1024;

    private static readonly TimeSpan StreamGrace = TimeSpan.FromSeconds(5);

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
    public static async Task<PowerShellProcessResult> RunAsync(string fixedScript, string standardInput, TimeSpan timeout, CancellationToken ct)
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

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new PowerShellProcessResult(false, ex.Message, false, -1, "", "");
        }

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
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            try { process.WaitForExit(5000); } catch { /* best effort */ }
            ct.ThrowIfCancellationRequested();
            await Task.WhenAny(reads, Task.Delay(StreamGrace, CancellationToken.None));
            return new PowerShellProcessResult(true, null, true, -1, Snapshot(stdout), Snapshot(stderr));
        }

        // A process the script left running can hold the pipes open after PowerShell itself has ended: wait a
        // moment for the streams to close, then go with what was read.
        await Task.WhenAny(reads, Task.Delay(StreamGrace, CancellationToken.None));
        return new PowerShellProcessResult(true, null, false, process.ExitCode, Snapshot(stdout), Snapshot(stderr));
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
