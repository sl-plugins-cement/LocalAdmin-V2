// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LocalAdmin.V2.Core.Health;

/// <summary>
/// Works out which plugins one launch implicates, from the loader guard markers and LabAPI's own
/// loader lines: <c>PLUGIN-FAILED</c>, LabAPI's <c>Couldn't load the plugin inside '&lt;path&gt;'</c>
/// and <c>Couldn't enable the plugin</c> (attributed to the plugin the guard announced with
/// <c>ENABLING</c>), and, for a hang or crash, the last <c>ENABLING</c> plugin that never reported
/// success or failure.
/// </summary>
internal sealed partial class LaunchAttribution
{
    [GeneratedRegex(@"Couldn't load the plugin inside '([^']+)'", RegexOptions.CultureInvariant)]
    private static partial Regex CouldNotLoadRegex();

    private readonly List<string> _failed = new();
    private string? _enabling;

    /// <summary>Plugins that reported a load, instantiate or enable failure.</summary>
    internal IReadOnlyList<string> Failed => _failed;

    /// <summary>The plugin announced with ENABLING that has not finished enabling.</summary>
    internal string? OutstandingEnabling => _enabling;

    /// <summary>Everything this launch implicates: the failures plus an unfinished enable.</summary>
    internal IReadOnlyList<string> Implicated =>
        _enabling == null || Contains(_failed, _enabling) ? _failed.ToList() : _failed.Append(_enabling).ToList();

    /// <summary>Says why each implicated plugin is blamed, for logs and alerts; empty when none is.</summary>
    internal string Describe()
    {
        var parts = new List<string>(2);
        if (_failed.Count > 0)
            parts.Add($"{string.Join(", ", _failed)} failed to load or enable");
        if (_enabling != null && !Contains(_failed, _enabling))
            parts.Add($"{_enabling} started enabling and never finished");
        return string.Join("; ", parts);
    }

    internal void Reset()
    {
        _failed.Clear();
        _enabling = null;
    }

    internal void ObserveMarker(LoaderGuardMarker marker)
    {
        switch (marker.Kind)
        {
            case LoaderGuardMarkerKind.Enabling:
                _enabling = marker.FileName;
                break;
            case LoaderGuardMarkerKind.PluginFailed when marker.FileName != null:
                AddFailed(marker.FileName);
                if (_enabling != null && string.Equals(_enabling, marker.FileName, StringComparison.OrdinalIgnoreCase))
                    _enabling = null;
                break;
        }
    }

    /// <summary>Feeds a game line that is not a loader guard marker.</summary>
    internal void ObserveLine(string line)
    {
        if (!line.Contains("[LOADER]", StringComparison.Ordinal))
            return;

        var load = CouldNotLoadRegex().Match(line);
        if (load.Success)
        {
            AddFailed(LoaderGuardMarkers.FileNameOf(load.Groups[1].Value));
            return;
        }

        if (line.Contains("Couldn't enable the plugin", StringComparison.Ordinal))
        {
            if (_enabling != null)
                AddFailed(_enabling);
            _enabling = null;
            return;
        }

        if (line.Contains("Successfully enabled", StringComparison.Ordinal))
            _enabling = null;
    }

    private void AddFailed(string fileName)
    {
        if (fileName.Length > 0 && !Contains(_failed, fileName) && _failed.Count < 50)
            _failed.Add(fileName);
    }

    internal static bool Contains(IEnumerable<string> names, string name) =>
        names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
}

internal enum LadderAction : byte
{
    /// <summary>(a) Relaunch with the implicated plugins skipped.</summary>
    Quarantine,

    /// <summary>(b) Relaunch with no plugins and no dependencies (vanilla).</summary>
    SafeMode,

    /// <summary>(c) Not a plugin problem, or the guard cannot act: bounded relaunch, then hold.</summary>
    NotPlugin
}

internal sealed record LadderDecision(
    LadderAction Action,
    IReadOnlyList<string> Skip,
    bool SafeMode,
    bool GuardMissing,
    string Message);

/// <summary>
/// The escalation ladder for a launch that did not become ready. The decision is passed to the
/// next child through environment variables the patched loader reads, so nothing on disk changes.
/// </summary>
internal static class QuarantineLadder
{
    internal const string SkipVariable = "SL_LOADERGUARD_SKIP";
    internal const string SafeModeVariable = "SL_LOADERGUARD_SAFE_MODE";

    /// <param name="currentSkip">Plugins the failed launch already ran without.</param>
    /// <param name="currentSafeMode">The failed launch ran in safe mode.</param>
    /// <param name="notPluginEpisode">An earlier step already found that vanilla fails too.</param>
    /// <param name="guardActive">The failed launch showed <c>[LoaderGuard] ACTIVE</c>.</param>
    /// <param name="implicated">Plugins the failed launch implicates.</param>
    /// <param name="evidence">Why they are implicated (<see cref="LaunchAttribution.Describe"/>).</param>
    internal static LadderDecision Decide(
        IReadOnlyList<string> currentSkip,
        bool currentSafeMode,
        bool notPluginEpisode,
        bool guardActive,
        IReadOnlyList<string> implicated,
        string failure,
        string? evidence = null)
    {
        if (notPluginEpisode)
            return new(LadderAction.NotPlugin, currentSkip, false, false,
                $"{failure}; an earlier launch already showed this is not a plugin problem, so the bounded relaunch policy applies");

        if (currentSafeMode)
            return new(LadderAction.NotPlugin, currentSkip, false, false,
                $"{failure}; the game also failed in safe mode (vanilla), so this is not a plugin problem: leaving safe mode and applying the bounded relaunch policy");

        if (!guardActive)
            return new(LadderAction.NotPlugin, currentSkip, false, true,
                $"{failure}; the loader guard is missing (no [LoaderGuard] ACTIVE marker from this launch), so plugin quarantine and safe mode cannot take effect: applying the bounded relaunch policy");

        var fresh = implicated.Where(name => !LaunchAttribution.Contains(currentSkip, name)).ToList();
        if (currentSkip.Count == 0 && fresh.Count > 0)
            return new(LadderAction.Quarantine, fresh, false, false,
                $"{failure}; {(string.IsNullOrEmpty(evidence) ? string.Empty : evidence + ", so ")}relaunching with {string.Join(", ", fresh)} quarantined");

        return new(LadderAction.SafeMode, currentSkip, true, false, currentSkip.Count > 0
            ? $"{failure}; still not ready with {string.Join(", ", currentSkip)} quarantined, relaunching in safe mode (no plugins)"
            : $"{failure}; no plugin could be blamed, relaunching in safe mode (no plugins)");
    }

    /// <summary>The value of <see cref="SkipVariable"/> for a skip list.</summary>
    internal static string FormatSkip(IEnumerable<string> skip) => string.Join(";", skip);
}
