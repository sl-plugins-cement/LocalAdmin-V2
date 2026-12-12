using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Activation;
using LocalAdmin.V2.Core.Policy;
using LocalAdmin.V2.IO;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class StartupWatchdogTests
{
    [Fact]
    public void RecoveryIsOptInAndRoundTripsPathsWithSpaces()
    {
        Assert.Equal(0, new Config().ChildStartupTimeoutSeconds);
        var config = Config.DeserializeConfig(new[]
        {
            "child_startup_timeout_seconds: 25",
            "child_startup_labapi_root: /home/game/SCP Secret Laboratory/LabAPI"
        });
        var copy = Config.DeserializeConfig(config.SerializeConfig().Split('\n'));
        Assert.Equal(25, copy.ChildStartupTimeoutSeconds);
        Assert.Equal("/home/game/SCP Secret Laboratory/LabAPI", copy.ChildStartupLabApiRoot);
        Assert.Throws<ArgumentException>(() => new VanillaLaunch("relative", 7777));
    }

    [Fact]
    public void OnlyOrdinaryAndSettledLaunchesAllowRecovery()
    {
        var record = ActivationRecordStoreTests.Verified();
        Assert.True(StartupWatchdog.OwnsLaunch(null));
        Assert.True(StartupWatchdog.OwnsLaunch(new(false, "", record)));
        Assert.False(StartupWatchdog.OwnsLaunch(new(true, "store unreadable", null)));
        foreach (var phase in new[] { ActivationStates.Activating, ActivationStates.Verifying,
                     ActivationStates.RollingBack, ActivationStates.Pending, ActivationStates.RecoveryRequired })
            Assert.False(StartupWatchdog.OwnsLaunch(new(false, "", record with { State = phase })));
    }

    [Theory]
    [InlineData("List of players (0):")]
    [InlineData("<color=cyan>List of players (0):</color>\n")]
    public async Task QuietCorrelatedPlayerListProvesStartup(string reply)
    {
        var tracker = new PlayerCountTracker();
        var session = new PlayerProbeCoordinator(tracker, () => true);
        var ready = StartupWatchdog.WaitForReadinessAsync(TimeSpan.FromSeconds(2), () => true,
            session.ProbeQuietAsync, CancellationToken.None);
        Assert.False(session.TrySuppressQuietReply("You must join a server to execute this command.", DateTime.UtcNow, out _));
        Assert.False(session.TrySuppressQuietReply(reply.Trim() + " joined", DateTime.UtcNow, out _));
        Assert.False(ready.IsCompleted);
        Assert.True(session.TrySuppressQuietReply(reply, DateTime.UtcNow, out var line));
        tracker.ProcessConsoleLine(line!, DateTime.UtcNow, out var count);
        session.AcceptReply(count!.Value, DateTime.UtcNow);
        Assert.True(await ready);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadinessDeadlineBoundsMissingUdpAndSilentConsole(bool bound)
    {
        int probes = 0;
        async Task<PlayerProbeResult> NoReply(TimeSpan timeout, CancellationToken token)
        {
            probes++;
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
        Assert.False(await StartupWatchdog.WaitForReadinessAsync(TimeSpan.FromMilliseconds(100),
            () => bound, NoReply, CancellationToken.None));
        Assert.Equal(bound ? 1 : 0, probes);
    }

    [Fact]
    public async Task SessionCancellationIsNotATimeout()
    {
        using var stop = new CancellationTokenSource();
        var session = new PlayerProbeCoordinator(new PlayerCountTracker(), () => true);
        var pending = StartupWatchdog.WaitForReadinessAsync(TimeSpan.FromSeconds(25),
            () => true, session.ProbeQuietAsync, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryAlsoRestoresAfterAnInterruptedLaunch(bool serializedByLabApi)
    {
        var dir = Directory.CreateTempSubdirectory("la-config-");
        try
        {
            string path = Path.Combine(dir.FullName, "LabApi-7777.yml");
            string original = "# operator\r\nplugin_paths:\r\n- 7777\r\ndependency_paths:\r\n- 7777\r\n";
            File.WriteAllText(path, original);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            new VanillaLaunch(dir.FullName, 7777).Prepare();
            Assert.Contains("plugin_paths: []", File.ReadAllText(path));
            Assert.Contains("dependency_paths: []", File.ReadAllText(path));
            if (serializedByLabApi)
                File.WriteAllText(path,
                    "# List of dependency paths relative to the Dependencies folder to load from. Use $port to load from the server port's folder.\r\n" +
                    "dependency_paths: []\r\n" +
                    "# List of plugin paths relative to the Plugins folder to load from. Use $port to load from the server port's folder.\r\n" +
                    "plugin_paths: []\r\n" +
                    "# Whether to allow loading plugins even if they were built for a different major version of LabAPI.\r\n" +
                    "load_unsupported_plugins: false\r\n");
            var next = new VanillaLaunch(dir.FullName, 7777);
            Assert.Throws<IOException>(next.Prepare);
            Assert.True(next.Restore());
            Assert.False(next.Restore());
            Assert.Equal(original, File.ReadAllText(path));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(path));
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ConcurrentEditAndOriginalBothSurvive()
    {
        var dir = Directory.CreateTempSubdirectory("la-config-");
        try
        {
            string path = Path.Combine(dir.FullName, "LabApi-8910.yml");
            File.WriteAllText(path, "original");
            var config = new VanillaLaunch(dir.FullName, 8910);
            config.Prepare();
            File.AppendAllText(path, "# changed by operator\n");
            Assert.Throws<IOException>(() => config.Restore());
            Assert.EndsWith("# changed by operator\n", File.ReadAllText(path));
            Assert.Equal("original", File.ReadAllText(path + ".localadmin-original"));
        }
        finally { dir.Delete(true); }
    }
}
