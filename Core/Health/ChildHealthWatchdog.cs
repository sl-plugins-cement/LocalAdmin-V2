// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Policy;
using LocalAdmin.V2.IO;

namespace LocalAdmin.V2.Core.Health;

internal interface IChildHealthHost
{
    bool GameProcessRunning { get; }
    bool GameConsoleConnected { get; }
    bool IsShuttingDown { get; }
    bool RestartInProgress { get; }

    /// <summary>Whether the game port has a UDP listener, or null when the table cannot be read.</summary>
    bool? IsGameUdpPortBound(out string? unavailableReason);

    Task<PlayerProbeResult> ProbePlayersQuietAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>A managed activation is verifying the running child (activating, verifying or rolling back).</summary>
    bool ManagedActivationOwnsVerification();

    /// <summary>Kills and relaunches the child now. False when another exit already owns the session.</summary>
    bool RequestWatchdogRelaunch(string reason);

    /// <summary>Native rnr + restart now (graceful).</summary>
    bool RequestGracefulRestart(string reason);

    /// <summary>Arms the game's native restart-next-round flag.</summary>
    bool ArmRestartAtRoundEnd(string reason);
}

internal enum ProbeVerdict : byte
{
    /// <summary>A correlated <c>List of players (N):</c> reply, including N = 0.</summary>
    Healthy,

    /// <summary>The game answered "You must join a server": it is not running a match.</summary>
    NotInMatch,

    /// <summary>No correlated answer; not evidence either way.</summary>
    NoAnswer
}

/// <summary>Applies the launch plan to the child's environment. LocalAdmin owns these variables.</summary>
internal static class ChildLaunchEnvironment
{
    internal static void Apply(ProcessStartInfo startInfo, ChildLaunchPlan plan)
    {
        // Values inherited from LocalAdmin's own environment never reach the game: a stale
        // service variable must not silently skip plugins, and an activation launch gets none.
        startInfo.Environment.Remove(QuarantineLadder.SkipVariable);
        startInfo.Environment.Remove(QuarantineLadder.SafeModeVariable);
        if (plan.ActivationOwned)
            return;
        if (plan.SafeMode)
            startInfo.Environment[QuarantineLadder.SafeModeVariable] = "1";
        if (plan.Skip.Count > 0)
            startInfo.Environment[QuarantineLadder.SkipVariable] = QuarantineLadder.FormatSkip(plan.Skip);
    }
}

