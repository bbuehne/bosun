using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bosun.Hosting;

/// <summary>
/// Stops the host from the exit path, waiting for it, within a bound (bs-6to, bs-v7f3). Extracted from
/// <c>App.OnExit</c> so it can be tested without WPF -- in particular that it stops a host whose start has not
/// finished, which is what Exit during a slow startup does.
/// </summary>
public static class HostShutdown
{
    /// <summary>
    /// Runs <see cref="IHost.StopAsync"/> on the thread pool and waits for it, then disposes the host. Never
    /// throws: a timeout, a failed stop and a cancelled stop are logged and the caller carries on.
    /// </summary>
    /// <remarks>
    /// Run on the thread pool and waited on, rather than awaited: the caller (<c>OnExit</c>) is synchronous, so
    /// the process cannot proceed past exit while the stop is still running (an async <c>OnExit</c> returns at
    /// its first await). The stop never needs the UI thread, so blocking it cannot deadlock. How long this takes
    /// is bounded cooperatively by <paramref name="timeout"/>, which every wait in the stop path honours, and
    /// absolutely by <c>ShutdownGuard</c>, which depends on nothing here cooperating.
    /// </remarks>
    public static void StopAndDispose(IHost host, TimeSpan timeout, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(host);

        Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await host.StopAsync(cts.Token).ConfigureAwait(false);
                logger?.LogInformation("Bosun host stopped.");
            }
            catch (OperationCanceledException)
            {
                logger?.LogWarning("Bosun host did not stop within {Timeout}; proceeding with shutdown anyway.", timeout);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Bosun host failed while stopping; proceeding with shutdown anyway.");
            }
            finally
            {
                try
                {
                    host.Dispose();
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Bosun host failed while being disposed; proceeding with shutdown anyway.");
                }
            }
        }).GetAwaiter().GetResult();
    }
}
