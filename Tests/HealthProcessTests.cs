using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Health;
using LocalAdmin.V2.IO;
using Xunit;

namespace LocalAdmin.V2.Tests;

/// <summary>Tests that start real processes (the hook fixture).</summary>
[Collection("Activation hook process")]
public sealed class HealthProcessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "la-health-proc-" + Guid.NewGuid().ToString("N"));

    public HealthProcessTests() => Directory.CreateDirectory(_dir);

    private static string Fixture => Path.Combine(
        AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "LocalAdmin.HookFixture.exe" : "LocalAdmin.HookFixture");

    [Fact]
    public async Task Alert_Hook_Receives_The_Event_Json_On_Stdin()
    {
        var output = Path.Combine(_dir, "alert.json");
        var runner = new AlertHookRunner(Fixture, new[] { "fixture", "stdin-to-file", output });

        var outcome = await runner.RunAsync("{\"event\":\"ladder-safe-mode\",\"status\":\"unhealthy\"}");

        Assert.True(outcome.Ok, outcome.Error);
        using var doc = JsonDocument.Parse(File.ReadAllText(output));
        Assert.Equal("ladder-safe-mode", doc.RootElement.GetProperty("event").GetString());
    }

    [Fact]
    public async Task Alert_Hook_Is_Killed_At_The_Timeout()
    {
        var runner = new AlertHookRunner(Fixture, new[] { "fixture", "sleep" }, TimeSpan.FromSeconds(1));
        var clock = Stopwatch.StartNew();

        var outcome = await runner.RunAsync("{}");

        Assert.False(outcome.Ok);
        Assert.True(outcome.TimedOut);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task Alert_Hook_Failure_Is_Returned_Not_Thrown()
    {
        var failing = await new AlertHookRunner(Fixture, new[] { "fixture", "fail" }).RunAsync("{}");
        Assert.False(failing.Ok);
        Assert.Equal(3, failing.ExitCode);
        Assert.Contains("permission denied", failing.Error);

        var missing = await new AlertHookRunner(Path.Combine(_dir, "missing.exe"), Array.Empty<string>()).RunAsync("{}");
        Assert.False(missing.Ok);
        Assert.Contains("could not start", missing.Error);

        Assert.Throws<ArgumentException>(() => new AlertHookRunner("relative/hook", Array.Empty<string>()));
    }

    [Fact]
    public void Prelaunch_Command_Substitutes_The_Port_And_Splits_Quoted_Arguments()
    {
        var command = new PrelaunchCommand(Fixture, "-n \"/usr/local/sbin/fix owner\" $port", 7841);
        Assert.Equal(new[] { "-n", "/usr/local/sbin/fix owner", "7841" }, command.Arguments);
        Assert.Throws<ArgumentException>(() => new PrelaunchCommand("sudo", "-n x", 7841));
    }

    [Fact]
    public void Prelaunch_Command_Runs_Before_The_Access_Check_And_Before_Spawn()
    {
        var marker = Path.Combine(_dir, "owner-fixed.txt");
        var monitor = NewMonitor();
        var markerSeenByWalk = false;
        var preparer = new ChildLaunchPreparer(monitor,
            new PrelaunchCommand(Fixture, $"fixture touch \"{marker}\"", 7841),
            (string _, ushort _, out bool finished) =>
            {
                markerSeenByWalk = File.Exists(marker);
                finished = true;
                return Task.FromResult(new PrelaunchReport(Array.Empty<PrelaunchFinding>(), Array.Empty<string>(), true, TimeSpan.Zero, "fp"));
            });

        var envFile = Path.Combine(_dir, "env.txt");
        var startInfo = ChildStartInfo(envFile, marker);
        preparer.Prepare(_dir, 7841, false, startInfo);
        RunToExit(startInfo);

        Assert.True(markerSeenByWalk);
        Assert.Contains("marker=present", File.ReadAllLines(envFile));
        Assert.True(monitor.Snapshot().PrelaunchCommand!.Ok);
    }

    [Fact]
    public void Prelaunch_Command_Timeout_Or_Failure_Does_Not_Block_The_Launch()
    {
        var monitor = NewMonitor();
        var walked = false;
        PrelaunchCommand Command(string args) => new(Fixture, args, 7841, TimeSpan.FromSeconds(1));
        ChildLaunchPreparer.StartWalk walk = (string _, ushort _, out bool finished) =>
        {
            walked = true;
            finished = true;
            return Task.FromResult(new PrelaunchReport(Array.Empty<PrelaunchFinding>(), Array.Empty<string>(), true, TimeSpan.Zero, "fp"));
        };

        var clock = Stopwatch.StartNew();
        new ChildLaunchPreparer(monitor, Command("fixture sleep"), walk).Prepare(_dir, 7841, false, new ProcessStartInfo(Fixture));
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(8));
        Assert.True(walked);
        Assert.True(monitor.Snapshot().PrelaunchCommand!.TimedOut);

        walked = false;
        new ChildLaunchPreparer(monitor, Command("fixture fail"), walk).Prepare(_dir, 7841, false, new ProcessStartInfo(Fixture));
        Assert.True(walked);
        var failed = monitor.Snapshot();
        Assert.Equal(3, failed.PrelaunchCommand!.ExitCode);
        Assert.Contains(failed.Reasons, r => r.StartsWith("prelaunch command failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Child_Receives_The_Quarantine_And_Safe_Mode_Variables()
    {
        var envFile = Path.Combine(_dir, "env.txt");

        var quarantined = ChildStartInfo(envFile);
        ChildLaunchEnvironment.Apply(quarantined, new ChildLaunchPlan(false, new[] { "ScpTiers.dll", "SCP294.dll" }, false));
        RunToExit(quarantined);
        var lines = File.ReadAllLines(envFile);
        Assert.Contains("skip=ScpTiers.dll;SCP294.dll", lines);
        Assert.Contains("safe=<unset>", lines);

        var safe = ChildStartInfo(envFile);
        ChildLaunchEnvironment.Apply(safe, new ChildLaunchPlan(false, Array.Empty<string>(), true));
        RunToExit(safe);
        Assert.Contains("safe=1", File.ReadAllLines(envFile));
    }

    [Fact]
    public void Activation_Launches_And_Full_Launches_Never_Pass_The_Variables()
    {
        var envFile = Path.Combine(_dir, "env.txt");
        Environment.SetEnvironmentVariable(QuarantineLadder.SkipVariable, "Inherited.dll");
        Environment.SetEnvironmentVariable(QuarantineLadder.SafeModeVariable, "1");
        try
        {
            foreach (var plan in new[] { new ChildLaunchPlan(true, new[] { "A.dll" }, true), ChildLaunchPlan.Full })
            {
                var startInfo = ChildStartInfo(envFile);
                ChildLaunchEnvironment.Apply(startInfo, plan);
                RunToExit(startInfo);
                var lines = File.ReadAllLines(envFile);
                Assert.Contains("skip=<unset>", lines);
                Assert.Contains("safe=<unset>", lines);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(QuarantineLadder.SkipVariable, null);
            Environment.SetEnvironmentVariable(QuarantineLadder.SafeModeVariable, null);
        }
    }

    [Fact]
    public void New_Config_Keys_Round_Trip_With_Defaults()
    {
        var defaults = new Config();
        Assert.True(defaults.ChildHealthWatchdogEnabled);
        Assert.True(defaults.PrelaunchLoaderCheckEnabled);
        Assert.Equal(180, defaults.ChildHealthStartupGraceSeconds);
        Assert.Equal(60, defaults.ChildHealthCheckIntervalSeconds);
        Assert.Equal(2, defaults.ChildHealthFailureThreshold);
        Assert.Equal(2, defaults.ChildHealthMaxRelaunches);
        Assert.Equal(30, defaults.ChildHealthRelaunchWindowMinutes);
        Assert.Equal(string.Empty, defaults.ChildHealthAlertCommand);
        Assert.Equal(string.Empty, defaults.PrelaunchCommand);

        var cfg = new Config
        {
            ChildHealthWatchdogEnabled = false,
            PrelaunchLoaderCheckEnabled = false,
            ChildHealthStartupGraceSeconds = 240,
            ChildHealthMaxRelaunches = 1,
            ChildHealthAlertCommand = "/usr/local/bin/notify",
            ChildHealthAlertArgs = "--channel ops",
            PrelaunchCommand = "/usr/bin/sudo",
            PrelaunchCommandArgs = "-n /usr/local/sbin/scpsl-labapi-owner-fix $port"
        };
        var round = Config.DeserializeConfig(cfg.SerializeConfig().Split('\n').Select(l => l.TrimEnd('\r')).ToArray());
        Assert.False(round.ChildHealthWatchdogEnabled);
        Assert.False(round.PrelaunchLoaderCheckEnabled);
        Assert.Equal(240, round.ChildHealthStartupGraceSeconds);
        Assert.Equal(1, round.ChildHealthMaxRelaunches);
        Assert.Equal("/usr/local/bin/notify", round.ChildHealthAlertCommand);
        Assert.Equal("--channel ops", round.ChildHealthAlertArgs);
        Assert.Equal("/usr/bin/sudo", round.PrelaunchCommand);
        Assert.Equal("-n /usr/local/sbin/scpsl-labapi-owner-fix $port", round.PrelaunchCommandArgs);
    }

    private ChildHealthMonitor NewMonitor()
    {
        var monitor = new ChildHealthMonitor();
        monitor.Configure(new ChildHealthOptions(), Path.Combine(_dir, "health.json"), null, 7841, null);
        return monitor;
    }

    private static ProcessStartInfo ChildStartInfo(string envFile, string? marker = null)
    {
        var startInfo = new ProcessStartInfo(Fixture) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add("fixture");
        startInfo.ArgumentList.Add("env");
        startInfo.ArgumentList.Add(envFile);
        if (marker != null)
            startInfo.ArgumentList.Add(marker);
        return startInfo;
    }

    private static void RunToExit(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo)!;
        Assert.True(process.WaitForExit(30000));
        Assert.Equal(0, process.ExitCode);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* test cleanup */ }
    }
}
