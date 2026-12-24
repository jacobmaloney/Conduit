using Conduit.Connectors.ExchangeOnline;

namespace Conduit.Web.Services;

/// <summary>
/// The Exchange Online connector's PowerShell runner: the one shared way this product starts Windows PowerShell
/// with a fixed script (<see cref="PowerShellProcess"/>), as this service's own account. The script is the
/// connector's compile-time constant, passed by name; only the input travels, on standard input.
/// </summary>
public sealed class PowerShellExchangeOnlineShell : IExchangeOnlineShell
{
    public async Task<ExchangeShellRun> RunAccessReadAsync(string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var run = await PowerShellProcess.RunAsync(ExchangeOnlineAccessScript.Text, standardInput, timeout, cancellationToken);
        return new ExchangeShellRun(run.Started, run.StartError, run.TimedOut, run.StdOut, run.StdErr);
    }
}
