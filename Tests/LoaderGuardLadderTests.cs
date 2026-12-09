using System;
using LocalAdmin.V2.Core.Health;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class LoaderGuardLadderTests
{
    [Theory]
    [InlineData("[LoaderGuard] ACTIVE 1.2.0", "Active", "1.2.0")]
    [InlineData("[ERROR] [LabApi] [LOADER] [LoaderGuard] FATAL GetFiles threw", "Fatal", "GetFiles threw")]
    [InlineData("[WARN] [LabApi] [LoaderGuard] SKIPPED-DIR /x/plugins/7777/bad (UnauthorizedAccessException: denied)", "SkippedDirectory", "/x/plugins/7777/bad (UnauthorizedAccessException: denied)")]
    [InlineData("[LoaderGuard] DUPLICATE Foo /p/backup/Foo.dll kept /p/Foo.dll", "Duplicate", "Foo /p/backup/Foo.dll kept /p/Foo.dll")]
    [InlineData("[INFO] [LabApi] [LoaderGuard] SAFE-MODE", "SafeMode", "")]
    public void Parses_Marker_Kinds_Behind_LabApi_Prefixes(string line, string kind, string detail)
    {
        Assert.True(LoaderGuardMarkers.TryParse(line, out var marker));
        Assert.Equal(Enum.Parse<LoaderGuardMarkerKind>(kind), marker!.Kind);
        Assert.Equal(detail, marker.Detail);
    }

    [Fact]
    public void Parses_Plugin_File_Names_And_Failure_Stage()
    {
        Assert.True(LoaderGuardMarkers.TryParse(
            @"[ERROR] [LabApi] [LoaderGuard] PLUGIN-FAILED ScpTiers.dll C:\sl\LabAPI\plugins\7841\ScpTiers.dll enable (NullReferenceException: Object reference not set)",
            out var failed));
        Assert.Equal(LoaderGuardMarkerKind.PluginFailed, failed!.Kind);
        Assert.Equal("ScpTiers.dll", failed.FileName);
        Assert.Equal("enable", failed.Stage);

        Assert.True(LoaderGuardMarkers.TryParse(
            "[LoaderGuard] ENABLING My Plugin.dll /home/scpsl/.config/SCP Secret Laboratory/LabAPI/plugins/7777/My Plugin.dll",
            out var enabling));
        Assert.Equal(LoaderGuardMarkerKind.Enabling, enabling!.Kind);
        Assert.Equal("My Plugin.dll", enabling.FileName);

        Assert.True(LoaderGuardMarkers.TryParse("[LoaderGuard] QUARANTINED SCP294.dll /p/SCP294.dll", out var quarantined));
        Assert.Equal(LoaderGuardMarkerKind.Quarantined, quarantined!.Kind);
        Assert.Equal("SCP294.dll", quarantined.FileName);
    }

    [Theory]
    [InlineData("You must join a server to execute this command.")]
    [InlineData("[LoaderGuard] SOMETHING-NEW x")]
    [InlineData("[LoaderGuard] ENABLING no-dll-here")]
    [InlineData("LoaderGuard ACTIVE 1.0")]
    [InlineData("")]
    public void Ignores_Lines_That_Are_Not_Markers(string line)
    {
        Assert.False(LoaderGuardMarkers.TryParse(line, out _));
    }

    [Fact]
    public void Attributes_Plugin_Failed_And_LabApi_Load_Failures()
    {
        var attribution = new LaunchAttribution();
        attribution.ObserveMarker(Marker("[LoaderGuard] PLUGIN-FAILED A.dll /p/A.dll load (BadImageFormatException: bad)"));
        attribution.ObserveLine("[ERROR] [LabApi] [LOADER] Couldn't load the plugin inside '/p/7777/B.dll'");
        attribution.ObserveLine(@"[ERROR] [LabApi] [LOADER] Couldn't load the plugin inside 'C:\p\7777\a.dll'");

        Assert.Equal(new[] { "A.dll", "B.dll" }, attribution.Implicated);
    }

    [Fact]
    public void Attributes_Enable_Failure_To_The_Plugin_Announced_With_Enabling()
    {
        var attribution = new LaunchAttribution();
        attribution.ObserveMarker(Marker("[LoaderGuard] ENABLING Good.dll /p/Good.dll"));
        attribution.ObserveLine("[INFO] [LabApi] [LOADER] Successfully enabled Good v1.0.0");
        attribution.ObserveMarker(Marker("[LoaderGuard] ENABLING Bad.dll /p/Bad.dll"));
        attribution.ObserveLine("[ERROR] [LabApi] [LOADER] Couldn't enable the plugin Bad v1.0.0");

        Assert.Null(attribution.OutstandingEnabling);
        Assert.Equal(new[] { "Bad.dll" }, attribution.Implicated);
    }

    [Fact]
    public void Attributes_A_Hang_Or_Crash_To_The_Last_Unfinished_Enabling()
    {
        var attribution = new LaunchAttribution();
        attribution.ObserveMarker(Marker("[LoaderGuard] ENABLING Good.dll /p/Good.dll"));
        attribution.ObserveLine("[INFO] [LabApi] [LOADER] Successfully enabled Good v1.0.0");
        attribution.ObserveMarker(Marker("[LoaderGuard] ENABLING Hangs.dll /p/Hangs.dll"));

        Assert.Equal("Hangs.dll", attribution.OutstandingEnabling);
        Assert.Equal(new[] { "Hangs.dll" }, attribution.Implicated);
    }

    [Fact]
    public void Describes_Why_Each_Plugin_Is_Blamed()
    {
        var attribution = new LaunchAttribution();
        Assert.Equal(string.Empty, attribution.Describe());

        attribution.ObserveLine("[ERROR] [LabApi] [LOADER] Couldn't load the plugin inside '/p/7777/B.dll'");
        attribution.ObserveMarker(Marker("[LoaderGuard] ENABLING Hangs.dll /p/Hangs.dll"));

        Assert.Equal("B.dll failed to load or enable; Hangs.dll started enabling and never finished", attribution.Describe());
    }

    [Fact]
    public void Ladder_Quarantines_Attributable_Failures_First()
    {
        var decision = QuarantineLadder.Decide(Array.Empty<string>(), false, false, true, new[] { "Hangs.dll" }, "not ready",
            "Hangs.dll started enabling and never finished");
        Assert.Equal(LadderAction.Quarantine, decision.Action);
        Assert.Equal(new[] { "Hangs.dll" }, decision.Skip);
        Assert.False(decision.SafeMode);
        Assert.Equal("not ready; Hangs.dll started enabling and never finished, so relaunching with Hangs.dll quarantined", decision.Message);
    }

    [Fact]
    public void Ladder_Uses_Safe_Mode_When_Unattributable_Or_Still_Failing_After_Quarantine()
    {
        var unattributable = QuarantineLadder.Decide(Array.Empty<string>(), false, false, true, Array.Empty<string>(), "not ready");
        Assert.Equal(LadderAction.SafeMode, unattributable.Action);
        Assert.True(unattributable.SafeMode);

        var afterQuarantine = QuarantineLadder.Decide(new[] { "A.dll" }, false, false, true, new[] { "B.dll" }, "not ready");
        Assert.Equal(LadderAction.SafeMode, afterQuarantine.Action);
        Assert.Contains("A.dll", afterQuarantine.Skip);
    }

    [Fact]
    public void Ladder_Treats_A_Safe_Mode_Failure_As_Not_A_Plugin_Problem()
    {
        var decision = QuarantineLadder.Decide(Array.Empty<string>(), true, false, true, Array.Empty<string>(), "not ready");
        Assert.Equal(LadderAction.NotPlugin, decision.Action);
        Assert.False(decision.SafeMode);
        Assert.False(decision.GuardMissing);
    }

    [Fact]
    public void Ladder_Goes_Straight_To_Bounded_Relaunch_Without_The_Loader_Guard()
    {
        var decision = QuarantineLadder.Decide(Array.Empty<string>(), false, false, false, new[] { "A.dll" }, "not ready");
        Assert.Equal(LadderAction.NotPlugin, decision.Action);
        Assert.True(decision.GuardMissing);
        Assert.Contains("loader guard is missing", decision.Message);
    }

    [Fact]
    public void Ladder_Stays_Bounded_Within_A_Not_Plugin_Episode()
    {
        var decision = QuarantineLadder.Decide(Array.Empty<string>(), false, true, true, new[] { "A.dll" }, "not ready");
        Assert.Equal(LadderAction.NotPlugin, decision.Action);
    }

    [Fact]
    public void Relaunch_Bound_Stays_Below_The_Restart_Cap()
    {
        Assert.Equal(2, RelaunchBudget.EffectiveLimit(2, 4));
        Assert.Equal(1, RelaunchBudget.EffectiveLimit(5, 2));
        Assert.Equal(0, RelaunchBudget.EffectiveLimit(2, 1));
        Assert.Equal(0, RelaunchBudget.EffectiveLimit(2, 0));
        Assert.Equal(3, RelaunchBudget.EffectiveLimit(3, -1));
        Assert.Equal(0, RelaunchBudget.EffectiveLimit(-4, -1));
    }

    [Fact]
    public void Relaunch_Budget_Is_A_Sliding_Window()
    {
        var budget = new RelaunchBudget();
        var t0 = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var window = TimeSpan.FromMinutes(30);
        Assert.True(budget.TryConsume(t0, 2, window));
        Assert.True(budget.TryConsume(t0.AddMinutes(1), 2, window));
        Assert.False(budget.TryConsume(t0.AddMinutes(29), 2, window));
        Assert.True(budget.TryConsume(t0.AddMinutes(30), 2, window));
        Assert.Equal(3, budget.Total);
    }

    internal static LoaderGuardMarker Marker(string line)
    {
        Assert.True(LoaderGuardMarkers.TryParse(line, out var marker));
        return marker!;
    }
}
