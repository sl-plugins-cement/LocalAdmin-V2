using System;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Activation;
using LocalAdmin.V2.Core.Policy;
using LocalAdmin.V2.IO;

namespace LocalAdmin.V2.Core;

public sealed partial class LocalAdmin
{
    // Program creates a fresh LocalAdmin per child. Pass only one retry to the
    // next child. A second failure is left to the existing crash and heartbeat policies.
    private static int _vanillaRequested;
    private readonly CancellationTokenSource _startupStopped = new();
    private VanillaLaunch? _launchConfig;
    private bool _vanilla;
    private volatile bool _watchingStartup;
    internal volatile string StartupStatus = "Startup watchdog disabled.";

    private void ReportStartup(string status, ConsoleColor color = ConsoleColor.Gray)
    {
        StartupStatus = "[Startup] " + status;
        ConsoleUtil.WriteLine(StartupStatus, color);
    }

    private void RecoverInterruptedLaunch()
    {
        if (string.IsNullOrWhiteSpace(Configuration!.ChildStartupLabApiRoot))
            return;
        try
        {
            var config = new VanillaLaunch(Configuration.ChildStartupLabApiRoot, GamePort);
            if (config.Restore())
                ReportStartup("Restored the LabAPI config after an interrupted launch.", ConsoleColor.Yellow);
            _launchConfig = config;
        }
        catch (Exception ex)
        {
            ReportStartup("Recovery unavailable: " + ex.Message, ConsoleColor.Red);
        }
    }

    private void PrepareStartupWatchdog(ActivationResumeResult? activation)
    {
        bool retry = Interlocked.Exchange(ref _vanillaRequested, 0) != 0;
        if (Configuration!.ChildStartupTimeoutSeconds == 0 || !Configuration.RestartOnCrash)
            return;
        if (_launchConfig == null)
        {
            if (string.IsNullOrWhiteSpace(Configuration.ChildStartupLabApiRoot))
                ReportStartup("Set child_startup_labapi_root to enable recovery.", ConsoleColor.Yellow);
            return;
        }
        if (!StartupWatchdog.OwnsLaunch(activation))
        {
            ReportStartup("Managed activation owns this launch.");
            return;
        }
        if (retry)
        {
            try
            {
                _launchConfig.Prepare();
                _vanilla = true;
            }
            catch (Exception ex)
            {
                ReportStartup("Cannot stage vanilla. Starting normally: " + ex.Message, ConsoleColor.Red);
                return;
            }
        }
        _watchingStartup = true;
        ReportStartup(_vanilla ? "Starting vanilla for this launch." : "Waiting for game readiness.");
    }

    private async Task WatchStartupAsync()
    {
        try
        {
            var timeout = TimeSpan.FromSeconds(Configuration!.ChildStartupTimeoutSeconds);
            bool ready = await StartupWatchdog.WaitForReadinessAsync(timeout,
                () => Server is { Connected: true } && IsGameUdpPortBound(out _) != false,
                ProbePlayersQuietAsync, _startupStopped.Token).ConfigureAwait(false);
            bool managed = !ready && ManagedActivationBlocksRestartIntent(out _);
            lock (this)
            {
                if (_processClosing || _exit || !_watchingStartup)
                    return;
                _watchingStartup = false;
                if (ready)
                    ReportStartup(_vanilla ? "Ready in vanilla mode. Restart to retry plugins." : "Ready with normal configuration.", ConsoleColor.Green);
                else if (_vanilla || managed || DisableExitActionSignals || ExitAction != ShutdownAction.Crash)
                    ReportStartup("Readiness timed out. No additional restart requested.", ConsoleColor.Yellow);
                else
                {
                    // Charge this against the normal crash budget. Never bypass
                    // --restartsLimit or commit a pending deployment on timeout.
                    ReportStartup($"Not ready within {timeout.TotalSeconds}s. Retrying once in vanilla.", ConsoleColor.Red);
                    ReportExit("startup");
                    Interlocked.Exchange(ref _vanillaRequested, 1);
                    DisableExitActionSignals = true;
                    _exit = true;
                }
                // A slow vanilla child might not have read LabAPI's paths yet.
                if (ready) RestoreLaunchConfig();
            }
        }
        catch (OperationCanceledException) when (_startupStopped.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (this)
            {
                if (_processClosing) return;
                _watchingStartup = false;
                ReportStartup("Could not observe game startup: " + ex.Message, ConsoleColor.Yellow);
            }
        }
    }

    private void StopStartupWatchdog()
    {
        _startupStopped.Cancel();
        if (_watchingStartup && !_vanilla && ExitAction == ShutdownAction.Crash && !DisableExitActionSignals)
        {
            ReportStartup("Child exited before readiness. Retrying once in vanilla.", ConsoleColor.Yellow);
            Interlocked.Exchange(ref _vanillaRequested, 1);
        }
        _watchingStartup = false;
    }

    private void RestoreLaunchConfig(bool afterTermination = false)
    {
        if (!_vanilla || _launchConfig == null)
            return;
        try
        {
            // Kill() is asynchronous. If termination stalls the next session can recover the backup.
            if (afterTermination && _gameProcess != null && !_gameProcess.WaitForExit(5000))
            {
                ReportStartup("Child still exiting. Retaining the LabAPI backup.", ConsoleColor.Yellow);
                return;
            }
            _launchConfig.Restore();
            _launchConfig = null;
        }
        catch (Exception ex) { ReportStartup("Config restore failed: " + ex.Message, ConsoleColor.Red); }
    }
}
