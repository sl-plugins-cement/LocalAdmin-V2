// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAdmin.V2.Core.Policy;

internal interface IChildReadinessHost
{
    bool IsShuttingDown { get; }
    bool GameProcessRunning { get; }
    int? GameProcessId { get; }
    bool GameConsoleConnected { get; }
    bool HeartbeatMonitoringAvailable { get; }
    bool StartupHeartbeatReady { get; }
    bool IsActivationVerifying { get; }
    bool? IsGameUdpPortBound(out string? unavailableReason);
    Task<PlayerProbeResult> ProbePlayersQuietAsync(TimeSpan timeout, CancellationToken cancellationToken);
    bool ForceWatchdogRestart(string reason);
    void LogInfo(string message);
    void LogWarning(string message);
    void LogError(string message);
}

internal sealed record ChildReadinessWatchdogOptions
{
    public bool Enabled { get; init; } = true;
    public TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(180);
    public TimeSpan StartupPollInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SteadyPollInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan SteadyUdpGrace { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan PlayerProbeTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxConsecutiveRestarts { get; init; } = 2;
    public string Lane { get; init; } = string.Empty;
    public ushort Port { get; init; }
    public string? AlertCommand { get; init; }
}

internal sealed record ChildReadinessSnapshot
{
    public required string State { get; init; }
    public required bool Ok { get; init; }
    public required string Detail { get; init; }
    public required int? ChildPid { get; init; }
    public required bool ProcessRunning { get; init; }
    public required bool ConsoleConnected { get; init; }
    public required bool HeartbeatReady { get; init; }
    public required bool? UdpBound { get; init; }
    public required int? LastPlayers { get; init; }
    public required int ConsecutiveWatchdogRestarts { get; init; }
    public required string? LastLoaderFault { get; init; }
    public required IReadOnlyList<string> InaccessiblePaths { get; init; }
    public required IReadOnlyList<string> NestedPluginDlls { get; init; }
    public required bool PrelaunchHealed { get; init; }
    public required string ObservedAtUtc { get; init; }
}

/// <summary>
/// State-independent child startup readiness and steady-state UDP watchdog. Runs after every game
/// child launch (including unmanaged DEV and settled <c>verified</c> production lanes), deferring
/// to <see cref="Activation.ActivationCoordinator"/> whenever a managed activation is actively
/// verifying or rolling back. Catches zombies stuck in <c>FastMenu</c> (emitting heartbeats with
/// no UDP listener and console replying "You must join a server").
/// </summary>
internal sealed class ChildReadinessWatchdog
{
    private readonly IChildReadinessHost _host;
    private readonly ChildReadinessWatchdogOptions _options;
    private readonly LoaderPrelaunchReport? _prelaunch;
    private readonly Func<ChildReadinessSnapshot, CancellationToken, Task>? _alertSender;
    private readonly object _sync = new();

    private string _state;
    private string _detail;
    private bool? _udpBound;
    private int? _lastPlayers;
    private string? _lastLoaderFault;
    private bool _alertSentForIncident;
    private int _consecutiveRestarts;
    private DateTime _observedAtUtc = DateTime.UtcNow;

    internal ChildReadinessWatchdog(
        IChildReadinessHost host,
        ChildReadinessWatchdogOptions options,
        LoaderPrelaunchReport? prelaunch,
        int initialConsecutiveRestarts,
        Func<ChildReadinessSnapshot, CancellationToken, Task>? alertSender = null)
    {
        _host = host;
        _options = options;
        _prelaunch = prelaunch;
        _consecutiveRestarts = Math.Max(0, initialConsecutiveRestarts);
        _alertSender = alertSender;
        _state = options.Enabled ? "starting" : "disabled";
        _detail = options.Enabled
            ? "waiting for child UDP listener and players probe"
            : "child readiness watchdog is disabled";
    }

    internal int ConsecutiveRestarts
    {
        get { lock (_sync) return _consecutiveRestarts; }
    }

    internal void ObserveLoaderFault(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        lock (_sync)
        {
            _lastLoaderFault ??= line.Length <= 240 ? line : line[..237] + "...";
            _observedAtUtc = DateTime.UtcNow;
        }
    }