/// <summary>
/// Watches one game child: readiness after launch (UDP bound and a correlated players reply within
/// the startup grace), the escalation ladder when it never gets there, steady UDP checks after,
/// and the quarantine relaunch after a FATAL loader fallback. One instance per LocalAdmin session.
/// </summary>
internal sealed class ChildHealthWatchdog
{
    private static readonly TimeSpan PollDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SteadyTick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly IChildHealthHost _host;
    private readonly ChildHealthMonitor _monitor;
    private readonly Func<DateTime> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    internal ChildHealthWatchdog(
        IChildHealthHost host,
        ChildHealthMonitor monitor,
        Func<DateTime>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _host = host;
        _monitor = monitor;
        _clock = clock ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    internal static ProbeVerdict InterpretProbe(PlayerProbeResult? result, DateTime issuedAtUtc, DateTime? notInMatchReplyAtUtc)
    {
        if (result != null)
            return ProbeVerdict.Healthy;
        return notInMatchReplyAtUtc.HasValue && notInMatchReplyAtUtc.Value >= issuedAtUtc
            ? ProbeVerdict.NotInMatch
            : ProbeVerdict.NoAnswer;
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var options = _monitor.Options;
            if (!options.WatchdogEnabled)
                return;

            if (_monitor.ActivationOwnsLaunch)
            {
                // scpsl-ops activation verification owns this launch; only watch it once that ends.
                while (_host.ManagedActivationOwnsVerification())
                {
                    if (Stopping())
                        return;
                    await _delay(SteadyTick, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (!await WaitForReadinessAsync(options, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await SteadyStateAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"[Health] Watchdog stopped unexpectedly: {ex.Message}", ConsoleColor.Yellow);
        }
    }

    /// <returns>False when this session ended or the watchdog relaunched the child.</returns>
    private async Task<bool> WaitForReadinessAsync(ChildHealthOptions options, CancellationToken cancellationToken)
    {
        var deadline = _clock() + options.StartupGrace;
        var evidence = "the game console never connected";
        while (_clock() < deadline)
        {
            if (Stopping())
                return false;
            if (!_host.GameProcessRunning)
                return false; // LocalAdmin's exit handling reports and relaunches.

            if (!_host.GameConsoleConnected)
            {
                await _delay(PollDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var udp = _host.IsGameUdpPortBound(out var udpReason);
            var issued = _clock();
            PlayerProbeResult? reply = null;
            try
            {
                var remaining = deadline - issued;
                reply = await _host.ProbePlayersQuietAsync(remaining < ProbeTimeout ? remaining : ProbeTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or ArgumentOutOfRangeException)
            {
            }

            var verdict = InterpretProbe(reply, issued, _monitor.LastNotInMatchReplyUtc);
            var udpText = DescribeUdp(udp, udpReason);

            if (verdict == ProbeVerdict.Healthy && udp != false)
            {
                _monitor.MarkReady($"{udpText}; correlated players reply: {reply!.Players}");
                await HandleFatalRecoveryAsync(reply.Players, cancellationToken).ConfigureAwait(false);
                return true;
            }

            evidence = verdict switch
            {
                ProbeVerdict.NotInMatch => $"{udpText}; players probe answered \"You must join a server\" (the game is not running a match)",
                ProbeVerdict.Healthy => $"{udpText}; players probe answered",
                _ => $"{udpText}; no correlated players reply"
            };
            await _delay(PollDelay, cancellationToken).ConfigureAwait(false);
        }

        if (Stopping() || !_host.GameProcessRunning)
            return false;

        var outcome = _monitor.OnLaunchFailed(
            $"not ready {options.StartupGrace.TotalSeconds:0} s after launch: {evidence}", childExited: false);
        if (outcome is { Relaunch: true })
        {
            if (_host.RequestWatchdogRelaunch(outcome.Message))
                return false;
            if (outcome.RelaunchReservedAt is { } reserved)
                _monitor.RefundRelaunch(reserved);
        }
        return true;
    }

    private async Task SteadyStateAsync(ChildHealthOptions options, CancellationToken cancellationToken)
    {
        // A child that is not confirmed ready (a managed activation just finished verifying it,
        // or its launch failed and the watchdog keeps it) is probed right away and on every check
        // until the full readiness probe passes; a bound port alone never makes it ready.
        var nextCheck = _monitor.Readiness == ChildReadinessStates.Ready ? _clock() + options.CheckInterval : _clock();
        while (true)
        {
            await _delay(SteadyTick, cancellationToken).ConfigureAwait(false);
            if (Stopping() || !_host.GameProcessRunning)
                return;

            await HandleFatalRecoveryAsync(null, cancellationToken).ConfigureAwait(false);

            if (_clock() < nextCheck)
                continue;
            nextCheck = _clock() + options.CheckInterval;

            if (_host.RestartInProgress || _host.ManagedActivationOwnsVerification())
                continue;

            if (_monitor.Readiness != ChildReadinessStates.Ready &&
                await TryConfirmReadyAsync(cancellationToken).ConfigureAwait(false))
                continue;

            var udp = _host.IsGameUdpPortBound(out var reason);
            var failures = _monitor.RecordSteadyCheck(udp, DescribeUdp(udp, reason));

            if (failures >= options.FailureThreshold)
            {
                var reserved = _monitor.ReportSteadyUnhealthy(
                    $"UDP port has not been bound for {failures} consecutive checks");
                if (reserved is { } at)
                {
                    if (_host.RequestWatchdogRelaunch("child health watchdog: UDP port no longer bound"))
                        return;
                    _monitor.RefundRelaunch(at);
                }
            }

            _monitor.RemindIfHolding();
        }
    }

    /// <summary>One full readiness probe: UDP not known unbound and a correlated players reply.</summary>
    private async Task<bool> TryConfirmReadyAsync(CancellationToken cancellationToken)
    {
        if (!_host.GameConsoleConnected)
            return false;
        var udp = _host.IsGameUdpPortBound(out var udpReason);
        if (udp == false)
            return false;

        PlayerProbeResult? reply = null;
        try
        {
            reply = await _host.ProbePlayersQuietAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or ArgumentOutOfRangeException)
        {
        }

        if (reply == null)
            return false;
        _monitor.MarkReady($"{DescribeUdp(udp, udpReason)}; correlated players reply: {reply.Players}");
        await HandleFatalRecoveryAsync(reply.Players, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string DescribeUdp(bool? udp, string? unavailableReason) => udp switch
    {
        true => "UDP port bound",
        false => "UDP port not bound",
        null => $"UDP listener table unreadable ({unavailableReason ?? "unknown"})"
    };

    private async Task HandleFatalRecoveryAsync(int? knownPlayers, CancellationToken cancellationToken)
    {
        var recovery = _monitor.TakeFatalRecovery();
        if (recovery == null)
            return;

        var players = knownPlayers;
        if (players == null)
        {
            try
            {
                players = (await _host.ProbePlayersQuietAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false)).Players;
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
            }
        }

        string when;
        if (players == 0 && _host.RequestGracefulRestart("loader guard FATAL recovery: relaunching with " + string.Join(", ", recovery.Culprits) + " quarantined"))
            when = "now (0 players)";
        else if (_host.ArmRestartAtRoundEnd("loader guard FATAL recovery"))
            when = players.HasValue ? $"at the next round end ({players} players online)" : "at the next round end";
        else
            when = "on the next game restart (the round-end restart could not be armed)";
        _monitor.NoteFatalRecoveryScheduled(recovery, when);
    }

    private bool Stopping() => _host.IsShuttingDown;
}
