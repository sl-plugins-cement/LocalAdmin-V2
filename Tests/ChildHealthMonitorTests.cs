using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Health;
using Xunit;

namespace LocalAdmin.V2.Tests;

internal sealed class RecordingAlertRunner : IAlertHookRunner
{
    private readonly List<JsonElement> _events = new();

    internal IReadOnlyList<JsonElement> Events
    {
        get { lock (_events) return _events.ToList(); }
    }

    internal IEnumerable<string> EventNames => Events.Select(e => e.GetProperty("event").GetString()!);

    public Task<AlertHookOutcome> RunAsync(string eventJson, CancellationToken cancellationToken = default)
    {
        lock (_events)
            _events.Add(JsonDocument.Parse(eventJson).RootElement.Clone());
        return Task.FromResult(new AlertHookOutcome(true, 0, false, null));
    }
}

public sealed class ChildHealthMonitorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "la-health-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
    private readonly RecordingAlertRunner _alerts = new();

    private string StatePath => Path.Combine(_dir, "health.json");

    private ChildHealthMonitor NewMonitor(ChildHealthOptions? options = null)
    {
        var monitor = new ChildHealthMonitor(() => _now);
        monitor.Configure(options ?? new ChildHealthOptions(), StatePath, _alerts, 7841, "oa/test");
        return monitor;
    }

    private static void Launch(ChildHealthMonitor monitor, string? fingerprint = "fp-1", bool activationOwned = false)
    {
        monitor.ApplyPrelaunch(new PrelaunchReport(Array.Empty<PrelaunchFinding>(), Array.Empty<string>(), true, TimeSpan.Zero, fingerprint));
        var plan = monitor.PlanLaunch(activationOwned);
        monitor.BeginChild(1234, plan);
    }

    private static void Feed(ChildHealthMonitor monitor, params string[] lines)
    {
        foreach (var line in lines)
            monitor.ObserveConsoleLine(line);
    }

    [Fact]
    public async Task Healthy_Start_Is_Healthy_Without_An_Alert()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Assert.Equal(ChildHealthStatuses.Starting, monitor.Status);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0");
        monitor.MarkReady("UDP port bound; correlated players reply: 0");

        await monitor.AlertsDrained;
        Assert.Equal(ChildHealthStatuses.Healthy, monitor.Status);
        Assert.Empty(_alerts.Events);
        var snapshot = monitor.Snapshot();
        Assert.True(snapshot.LoaderGuard.ActiveSeen);
        Assert.Equal("1.0.0", snapshot.LoaderGuard.ActiveVersion);
        Assert.True(File.Exists(StatePath));
    }

    [Fact]
    public async Task Ladder_Quarantines_Then_Safe_Mode_Then_Bounded_Relaunch_Then_Holds()
    {
        var monitor = NewMonitor();

        // Launch 1: a plugin hangs in Enable.
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0", "[LoaderGuard] ENABLING Hangs.dll /p/Hangs.dll");
        var first = monitor.OnLaunchFailed("not ready 180 s after launch", childExited: false);
        Assert.Equal(LadderAction.Quarantine, first!.Decision.Action);
        Assert.True(first.Relaunch);
        Assert.Null(first.RelaunchReservedAt);

        // Launch 2 runs without it, still fails with nothing to blame: safe mode.
        Launch(monitor);
        Assert.Equal(new[] { "Hangs.dll" }, monitor.Snapshot().Launch.Skip);
        Assert.Equal(ChildHealthStatuses.Degraded, monitor.Status);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0", "[LoaderGuard] QUARANTINED Hangs.dll /p/Hangs.dll");
        var second = monitor.OnLaunchFailed("not ready 180 s after launch", childExited: false);
        Assert.Equal(LadderAction.SafeMode, second!.Decision.Action);
        Assert.True(second.Relaunch);

        // Launch 3 is vanilla and still fails: not a plugin problem, bounded relaunches.
        Launch(monitor);
        Assert.True(monitor.Snapshot().Launch.SafeMode);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0", "[LoaderGuard] SAFE-MODE");
        var third = monitor.OnLaunchFailed("not ready 180 s after launch", childExited: false);
        Assert.Equal(LadderAction.NotPlugin, third!.Decision.Action);
        Assert.True(third.Relaunch);
        Assert.NotNull(third.RelaunchReservedAt);
        Assert.False(monitor.Snapshot().Quarantine.SafeMode);

        Launch(monitor);
        _now = _now.AddMinutes(3);
        var fourth = monitor.OnLaunchFailed("not ready", childExited: false);
        Assert.True(fourth!.Relaunch);

        Launch(monitor);
        _now = _now.AddMinutes(3);
        var fifth = monitor.OnLaunchFailed("not ready", childExited: false);
        Assert.False(fifth!.Relaunch);
        Assert.True(monitor.Holding);
        Assert.Equal(ChildHealthStatuses.Unhealthy, monitor.Status);

        await monitor.AlertsDrained;
        Assert.Equal(
            new[] { "ladder-quarantine", "ladder-safe-mode", "ladder-not-plugin", "ladder-not-plugin", "ladder-not-plugin" },
            _alerts.EventNames.ToArray());
        var last = _alerts.Events.Last();
        Assert.Contains(last.GetProperty("health").GetProperty("reasons").EnumerateArray(), r => r.GetString()!.Contains("holding"));

        // A bound port alone does not make the held child ready; a full readiness probe does.
        Assert.Equal(0, monitor.RecordSteadyCheck(true, "UDP port bound"));
        Assert.Equal(ChildReadinessStates.Failed, monitor.Readiness);
        Assert.True(monitor.Holding);
        Assert.Equal(ChildHealthStatuses.Unhealthy, monitor.Status);
        monitor.MarkReady("UDP port bound; correlated players reply: 0");
        Assert.False(monitor.Holding);
        // Ready, and still degraded: Hangs.dll stays quarantined for the next launch.
        Assert.Equal(ChildHealthStatuses.Degraded, monitor.Status);
    }

    [Fact]
    public async Task Missing_Loader_Guard_Goes_Straight_To_Bounded_Relaunch_With_An_Alert()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[ERROR] [LabApi] [LOADER] Couldn't load the plugin inside '/p/A.dll'");
        var outcome = monitor.OnLaunchFailed("not ready", childExited: false);

        Assert.Equal(LadderAction.NotPlugin, outcome!.Decision.Action);
        Assert.True(outcome.Decision.GuardMissing);
        Assert.False(monitor.QuarantineActive);
        await monitor.AlertsDrained;
        var alert = Assert.Single(_alerts.Events);
        Assert.Equal("loader-guard-missing", alert.GetProperty("event").GetString());
        Assert.Contains("loader guard is missing", alert.GetProperty("message").GetString());
    }

    [Fact]
    public void Crash_Before_Readiness_Shapes_The_Next_Launch_Without_Spending_The_Budget()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0", "[LoaderGuard] ENABLING Crashes.dll /p/Crashes.dll");
        var outcome = monitor.OnLaunchFailed("the game process exited before it became ready", childExited: true);

        Assert.Equal(LadderAction.Quarantine, outcome!.Decision.Action);
        Assert.False(outcome.Relaunch);
        Assert.Equal(new[] { "Crashes.dll" }, monitor.PlanLaunch(false).Skip);
        Assert.Equal(0, monitor.Snapshot().Watchdog.TotalRelaunches);
    }

    [Fact]
    public void A_Failure_Reported_For_Another_Child_Is_Ignored()
    {
        // A stale session's heartbeat monitor or exit handler names the child it launched, which
        // is no longer the current one (BeginChild(1234)).
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0");

        Assert.Null(monitor.OnLaunchFailed("the game stopped sending heartbeats before it became ready", childExited: true, childPid: 999));
        Assert.Equal(ChildReadinessStates.Pending, monitor.Readiness);
        Assert.False(monitor.QuarantineActive);

        var current = monitor.OnLaunchFailed("the game stopped sending heartbeats before it became ready", childExited: true, childPid: 1234);
        Assert.Equal(LadderAction.SafeMode, current!.Decision.Action);
    }

    [Fact]
    public void Ready_Or_Activation_Launches_Are_Not_Laddered()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        monitor.MarkReady("ready");
        Assert.Null(monitor.OnLaunchFailed("the game process exited before it became ready", childExited: true));

        Launch(monitor, activationOwned: true);
        Assert.True(monitor.ActivationOwnsLaunch);
        Assert.Equal(ChildReadinessStates.Activation, monitor.Readiness);
        Assert.Null(monitor.OnLaunchFailed("not ready", childExited: false));
    }

    [Fact]
    public async Task Quarantine_Persists_Across_LocalAdmin_Restarts()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0", "[LoaderGuard] PLUGIN-FAILED A.dll /p/A.dll instantiate (TypeLoadException: x)");
        monitor.OnLaunchFailed("not ready", childExited: false);
        await monitor.AlertsDrained;

        var restarted = NewMonitor();
        var plan = restarted.PlanLaunch(false);
        Assert.Equal(new[] { "A.dll" }, plan.Skip);
        Assert.False(plan.SafeMode);

        var persisted = JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement.GetProperty("quarantine");
        Assert.True(persisted.GetProperty("active").GetBoolean());
        Assert.Equal("fp-1", persisted.GetProperty("fingerprint").GetString());
        Assert.Contains("A.dll", persisted.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Quarantine_Clears_When_The_Plugin_Trees_Change()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0");
        monitor.OnLaunchFailed("not ready", childExited: false);
        Assert.True(monitor.QuarantineActive);

        // Same files: kept.
        Launch(monitor, fingerprint: "fp-1");
        Assert.True(monitor.Snapshot().Launch.SafeMode);

        // An operator fixes a plugin: the next launch tries the full set.
        Launch(monitor, fingerprint: "fp-2");
        Assert.False(monitor.QuarantineActive);
        Assert.False(monitor.Snapshot().Launch.SafeMode);
        await monitor.AlertsDrained;
        Assert.Contains("quarantine-cleared", _alerts.EventNames);
    }

    [Fact]
    public void Quarantine_Clears_When_A_Managed_Activation_Starts()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0");
        monitor.OnLaunchFailed("not ready", childExited: false);

        var plan = monitor.PlanLaunch(activationOwned: true);
        Assert.True(plan.ActivationOwned);
        Assert.Empty(plan.Skip);
        Assert.False(plan.SafeMode);
        Assert.False(monitor.QuarantineActive);
        Assert.Equal("cleared", monitor.Snapshot().Quarantine.History.Last().Action);
    }

    [Fact]
    public void Quarantine_Clears_On_Operator_Request()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0");
        monitor.OnLaunchFailed("not ready", childExited: false);
        monitor.BeginChild(1235, monitor.PlanLaunch(false));
        Assert.True(monitor.Snapshot().Launch.SafeMode);

        Assert.True(monitor.ClearQuarantine("cleared by an operator (health clear)"));
        Assert.False(monitor.ClearQuarantine("again"));
        // The running child keeps its safe mode until it is relaunched, and says so.
        Assert.Contains("safe mode: running without plugins (cleared; the next launch tries the full plugin set)", monitor.Snapshot().Reasons);
        var plan = monitor.PlanLaunch(false);
        Assert.Empty(plan.Skip);
        Assert.False(plan.SafeMode);
    }

    [Fact]
    public async Task Fatal_On_A_Ready_Server_Quarantines_The_Culprit_When_Attributable()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor,
            "[LoaderGuard] ACTIVE 1.0.0",
            "[LoaderGuard] PLUGIN-FAILED Bad.dll /p/Bad.dll enable (Exception: boom)",
            "[ERROR] [LabApi] [LOADER] [LoaderGuard] FATAL plugin loading aborted");
        Assert.Equal(ChildHealthStatuses.Degraded, monitor.Status);
        monitor.MarkReady("ready");

        var recovery = monitor.TakeFatalRecovery();
        Assert.Equal(new[] { "Bad.dll" }, recovery!.Culprits);
        Assert.Null(monitor.TakeFatalRecovery());
        monitor.NoteFatalRecoveryScheduled(recovery, "now (0 players)");
        Assert.Equal(new[] { "Bad.dll" }, monitor.PlanLaunch(false).Skip);

        await monitor.AlertsDrained;
        Assert.Contains("loader-guard-fatal", _alerts.EventNames);
        Assert.Contains("fatal-recovery", _alerts.EventNames);
    }

    [Fact]
    public async Task Unattributable_Fatal_Stays_Degraded_With_An_Alert_And_No_Relaunch()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor, "[LoaderGuard] ACTIVE 1.0.0", "[LoaderGuard] FATAL plugin loading aborted");
        monitor.MarkReady("ready");

        Assert.Null(monitor.TakeFatalRecovery());
        Assert.Equal(ChildHealthStatuses.Degraded, monitor.Status);
        Assert.Contains(monitor.Snapshot().Reasons, r => r.StartsWith("running without plugins", StringComparison.Ordinal));
        Assert.False(monitor.QuarantineActive);
        await monitor.AlertsDrained;
        Assert.Equal(new[] { "loader-guard-fatal" }, _alerts.EventNames.ToArray());
    }

    [Fact]
    public async Task Skipped_Dir_And_Duplicate_Markers_Warn_And_Alert_Once()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        Feed(monitor,
            "[LoaderGuard] ACTIVE 1.0.0",
            "[LoaderGuard] SKIPPED-DIR /p/7777/x (UnauthorizedAccessException: denied)",
            "[LoaderGuard] SKIPPED-DIR /p/7777/x (UnauthorizedAccessException: denied)",
            "[LoaderGuard] DUPLICATE Foo /p/backup/Foo.dll kept /p/Foo.dll");
        monitor.MarkReady("ready");

        Assert.Equal(ChildHealthStatuses.Warning, monitor.Status);
        await monitor.AlertsDrained;
        Assert.Equal(new[] { "loader-guard-skipped-dir", "loader-guard-duplicate" }, _alerts.EventNames.ToArray());
    }

    [Fact]
    public async Task Repeated_Prelaunch_Findings_Alert_At_The_Repeat_Rate()
    {
        var monitor = NewMonitor();
        var findings = new[] { new PrelaunchFinding(PrelaunchFinding.Warning, PrelaunchFindingKinds.NestedPluginDll, "/p/backup/A.dll", "nested") };
        var report = new PrelaunchReport(findings, Array.Empty<string>(), true, TimeSpan.Zero, "fp");
        monitor.ApplyPrelaunch(report);
        _now = _now.AddMinutes(10);
        monitor.ApplyPrelaunch(report);
        _now = _now.AddMinutes(25);
        monitor.ApplyPrelaunch(report);

        await monitor.AlertsDrained;
        Assert.Equal(2, _alerts.EventNames.Count(e => e == "prelaunch-findings"));
    }

    [Fact]
    public async Task Steady_Failures_Relaunch_Within_The_Bound_Then_Hold_And_Remind()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        monitor.MarkReady("ready");

        Assert.Equal(1, monitor.RecordSteadyCheck(false, "UDP port not bound"));
        Assert.Equal(1, monitor.RecordSteadyCheck(null, "table unreadable"));
        Assert.Equal(2, monitor.RecordSteadyCheck(false, "UDP port not bound"));
        Assert.NotNull(monitor.ReportSteadyUnhealthy("UDP port has not been bound for 2 consecutive checks"));
        Assert.NotNull(monitor.ReportSteadyUnhealthy("again"));
        Assert.Null(monitor.ReportSteadyUnhealthy("again"));
        Assert.True(monitor.Holding);

        monitor.RemindIfHolding();
        _now = _now.AddMinutes(31);
        monitor.RemindIfHolding();
        await monitor.AlertsDrained;
        Assert.Equal(new[] { "unhealthy-relaunch", "unhealthy-relaunch", "unhealthy-holding", "still-unhealthy" },
            _alerts.EventNames.ToArray());

        Assert.Equal(0, monitor.RecordSteadyCheck(true, "UDP port bound"));
        Assert.False(monitor.Holding);
    }

    [Fact]
    public async Task Alerts_Are_Rate_Limited()
    {
        var monitor = NewMonitor(new ChildHealthOptions { AlertBurst = 2 });
        Launch(monitor);
        Feed(monitor,
            "[LoaderGuard] SKIPPED-DIR /a (E: x)",
            "[LoaderGuard] SKIPPED-DIR /b (E: x)",
            "[LoaderGuard] SKIPPED-DIR /c (E: x)");
        await monitor.AlertsDrained;
        Assert.Equal(2, _alerts.Events.Count);

        _now = _now.AddMinutes(11);
        Feed(monitor, "[LoaderGuard] SKIPPED-DIR /d (E: x)");
        await monitor.AlertsDrained;
        Assert.Equal(1, _alerts.Events.Last().GetProperty("suppressed_since_last").GetInt32());
    }

    [Fact]
    public void Prelaunch_Command_Failure_Is_Recorded_As_A_Warning()
    {
        var monitor = NewMonitor();
        monitor.RecordPrelaunchCommand("/usr/bin/sudo -n fix 7841",
            new HookProcessOutcome(false, 1, false, "exited 1: sudo: a password is required", "", "", TimeSpan.FromMilliseconds(12)));
        var snapshot = monitor.Snapshot();
        Assert.False(snapshot.PrelaunchCommand!.Ok);
        Assert.Equal(1, snapshot.PrelaunchCommand.ExitCode);
        Assert.Equal(ChildHealthStatuses.Warning, snapshot.Status);
    }

    [Fact]
    public void Snapshot_Serializes_As_Snake_Case_Json()
    {
        var monitor = NewMonitor();
        Launch(monitor);
        var json = ChildHealthMonitor.Serialize(monitor.Snapshot());
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("starting", root.GetProperty("status").GetString());
        Assert.Equal(1234, root.GetProperty("child_pid").GetInt32());
        Assert.False(root.GetProperty("loader_guard").GetProperty("active_seen").GetBoolean());
        Assert.Equal(0, root.GetProperty("watchdog").GetProperty("relaunches_in_window").GetInt32());
        Assert.False(root.GetProperty("quarantine").GetProperty("active").GetBoolean());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* test cleanup */ }
    }
}
