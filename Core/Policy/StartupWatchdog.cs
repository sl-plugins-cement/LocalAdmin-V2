using System;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Activation;

namespace LocalAdmin.V2.Core.Policy;

internal static class StartupWatchdog
{
    internal static bool OwnsLaunch(ActivationResumeResult? activation) =>
        activation is null or { NeedsRepair: false, Record.State: ActivationStates.Verified };

    // The same correlated probe as playercount. A heartbeat alone can come
    // from the Unity menu. A failed OS listener query is not a negative result.
    internal static async Task<bool> WaitForReadinessAsync(
        TimeSpan timeout, Func<bool> canProbe,
        Func<TimeSpan, CancellationToken, Task<PlayerProbeResult>> probe, CancellationToken stopped)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (canProbe())
                {
                    try
                    {
                        await probe(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        return true;
                    }
                    catch (TimeoutException) { }
                    catch (InvalidOperationException) { } // Console disconnected between check and write.
                }
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stopped.IsCancellationRequested)
        {
            return false;
        }
    }
}
