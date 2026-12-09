using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Commands;
using LocalAdmin.V2.Core.Policy;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class ChildReadinessWatchdogTests
{
    private sealed class FakeHost : IChildReadinessHost
    {
        public bool IsShuttingDown { get; set; }
        public bool GameProcessRunning { get; set; } = true;
        public int? GameProcessId { get; set; } = 4242;
        public bool GameConsoleConnected { get; set; } = true;
        public bool HeartbeatMonitoringAvailable { get; set; } = true;
        public bool StartupHeartbeatReady { get; set; } = true;
        public bool IsActivationVerifying { get; set; }
        public bool? UdpBound { get; set; } = true;
        public string? UdpUnavailableReason { get; set; }
        public int? PlayersResult { get; set; } = 0;
        public Exception? PlayersException { get; set; }
        public List<string> RestartReasons { get; } = new();
        public List<string> Logs { get; } = new();

        public bool? IsGameUdpPortBound(out string? unavailableReason)
        {
            unavailableReason = UdpUnavailableReason;
            return UdpBound;
        }

        public Task<PlayerProbeResult> ProbePlayersQuietAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (PlayersException != null)
                return Task.FromException<PlayerProbeResult>(PlayersException);
            var now = DateTime.UtcNow;
            return Task.FromResult(new PlayerProbeResult(Guid.NewGuid(), PlayersResult ?? 0, now, now));
        }

        public bool ForceWatchdogRestart(string reason)
        {
            RestartReasons.Add(reason);
            IsShuttingDown = true;
            return true;
        }

        public void LogInfo(string message) => Logs.Add("INFO: " + message);
        public void LogWarning(string message) => Logs.Add("WARN: " + message);
        public void LogError(string message) => Logs.Add("ERROR: " + message);
    }

    private static ChildReadinessWatchdogOptions FastOptions(int maxRestarts = 2) => new()
    {
        Enabled = true,
        ReadinessTimeout = TimeSpan.FromMilliseconds(120),
        StartupPollInterval = TimeSpan.FromMilliseconds(15),
        SteadyPollInterval = TimeSpan.FromMilliseconds(15),
        SteadyUdpGrace = TimeSpan.FromMilliseconds(45),
        PlayerProbeTimeout = TimeSpan.FromMilliseconds(40),
        MaxConsecutiveRestarts = maxRestarts,
        Lane = "oa/dev",
        Port = 8001
    };

    [Fact]
    public async Task Empty_Healthy_Server_Reaches_Ready_And_Resets_Restart_Counter()
    {
        var host = new FakeHost { UdpBound = true, PlayersResult = 0 };
        var watchdog = new ChildReadinessWatchdog(host, FastOptions(), prelaunch: null, initialConsecutiveRestarts: 2);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watchdog.RunAsync(cts.Token));

        var snapshot = watchdog.GetSnapshot();
        Assert.Equal("ready", snapshot.State);
        Assert.True(snapshot.Ok);
        Assert.Equal(0, snapshot.LastPlayers);
        Assert.Equal(0, snapshot.ConsecutiveWatchdogRestarts);
        Assert.Empty(host.RestartReasons);

        var typed = HealthCommand.Serialize(HealthCommand.FromSnapshot("oa/dev", snapshot));
        Assert.Contains("\"operation\":\"server.health\"", typed);
        Assert.Contains("\"state\":\"ready\"", typed);
    }

    [Fact]
    public async Task FastMenu_Zombie_Unbound_Udp_Triggers_Bounded_Restart_And_Alert()
    {
        var host = new FakeHost
        {
            StartupHeartbeatReady = true,
            UdpBound = false,
            PlayersException = new TimeoutException("You must join a server")
        };

        ChildReadinessSnapshot? alerted = null;
        var watchdog = new ChildReadinessWatchdog(
            host,
            FastOptions(maxRestarts: 2),
            prelaunch: null,
            initialConsecutiveRestarts: 0,
            alertSender: (snap, _) =>
            {
                alerted = snap;
                return Task.CompletedTask;
            });

        watchdog.ObserveLoaderFault("UnauthorizedAccessException: Access to path '.../assets' is denied.");
        await watchdog.RunAsync(CancellationToken.None);

        Assert.NotNull(alerted);
        Assert.Equal("unhealthy", alerted!.State);
        Assert.False(alerted.Ok);
        Assert.Contains("UnauthorizedAccessException", alerted.LastLoaderFault);
        Assert.Single(host.RestartReasons);
        Assert.Equal(1, watchdog.ConsecutiveRestarts);
    }

    [Fact]
    public async Task Unhealed_Prelaunch_Permission_Fault_Holds_Restart_And_Alerts_Once()
    {
        var host = new FakeHost { UdpBound = false };
        var prelaunch = new LoaderPrelaunchReport
        {
            ScannedRoots = new[] { "/plugins/7777" },
            InaccessiblePaths = new[] { "/plugins/7777/assets" },
            NestedPluginDlls = Array.Empty<string>(),
            HelperAttempted = false,
            Healed = false
        };

        var alertCount = 0;
        var watchdog = new ChildReadinessWatchdog(
            host,
            FastOptions(maxRestarts: 2),
            prelaunch,
            initialConsecutiveRestarts: 0,
            alertSender: (_, _) =>
            {
                alertCount++;
                return Task.CompletedTask;
            });

        await watchdog.RunAsync(CancellationToken.None);

        Assert.Equal(1, alertCount);
        Assert.Empty(host.RestartReasons);
        Assert.Equal("unhealthy", watchdog.GetSnapshot().State);
    }

    [Fact]
    public async Task Respects_Max_Consecutive_Restarts_Limit()
    {
        var host = new FakeHost { UdpBound = false };
        var watchdog = new ChildReadinessWatchdog(host, FastOptions(maxRestarts: 2), prelaunch: null, initialConsecutiveRestarts: 2);

        await watchdog.RunAsync(CancellationToken.None);

        Assert.Empty(host.RestartReasons);
        Assert.Equal(2, watchdog.ConsecutiveRestarts);
        Assert.Contains(host.Logs, l => l.Contains("Recovery restart limit reached", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Defers_To_Managed_Activation_Then_Transitions_To_Ready()
    {
        var host = new FakeHost { IsActivationVerifying = true, UdpBound = false };
        var watchdog = new ChildReadinessWatchdog(host, FastOptions(), prelaunch: null, initialConsecutiveRestarts: 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(260));
        var task = watchdog.RunAsync(cts.Token);

        await Task.Delay(50);
        Assert.Equal("deferred-to-activation", watchdog.GetSnapshot().State);
        Assert.Empty(host.RestartReasons);

        host.UdpBound = true;
        host.PlayersResult = 3;
        host.IsActivationVerifying = false;

        await Task.Delay(100);
        Assert.Equal("ready", watchdog.GetSnapshot().State);
        Assert.Equal(3, watchdog.GetSnapshot().LastPlayers);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task Steady_State_Lost_Udp_And_Failed_Probe_Triggers_Recovery_Restart()
    {
        var host = new FakeHost { UdpBound = true, PlayersResult = 1 };
        var watchdog = new ChildReadinessWatchdog(host, FastOptions(maxRestarts: 2), prelaunch: null, initialConsecutiveRestarts: 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var task = watchdog.RunAsync(cts.Token);

        await Task.Delay(60);
        Assert.Equal("ready", watchdog.GetSnapshot().State);

        host.UdpBound = false;
        host.PlayersException = new TimeoutException("no reply");

        await task;

        Assert.Equal("degraded", watchdog.GetSnapshot().State);
        Assert.Single(host.RestartReasons);
    }
}