    internal ChildReadinessSnapshot GetSnapshot()
    {
        var udp = _host.IsGameUdpPortBound(out _);
        lock (_sync)
        {
            var effectiveUdp = udp ?? _udpBound;
            var ok = _state == "ready" && _host.GameProcessRunning && effectiveUdp != false;
            return new ChildReadinessSnapshot
            {
                State = _state,
                Ok = ok,
                Detail = _detail,
                ChildPid = _host.GameProcessId,
                ProcessRunning = _host.GameProcessRunning,
                ConsoleConnected = _host.GameConsoleConnected,
                HeartbeatReady = !_host.HeartbeatMonitoringAvailable || _host.StartupHeartbeatReady,
                UdpBound = effectiveUdp,
                LastPlayers = _lastPlayers,
                ConsecutiveWatchdogRestarts = _consecutiveRestarts,
                LastLoaderFault = _lastLoaderFault,
                InaccessiblePaths = _prelaunch?.InaccessiblePaths ?? Array.Empty<string>(),
                NestedPluginDlls = _prelaunch?.NestedPluginDlls ?? Array.Empty<string>(),
                PrelaunchHealed = _prelaunch?.Healed ?? false,
                ObservedAtUtc = _observedAtUtc.ToString("O", CultureInfo.InvariantCulture)
            };
        }
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return;

        // Phase 1: startup readiness (bounded by ReadinessTimeout).
        var becameReady = await WaitForStartupReadinessAsync(cancellationToken).ConfigureAwait(false);
        if (!becameReady || cancellationToken.IsCancellationRequested || _host.IsShuttingDown)
            return;

        // Phase 2: steady-state UDP monitoring.
        await MonitorSteadyStateAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> WaitForStartupReadinessAsync(CancellationToken cancellationToken)
    {
        var startupWatch = Stopwatch.StartNew();
        var sawActivationDeferral = false;
        string lastBlocker = "waiting for game console";

        while (!cancellationToken.IsCancellationRequested && !_host.IsShuttingDown)
        {
            if (!_host.GameProcessRunning)
                return false;

            if (_host.IsActivationVerifying)
            {
                if (!sawActivationDeferral)
                {
                    sawActivationDeferral = true;
                    UpdateState("deferred-to-activation", "managed activation coordinator owns readiness verification");
                }
                startupWatch.Restart();
                await Task.Delay(_options.StartupPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (sawActivationDeferral)
            {
                sawActivationDeferral = false;
                UpdateState("starting", "managed activation settled; confirming steady child readiness");
            }

            if (startupWatch.Elapsed >= _options.ReadinessTimeout)
                break;

            if (!_host.GameConsoleConnected)
            {
                lastBlocker = "game console not connected";
                UpdateState("starting", lastBlocker);
                await Task.Delay(_options.StartupPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_host.HeartbeatMonitoringAvailable && !_host.StartupHeartbeatReady)
            {
                lastBlocker = "waiting for first game heartbeat";
                UpdateState("starting", lastBlocker);
                await Task.Delay(_options.StartupPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var udpBound = _host.IsGameUdpPortBound(out var udpUnavailable);
            lock (_sync) _udpBound = udpBound;
            if (udpBound == false)
            {
                lastBlocker = $"UDP port {_options.Port} is not bound";
                UpdateState("starting", lastBlocker);
                await Task.Delay(_options.StartupPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var remaining = _options.ReadinessTimeout - startupWatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                break;

            var probeBudget = remaining < _options.PlayerProbeTimeout ? remaining : _options.PlayerProbeTimeout;
            try
            {
                var probe = await _host.ProbePlayersQuietAsync(probeBudget, cancellationToken).ConfigureAwait(false);
                lock (_sync)
                {
                    _lastPlayers = probe.Players;
                    _consecutiveRestarts = 0;
                    _alertSentForIncident = false;
                }

                var udpNote = udpBound == true
                    ? $"UDP {_options.Port} bound"
                    : $"UDP table unreadable ({udpUnavailable ?? "unknown"})";
                UpdateState("ready", $"child ready ({udpNote}, players={probe.Players})");
                _host.LogInfo($"[HealthWatchdog] Child startup readiness confirmed ({udpNote}, players={probe.Players}).");
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                lastBlocker = $"players probe did not return a player list ({ex.Message})";
                UpdateState("starting", lastBlocker);
            }

            await Task.Delay(_options.StartupPollInterval, cancellationToken).ConfigureAwait(false);
        }

        if (cancellationToken.IsCancellationRequested || _host.IsShuttingDown || !_host.GameProcessRunning)
            return false;

        // Startup readiness deadline expired while the child process is still alive (e.g. FastMenu zombie).
        string? fault;
        lock (_sync) fault = _lastLoaderFault;

        var reason = $"child failed startup readiness after {(int)_options.ReadinessTimeout.TotalSeconds}s: {lastBlocker}" +
                     (fault != null ? $"; loader={fault}" : string.Empty);
        UpdateState("unhealthy", reason);
        _host.LogError($"[HealthWatchdog] {reason}");
        await SendAlertOnceAsync(cancellationToken).ConfigureAwait(false);

        if (_prelaunch is { HasUnhealedInaccessible: true })
        {
            _host.LogError(
                $"[HealthWatchdog] Holding automatic restart because {_prelaunch.InaccessiblePaths.Count} loader path(s) remain inaccessible " +
                $"(first: '{_prelaunch.InaccessiblePaths[0]}'). Repair permissions and restart the server.");
            return false;
        }

        await TryBoundedRecoveryRestartAsync(reason, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private async Task MonitorSteadyStateAsync(CancellationToken cancellationToken)
    {
        Stopwatch? unboundWatch = null;

        while (!cancellationToken.IsCancellationRequested && !_host.IsShuttingDown)
        {
            await Task.Delay(_options.SteadyPollInterval, cancellationToken).ConfigureAwait(false);

            if (!_host.GameProcessRunning || _host.IsShuttingDown)
                return;

            if (_host.IsActivationVerifying)
            {
                unboundWatch = null;
                continue;
            }

            var udpBound = _host.IsGameUdpPortBound(out _);
            lock (_sync) _udpBound = udpBound;

            if (udpBound != false)
            {
                if (unboundWatch != null)
                {
                    unboundWatch = null;
                    lock (_sync) _alertSentForIncident = false;
                    UpdateState("ready", $"UDP {_options.Port} listener restored");
                }
                continue;
            }

            unboundWatch ??= Stopwatch.StartNew();
            if (unboundWatch.Elapsed < _options.SteadyUdpGrace)
                continue;

            // Confirm with a quiet players probe before declaring steady-state failure.
            var playersOk = false;
            try
            {
                var probe = await _host.ProbePlayersQuietAsync(_options.PlayerProbeTimeout, cancellationToken).ConfigureAwait(false);
                lock (_sync) _lastPlayers = probe.Players;
                playersOk = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                playersOk = false;
            }

            // Re-check UDP once after the probe in case the server was mid-transition.
            var udpStillUnbound = _host.IsGameUdpPortBound(out _) == false;
            lock (_sync) _udpBound = !udpStillUnbound;
            if (!udpStillUnbound)
            {
                unboundWatch = null;
                continue;
            }

            var detail = playersOk
                ? $"UDP port {_options.Port} unbound for {(int)unboundWatch.Elapsed.TotalSeconds}s (console still answers players)"
                : $"UDP port {_options.Port} unbound for {(int)unboundWatch.Elapsed.TotalSeconds}s and players probe failed";

            UpdateState("degraded", detail);
            _host.LogError($"[HealthWatchdog] {detail}");
            await SendAlertOnceAsync(cancellationToken).ConfigureAwait(false);

            if (!playersOk)
            {
                await TryBoundedRecoveryRestartAsync(detail, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    private Task TryBoundedRecoveryRestartAsync(string reason, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || _host.IsShuttingDown)
            return Task.CompletedTask;

        if (_options.MaxConsecutiveRestarts <= 0)
        {
            _host.LogWarning("[HealthWatchdog] Automatic recovery restart is disabled (child_readiness_max_restarts=0); waiting for operator.");
            return Task.CompletedTask;
        }

        int attempt;
        lock (_sync)
        {
            if (_consecutiveRestarts >= _options.MaxConsecutiveRestarts)
            {
                _host.LogError(
                    $"[HealthWatchdog] Recovery restart limit reached ({_consecutiveRestarts}/{_options.MaxConsecutiveRestarts}); " +
                    "keeping LocalAdmin reachable and waiting for operator repair.");
                return Task.CompletedTask;
            }

            _consecutiveRestarts++;
            attempt = _consecutiveRestarts;
        }

        _host.LogWarning($"[HealthWatchdog] Triggering bounded recovery restart ({attempt}/{_options.MaxConsecutiveRestarts}): {reason}");
        _host.ForceWatchdogRestart($"child health watchdog ({attempt}/{_options.MaxConsecutiveRestarts}): {reason}");
        return Task.CompletedTask;
    }

    private void UpdateState(string state, string detail)
    {
        lock (_sync)
        {
            _state = state;
            _detail = detail;
            _observedAtUtc = DateTime.UtcNow;
        }
    }

    private async Task SendAlertOnceAsync(CancellationToken cancellationToken)
    {
        bool shouldSend;
        lock (_sync)
        {
            shouldSend = !_alertSentForIncident;
            _alertSentForIncident = true;
        }

        if (!shouldSend)
            return;

        var snapshot = GetSnapshot();
        if (_alertSender != null)
        {
            try { await _alertSender(snapshot, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _host.LogWarning($"[HealthWatchdog] Alert callback failed: {ex.Message}");
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(_options.AlertCommand))
            return;

        var cmd = _options.AlertCommand.Trim();
        if (!Path.IsPathFullyQualified(cmd) || !File.Exists(cmd))
        {
            _host.LogWarning($"[HealthWatchdog] Configured health_alert_command is unavailable: '{cmd}'");
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = cmd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.Environment["SCPSL_HEALTH_LANE"] = _options.Lane;
            startInfo.Environment["SCPSL_HEALTH_PORT"] = _options.Port.ToString(CultureInfo.InvariantCulture);
            startInfo.Environment["SCPSL_HEALTH_STATE"] = snapshot.State;
            startInfo.Environment["SCPSL_HEALTH_REASON"] = snapshot.Detail;
            startInfo.Environment["SCPSL_HEALTH_PID"] = snapshot.ChildPid?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            startInfo.Environment["SCPSL_HEALTH_RESTARTS"] = snapshot.ConsecutiveWatchdogRestarts.ToString(CultureInfo.InvariantCulture);
            startInfo.Environment["SCPSL_HEALTH_LOADER_FAULT"] = snapshot.LastLoaderFault ?? string.Empty;

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                return;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host.LogWarning($"[HealthWatchdog] health_alert_command failed: {ex.Message}");
        }
    }
}
