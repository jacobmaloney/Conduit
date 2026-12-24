using Conduit.Connectors.ExchangeOnline;

namespace Conduit.Web.Services;

/// <summary>
/// The Exchange Online connector's PowerShell runner: the one shared way this product starts Windows PowerShell
/// with a fixed script (<see cref="PowerShellProcess"/>), as this service's own account. The script is the
/// connector's compile-time constant, passed by name; only the input travels, on standard input. One method per
/// script: the read script and the write script are never interchangeable.
/// </summary>
public sealed class PowerShellExchangeOnlineShell : IExchangeOnlineShell
{
    public async Task<ExchangeShellRun> RunReadAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var run = await PowerShellProcess.RunAsync(ExchangeOnlineShellScript.Text, standardInput, timeout, cancellationToken);
        return new ExchangeShellRun(run.Started, run.StartError, run.TimedOut, run.StdOut, run.StdErr);
    }

    public async Task<ExchangeShellRun> RunWriteAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var run = await PowerShellProcess.RunAsync(ExchangeOnlineWriteScript.Text, standardInput, timeout, cancellationToken);
        return new ExchangeShellRun(run.Started, run.StartError, run.TimedOut, run.StdOut, run.StdErr);
    }
}
