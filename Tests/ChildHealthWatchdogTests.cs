using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Health;
using LocalAdmin.V2.Core.Policy;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class ChildHealthWatchdogTests
{
    private DateTime _now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
    private readonly RecordingAlertRunner _alerts = new();
    private readonly CancellationTokenSource _cts = new();
    private DateTime _stopAt;

    private sealed class FakeHost : IChildHealthHost
    {
        internal bool Running = true, Connected = true, ShuttingDown, Restarting, ActivationOwns, RefuseRelaunch;
        internal Func<bool>? ActivationOwnsWhen;
        internal bool? Udp = true;
        internal Func<bool?>? UdpWhen;
        internal Func<PlayerProbeResult>? Reply;
        internal Action? OnProbe;
        internal int Probes;
        internal readonly List<string> Relaunches = new(), Graceful = new(), RoundEnd = new();

        public bool GameProcessRunning => Running;
        public bool GameConsoleConnected => Connected;
        public bool IsShuttingDown => ShuttingDown;
        public bool RestartInProgress => Restarting;

        public bool? IsGameUdpPortBound(out string? unavailableReason)
        {
            var udp = UdpWhen != null ? UdpWhen() : Udp;
            unavailableReason = udp == null ? "denied" : null;
            return udp;
        }

        public Task<PlayerProbeResult> ProbePlayersQuietAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            Probes++;
            OnProbe?.Invoke();
            return Reply != null
                ? Task.FromResult(Reply())
                : Task.FromException<PlayerProbeResult>(new TimeoutException());
        }

        public bool ManagedActivationOwnsVerification() => ActivationOwnsWhen?.Invoke() ?? ActivationOwns;

        public bool RequestWatchdogRelaunch(string reason)
        {
            Relaunches.Add(reason);
            if (RefuseRelaunch)
                return false;
            ShuttingDown = true;
            return true;
        }

        public bool RequestGracefulRestart(string reason)
        {
            Graceful.Add(reason);
            return true;
        }

        public bool ArmRestartAtRoundEnd(string reason)
        {
            RoundEnd.Add(reason);
            return true;
        }
    }

    private ChildHealthMonitor NewMonitor()
    {
        var monitor = new ChildHealthMonitor(() => _now);
        monitor.Configure(new ChildHealthOptions(), null, _alerts, 7841, null);
        return monitor;
    }

    private Task RunAsync(FakeHost host, ChildHealthMonitor monitor, TimeSpan runFor)
    {
        _stopAt = _now + runFor;
        var watchdog = new ChildHealthWatchdog(host, monitor, () => _now, (delay, token) =>
        {
            _now += delay;
            if (_now >= _stopAt)
                _cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        return watchdog.RunAsync(_cts.Token);
    }

    private PlayerProbeResult Players(int count) => new(Guid.NewGuid(), count, _now, _now);

    private static void Begin(ChildHealthMonitor monitor, bool activationOwned = false) =>
        monitor.BeginChild(4321, monitor.PlanLaunch(activationOwned));

    [Fact]
    public void Interprets_Probe_Results()
    {
        var issued = new DateTime(2026, 1, 1, 0, 0, 10, DateTimeKind.Utc);
        Assert.Equal(ProbeVerdict.Healthy, ChildHealthWatchdog.InterpretProbe(new PlayerProbeResult(Guid.NewGuid(), 0, issued, issued), issued, null));
        Assert.Equal(ProbeVerdict.NotInMatch, ChildHealthWatchdog.InterpretProbe(null, issued, issued.AddSeconds(1)));
        Assert.Equal(ProbeVerdict.NoAnswer, ChildHealthWatchdog.InterpretProbe(null, issued, issued.AddSeconds(-5)));
        Assert.Equal(ProbeVerdict.NoAnswer, ChildHealthWatchdog.InterpretProbe(null, issued, null));
    }

    [Fact]
    public async Task Zero_Player_Reply_With_Udp_Bound_Is_Ready()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        var host = new FakeHost { Reply = () => Players(0) };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(5));

        Assert.Equal(ChildReadinessStates.Ready, monitor.Readiness);
        Assert.Equal(ChildHealthStatuses.Healthy, monitor.Status);
        Assert.Empty(host.Relaunches);
        await monitor.AlertsDrained;
        Assert.Empty(_alerts.Events);
    }

    [Fact]
    public async Task Fast_Menu_Zombie_Without_Loader_Guard_Relaunches_Bounded_With_Guard_Missing_Alert()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        var host = new FakeHost
        {
            Udp = false,
            OnProbe = () => monitor.ObserveConsoleLine("You must join a server to execute this command.")
        };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(10));

        var reason = Assert.Single(host.Relaunches);
        Assert.Contains("You must join a server", reason);
        Assert.Contains("loader guard is missing", reason);
        Assert.Equal(1, monitor.Snapshot().Watchdog.RelaunchesInWindow);
        await monitor.AlertsDrained;
        Assert.Equal("loader-guard-missing", Assert.Single(_alerts.Events).GetProperty("event").GetString());
    }

    [Fact]
    public async Task Hang_In_Enable_Relaunches_With_The_Plugin_Quarantined()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        monitor.ObserveConsoleLine("[LoaderGuard] ACTIVE 1.0.0");
        monitor.ObserveConsoleLine("[LoaderGuard] ENABLING Hangs.dll /p/Hangs.dll");
        var host = new FakeHost { Connected = false };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(10));

        Assert.Contains("Hangs.dll quarantined", Assert.Single(host.Relaunches));
        var plan = monitor.PlanLaunch(false);
        Assert.Equal(new[] { "Hangs.dll" }, plan.Skip);
        Assert.Equal(0, monitor.Snapshot().Watchdog.TotalRelaunches);
    }

    [Fact]
    public async Task Udp_Unbound_Keeps_A_Probe_Answer_From_Counting_As_Ready()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        monitor.ObserveConsoleLine("[LoaderGuard] ACTIVE 1.0.0");
        var host = new FakeHost { Udp = false, Reply = () => Players(0) };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(10));

        Assert.Contains("safe mode", Assert.Single(host.Relaunches));
        Assert.True(monitor.PlanLaunch(false).SafeMode);
    }

    [Fact]
    public async Task Unreadable_Udp_Table_Is_Not_Evidence()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        var host = new FakeHost { Udp = null, Reply = () => Players(3) };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(5));

        Assert.Equal(ChildReadinessStates.Ready, monitor.Readiness);
        Assert.Empty(host.Relaunches);
    }

    [Fact]
    public async Task Activation_Owned_Launch_Is_Left_To_Activation_Verification()
    {
        var monitor = NewMonitor();
        Begin(monitor, activationOwned: true);
        var host = new FakeHost { ActivationOwns = true, Udp = false };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(10));

        Assert.Equal(0, host.Probes);
        Assert.Empty(host.Relaunches);
        Assert.Equal(ChildReadinessStates.Activation, monitor.Readiness);
    }

    [Fact]
    public async Task Activation_Owned_Launch_Is_Confirmed_Ready_Once_Activation_Verification_Ends()
    {
        var monitor = NewMonitor();
        Begin(monitor, activationOwned: true);
        var verifiedAt = _now + TimeSpan.FromMinutes(2);
        var host = new FakeHost { ActivationOwnsWhen = () => _now < verifiedAt, Reply = () => Players(0) };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(3));

        Assert.Equal(ChildReadinessStates.Ready, monitor.Readiness);
        Assert.Equal(ChildHealthStatuses.Healthy, monitor.Status);
        Assert.Empty(host.Relaunches);
    }

    [Fact]
    public async Task A_Failed_Launch_Needs_A_Players_Reply_Not_Just_Udp_To_Become_Ready()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        monitor.ObserveConsoleLine("[LoaderGuard] ACTIVE 1.0.0");
        // UDP is bound but the console does not answer until minute 8; the relaunch is refused,
        // so the watchdog keeps watching the same child after its launch failed.
        var answersAt = _now + TimeSpan.FromMinutes(8);
        var whileFailed = new List<string>();
        var host = new FakeHost
        {
            RefuseRelaunch = true,
            Reply = () => _now >= answersAt ? Players(0) : throw new TimeoutException()
        };
        host.OnProbe = () =>
        {
            if (monitor.Readiness == ChildReadinessStates.Failed)
                whileFailed.Add(monitor.Status);
        };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(11));

        Assert.Contains("safe mode", Assert.Single(host.Relaunches));
        // Steady checks kept probing: the bound port alone did not make the failed launch ready.
        Assert.True(whileFailed.Count >= 3);
        Assert.All(whileFailed, status => Assert.Equal(ChildHealthStatuses.Unhealthy, status));
        Assert.Equal(ChildReadinessStates.Ready, monitor.Readiness);
    }

    [Fact]
    public async Task Exited_Child_Is_Left_To_Crash_Handling()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        var host = new FakeHost { Running = false };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(10));

        Assert.Empty(host.Relaunches);
        Assert.Equal(ChildReadinessStates.Pending, monitor.Readiness);
    }

    [Fact]
    public async Task Fatal_Recovery_Restarts_Now_With_No_Players()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        monitor.ObserveConsoleLine("[LoaderGuard] ACTIVE 1.0.0");
        monitor.ObserveConsoleLine("[LoaderGuard] PLUGIN-FAILED Bad.dll /p/Bad.dll enable (Exception: x)");
        monitor.ObserveConsoleLine("[LoaderGuard] FATAL aborted");
        var host = new FakeHost { Reply = () => Players(0) };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(2));

        Assert.Single(host.Graceful);
        Assert.Empty(host.RoundEnd);
        Assert.Equal("now (0 players)", monitor.Snapshot().Quarantine.PendingRestart);
        Assert.Equal(new[] { "Bad.dll" }, monitor.Snapshot().Quarantine.Skip);
    }

    [Fact]
    public async Task Fatal_Recovery_Waits_For_Round_End_With_Players()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        monitor.ObserveConsoleLine("[LoaderGuard] ACTIVE 1.0.0");
        monitor.ObserveConsoleLine("[LoaderGuard] ENABLING Bad.dll /p/Bad.dll");
        monitor.ObserveConsoleLine("[ERROR] [LabApi] [LOADER] Couldn't enable the plugin Bad v1");
        monitor.ObserveConsoleLine("[LoaderGuard] FATAL aborted");
        var host = new FakeHost { Reply = () => Players(7) };

        await RunAsync(host, monitor, TimeSpan.FromMinutes(2));

        Assert.Empty(host.Graceful);
        Assert.Single(host.RoundEnd);
        Assert.Contains("round end", monitor.Snapshot().Quarantine.PendingRestart);
    }

    [Fact]
    public async Task Steady_State_Relaunches_After_Consecutive_Udp_Failures()
    {
        var monitor = NewMonitor();
        Begin(monitor);
        var host = new FakeHost { Reply = () => Players(2) };
        host.UdpWhen = () => monitor.Readiness != ChildReadinessStates.Ready;

        await RunAsync(host, monitor, TimeSpan.FromMinutes(10));

        Assert.Contains("UDP port no longer bound", Assert.Single(host.Relaunches));
        Assert.Equal(1, monitor.Snapshot().Watchdog.TotalRelaunches);
        await monitor.AlertsDrained;
        Assert.Equal("unhealthy-relaunch", Assert.Single(_alerts.Events).GetProperty("event").GetString());
    }
}
