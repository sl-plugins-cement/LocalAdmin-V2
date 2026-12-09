// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Activation;
using LocalAdmin.V2.IO;
using LocalAdmin.V2.JSON;

namespace LocalAdmin.V2.Core.Health;

internal sealed record ChildHealthOptions
{
    internal bool WatchdogEnabled { get; init; } = true;
    internal bool PrelaunchCheckEnabled { get; init; } = true;
    internal TimeSpan StartupGrace { get; init; } = TimeSpan.FromSeconds(180);
    internal TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(60);
    internal int FailureThreshold { get; init; } = 2;
    internal int MaxRelaunches { get; init; } = 2;
    internal TimeSpan RelaunchWindow { get; init; } = TimeSpan.FromMinutes(30);
    internal TimeSpan AlertRepeat { get; init; } = TimeSpan.FromMinutes(30);
    internal int AlertBurst { get; init; } = 10;
    internal TimeSpan AlertBurstWindow { get; init; } = TimeSpan.FromMinutes(10);

    internal static ChildHealthOptions FromConfig(Config config, int restartsLimit) => new()
    {
        WatchdogEnabled = config.ChildHealthWatchdogEnabled,
        PrelaunchCheckEnabled = config.PrelaunchLoaderCheckEnabled,
        StartupGrace = TimeSpan.FromSeconds(config.ChildHealthStartupGraceSeconds),
        CheckInterval = TimeSpan.FromSeconds(config.ChildHealthCheckIntervalSeconds),
        FailureThreshold = config.ChildHealthFailureThreshold,
        MaxRelaunches = RelaunchBudget.EffectiveLimit(config.ChildHealthMaxRelaunches, restartsLimit),
        RelaunchWindow = TimeSpan.FromMinutes(config.ChildHealthRelaunchWindowMinutes),
        AlertRepeat = TimeSpan.FromMinutes(config.ChildHealthAlertRepeatMinutes)
    };
}

/// <summary>
/// Bounds watchdog relaunches to a sliding window. The bound is always kept below LocalAdmin's
/// crash-restart cap (<c>--restartsLimit</c>), so the watchdog can never be the thing that trips it.
/// </summary>
internal sealed class RelaunchBudget
{
    private readonly List<DateTime> _relaunches = new();

    internal int Total { get; private set; }
    internal DateTime? Last => _relaunches.Count == 0 ? null : _relaunches[^1];

    /// <param name="restartsLimit">LocalAdmin's restart cap; -1 disables the cap.</param>
    internal static int EffectiveLimit(int configured, int restartsLimit)
    {
        configured = Math.Max(0, configured);
        return restartsLimit < 0 ? configured : Math.Min(configured, Math.Max(0, restartsLimit - 1));
    }

    internal int InWindow(DateTime nowUtc, TimeSpan window)
    {
        _relaunches.RemoveAll(t => nowUtc - t >= window);
        return _relaunches.Count;
    }

    internal bool TryConsume(DateTime nowUtc, int limit, TimeSpan window)
    {
        if (InWindow(nowUtc, window) >= limit)
            return false;
        _relaunches.Add(nowUtc);
        Total++;
        return true;
    }

    internal void Refund(DateTime consumedAtUtc)
    {
        if (_relaunches.Remove(consumedAtUtc))
            Total--;
    }
}

/// <summary>What the next child is launched with.</summary>
internal sealed record ChildLaunchPlan(bool ActivationOwned, IReadOnlyList<string> Skip, bool SafeMode)
{
    internal static readonly ChildLaunchPlan Full = new(false, Array.Empty<string>(), false);
}

/// <param name="Relaunch">The watchdog must relaunch the child now.</param>
/// <param name="RelaunchReservedAt">Budget reservation to refund when the relaunch cannot happen.</param>
internal sealed record LaunchFailureOutcome(LadderDecision Decision, bool Relaunch, DateTime? RelaunchReservedAt, string Message);

/// <summary>A FATAL loader fallback on a ready server that a quarantine can undo.</summary>
internal sealed record FatalRecovery(IReadOnlyList<string> Culprits, string Message);

/// <summary>
/// Process-wide health of the game child. It survives LocalAdmin's per-launch session objects, so
/// the quarantine, relaunch budget and alert history span relaunches. Every change is persisted to
/// the health file and may raise one alert. Nothing here throws into its callers.
/// </summary>
internal sealed class ChildHealthMonitor
{
    internal const string NotInMatchReply = "You must join a server to execute this command";
    private const string ReminderKey = "still-unhealthy";

    private readonly object _lock = new();
    private readonly object _writeLock = new();
    private readonly Func<DateTime> _clock;
    private readonly RelaunchBudget _budget = new();
    private readonly Dictionary<string, DateTime> _lastAlertByKey = new(StringComparer.Ordinal);
    private readonly Queue<DateTime> _alertTimes = new();
    private readonly List<(string Text, ConsoleColor Color)> _pendingLogs = new();

    private ChildHealthOptions _options = new();
    private string? _statePath;
    private string? _loadedPath;
    private IAlertHookRunner? _alerts;
    private int _port;
    private string? _lane;

    // Per child.
    private int? _childPid;
    private DateTime? _childStartedAt;
    private ChildLaunchPlan _launch = ChildLaunchPlan.Full;
    private string _readiness = ChildReadinessStates.NotStarted;
    private string? _readinessFailure;
    private DateTime? _readyAt;
    private DateTime? _lastCheckAt;
    private string? _lastCheck;
    private int _udpFailures;
    private string? _steadyFailure;
    private bool _activeSeen;
    private string? _activeVersion;
    private readonly List<string> _fatal = new();
    private readonly List<string> _skipped = new();
    private readonly List<string> _duplicates = new();
    private readonly List<string> _quarantinedSeen = new();
    private bool _safeModeSeen;
    private bool _fatalHandled;
    private readonly LaunchAttribution _attribution = new();
    private DateTime? _notInMatchReplyAt;

    // Spans children (the quarantine is persisted).
    private PrelaunchReport? _prelaunch;
    private DateTime? _prelaunchAt;
    private string? _lastFingerprint;
    private PrelaunchCommandSnapshot? _prelaunchCommand;
    private List<string> _qSkip = new();
    private bool _qSafeMode;
    private bool _qNotPlugin;
    private string? _qReason;
    private DateTime? _qSince;
    private string? _qFingerprint;
    private string? _qPendingRestart;
    private readonly List<QuarantineHistoryEntry> _qHistory = new();
    private bool _holding;
    private string _status = ChildHealthStatuses.Starting;
    private DateTime _statusSince;
    private string _lastAlertedStatus = ChildHealthStatuses.Healthy;
    private DateTime? _lastAlertAt;
    private int _suppressedAlerts;
    private long _writeSequence, _writtenSequence;
    private Task _lastAlert = Task.CompletedTask;

    internal ChildHealthMonitor(Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        _statusSince = _clock();
    }

    internal static ChildHealthMonitor Shared { get; } = new();

    internal ChildHealthOptions Options { get { lock (_lock) return _options; } }
    internal string? StatePath { get { lock (_lock) return _statePath; } }
    internal string Status { get { lock (_lock) return _status; } }
    internal string Readiness { get { lock (_lock) return _readiness; } }
    internal bool Holding { get { lock (_lock) return _holding; } }
    internal bool ActivationOwnsLaunch { get { lock (_lock) return _launch.ActivationOwned; } }
    internal bool QuarantineActive { get { lock (_lock) return QuarantineActiveCore; } }

    /// <summary>When the game last answered a command with "You must join a server" (not in a match).</summary>
    internal DateTime? LastNotInMatchReplyUtc { get { lock (_lock) return _notInMatchReplyAt; } }

    /// <summary>Completes when the alerts raised so far have run (tests and orderly shutdown).</summary>
    internal Task AlertsDrained { get { lock (_lock) return _lastAlert; } }

    private bool QuarantineActiveCore => _qSkip.Count > 0 || _qSafeMode;

    internal void Configure(ChildHealthOptions options, string? statePath, IAlertHookRunner? alerts, int port, string? lane)
    {
        Mutate(() =>
        {
            _options = options;
            _statePath = statePath;
            _alerts = alerts;
            _port = port;
            _lane = string.IsNullOrWhiteSpace(lane) ? null : lane;
            if (statePath != null && !string.Equals(statePath, _loadedPath, StringComparison.Ordinal))
            {
                _loadedPath = statePath;
                RestorePersisted(statePath);
            }
            return null;
        }, suppressTransitionAlert: true);
    }

    // ------------------------------------------------------------------ launch

    internal void ApplyPrelaunch(PrelaunchReport report)
    {
        Mutate(() =>
        {
            Cause? cause = null;
            if (_options.PrelaunchCheckEnabled)
            {
                _prelaunch = report;
                _prelaunchAt = _clock();
                var problems = report.Findings.Where(f => f.Kind != PrelaunchFindingKinds.Truncated).ToList();
                foreach (var finding in problems)
                    Log($"[Health] Prelaunch loader check: {finding.Severity} {finding}", finding.Severity == PrelaunchFinding.Error ? ConsoleColor.Red : ConsoleColor.Yellow);
                if (problems.Count > 0)
                {
                    var key = "prelaunch:" + string.Join("|", problems.Select(f => f.Kind + ":" + f.Path).OrderBy(s => s, StringComparer.Ordinal));
                    cause = new Cause("prelaunch-findings", $"prelaunch loader check: {Summarize(problems.Select(f => f.ToString()))}", key);
                }
            }

            if (report.Fingerprint != null)
            {
                _lastFingerprint = report.Fingerprint;
                if (QuarantineActiveCore || _qNotPlugin)
                {
                    if (_qFingerprint == null)
                        _qFingerprint = report.Fingerprint;
                    else if (!string.Equals(_qFingerprint, report.Fingerprint, StringComparison.Ordinal))
                        cause = ClearQuarantineCore("the LabAPI plugin or dependency files changed") ?? cause;
                }
            }
            return cause;
        });
    }

    internal void RecordPrelaunchCommand(string command, HookProcessOutcome outcome)
    {
        Mutate(() =>
        {
            _prelaunchCommand = new PrelaunchCommandSnapshot
            {
                Command = command,
                RanAt = ActivationRecordStore.FormatTimestamp(_clock()),
                Ok = outcome.Ok,
                ExitCode = outcome.ExitCode,
                TimedOut = outcome.TimedOut,
                ElapsedMs = (long)outcome.Elapsed.TotalMilliseconds,
                Error = outcome.Error
            };
            return outcome.Ok
                ? null
                : new Cause("prelaunch-command-failed", $"prelaunch command {command} failed: {outcome.Error}", "prelaunch-command:" + outcome.Error);
        });
    }

    /// <summary>
    /// Decides how the next child launches. A launch that belongs to a managed activation clears
    /// any quarantine and never gets loader guard variables; scpsl-ops rollback owns that path.
    /// </summary>
    internal ChildLaunchPlan PlanLaunch(bool activationOwned)
    {
        var plan = ChildLaunchPlan.Full;
        Mutate(() =>
        {
            if (activationOwned)
            {
                plan = new ChildLaunchPlan(true, Array.Empty<string>(), false);
                return ClearQuarantineCore("a managed activation started");
            }

            if (_options.WatchdogEnabled && QuarantineActiveCore)
            {
                plan = new ChildLaunchPlan(false, _qSkip.ToList(), _qSafeMode);
                Log(_qSafeMode
                        ? $"[Health] Launching in SAFE MODE (no plugins, no dependencies): {_qReason}"
                        : $"[Health] Launching with quarantined plugins {string.Join(", ", _qSkip)}: {_qReason}",
                    ConsoleColor.Yellow);
            }
            return null;
        });
        return plan;
    }

    internal void BeginChild(int? pid, ChildLaunchPlan plan)
    {
        Mutate(() =>
        {
            _childPid = pid;
            _childStartedAt = _clock();
            _launch = plan;
            _readiness = !_options.WatchdogEnabled ? ChildReadinessStates.NotStarted
                : plan.ActivationOwned ? ChildReadinessStates.Activation
                : ChildReadinessStates.Pending;
            _readinessFailure = null;
            _readyAt = null;
            _lastCheckAt = null;
            _lastCheck = null;
            _udpFailures = 0;
            _steadyFailure = null;
            _activeSeen = false;
            _activeVersion = null;
            _fatal.Clear();
            _skipped.Clear();
            _duplicates.Clear();
            _quarantinedSeen.Clear();
            _safeModeSeen = false;
            _fatalHandled = false;
            _attribution.Reset();
            _notInMatchReplyAt = null;
            _qPendingRestart = null;
            return null;
        }, suppressTransitionAlert: true);
    }

    // ------------------------------------------------------------------ console

    /// <summary>Feeds one game console or stdout line. Cheap for ordinary lines.</summary>
    internal void ObserveConsoleLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return;

        try
        {
            if (line.Contains(NotInMatchReply, StringComparison.Ordinal))
            {
                lock (_lock)
                    _notInMatchReplyAt = _clock();
                return;
            }

            if (LoaderGuardMarkers.TryParse(line, out var marker))
            {
                ObserveMarker(marker!);
                return;
            }

            if (line.Contains("[LOADER]", StringComparison.Ordinal))
            {
                lock (_lock)
                    _attribution.ObserveLine(line);
            }
        }
        catch
        {
            // Health tracking must never break console output.
        }
    }

    internal void ObserveMarker(LoaderGuardMarker marker)
    {
        Mutate(() =>
        {
            _attribution.ObserveMarker(marker);
            switch (marker.Kind)
            {
                case LoaderGuardMarkerKind.Active:
                    if (_activeSeen)
                        return null;
                    _activeSeen = true;
                    _activeVersion = marker.Detail.Length == 0 ? null : marker.Detail;
                    Log($"[Health] Loader guard active ({_activeVersion ?? "unknown version"}).", ConsoleColor.DarkGreen);
                    return null;

                case LoaderGuardMarkerKind.Fatal:
                    if (!AddOnce(_fatal, marker.Detail))
                        return null;
                    Log($"[Health] DEGRADED: plugin loading aborted; the server runs without (some) plugins: {marker.Detail}", ConsoleColor.Red);
                    return new Cause("loader-guard-fatal", "running without plugins: " + marker.Detail, "fatal:" + marker.Detail);

                case LoaderGuardMarkerKind.SkippedDirectory:
                    if (!AddOnce(_skipped, marker.Detail))
                        return null;
                    Log($"[Health] WARNING: the loader skipped an unreadable directory: {marker.Detail}", ConsoleColor.Yellow);
                    return new Cause("loader-guard-skipped-dir", "loader skipped an unreadable directory: " + marker.Detail, "skipped:" + marker.Detail);

                case LoaderGuardMarkerKind.Duplicate:
                    if (!AddOnce(_duplicates, marker.Detail))
                        return null;
                    Log($"[Health] WARNING: the loader skipped a duplicate plugin assembly: {marker.Detail}", ConsoleColor.Yellow);
                    return new Cause("loader-guard-duplicate", "loader skipped a duplicate plugin assembly: " + marker.Detail, "duplicate:" + marker.Detail);

                case LoaderGuardMarkerKind.PluginFailed:
                    Log($"[Health] WARNING: plugin {marker.FileName} failed ({marker.Stage ?? "unknown stage"}) and is not running: {marker.Detail}", ConsoleColor.Yellow);
                    return new Cause("loader-guard-plugin-failed", "plugin failed and is not running: " + marker.Detail, "plugin-failed:" + marker.FileName);

                case LoaderGuardMarkerKind.Quarantined:
                    AddOnce(_quarantinedSeen, marker.FileName!);
                    return null;

                case LoaderGuardMarkerKind.SafeMode:
                    _safeModeSeen = true;
                    return null;

                default:
                    return null;
            }
        });
    }

    // ------------------------------------------------------------------ readiness

    internal void MarkReady(string detail) => Mutate(() =>
    {
        var now = _clock();
        _readiness = ChildReadinessStates.Ready;
        _readinessFailure = null;
        _readyAt ??= now;
        _lastCheckAt = now;
        _lastCheck = detail;
        _udpFailures = 0;
        _steadyFailure = null;
        _holding = false;
        // A ready launch ends a "not a plugin problem" episode; the next failure climbs the ladder again.
        _qNotPlugin = false;
        Log("[Health] Game child is ready: " + detail, ConsoleColor.DarkGreen);
        return null;
    });

    /// <summary>
    /// A non-activation launch did not become ready (readiness deadline, or the child died or lost
    /// its heartbeat first). Climbs the escalation ladder and returns what to do, or null when the
    /// watchdog does not own this launch or already decided for it.
    /// </summary>
    /// <param name="childExited">The child is gone and LocalAdmin's crash handling relaunches it, so
    /// the decision only shapes that next launch and never spends the relaunch budget.</param>
    /// <param name="childPid">The child the caller saw fail. A report about any other child (a
    /// stale session's handler outliving its restart) is ignored.</param>
    internal LaunchFailureOutcome? OnLaunchFailed(string failure, bool childExited, int? childPid = null)
    {
        LaunchFailureOutcome? outcome = null;
        Mutate(() =>
        {
            if (!_options.WatchdogEnabled || _launch.ActivationOwned ||
                _readiness is ChildReadinessStates.Ready or ChildReadinessStates.Failed or ChildReadinessStates.NotStarted)
                return null;
            if (childPid != null && _childPid != null && childPid != _childPid)
                return null;

            var now = _clock();
            _readiness = ChildReadinessStates.Failed;
            _readinessFailure = failure;

            // Decide on what the failed launch actually ran with; a quarantine recorded since
            // (for example a FATAL recovery waiting for its restart) is kept on top.
            var decision = QuarantineLadder.Decide(_launch.Skip, _launch.SafeMode, _qNotPlugin, _activeSeen,
                _attribution.Implicated, failure, _attribution.Describe());
            var keep = _qSkip.Concat(_launch.Skip).ToList();

            var relaunch = false;
            DateTime? reserved = null;
            var message = decision.Message;
            string eventName;
            switch (decision.Action)
            {
                case LadderAction.Quarantine:
                    SetQuarantine(keep.Concat(decision.Skip).ToList(), false, decision.Message, "quarantine");
                    relaunch = !childExited;
                    eventName = "ladder-quarantine";
                    break;
                case LadderAction.SafeMode:
                    SetQuarantine(keep, true, decision.Message, "safe-mode");
                    relaunch = !childExited;
                    eventName = "ladder-safe-mode";
                    break;
                default:
                    if (_qSafeMode)
                        SetQuarantine(_qSkip, false, _qReason ?? decision.Message, "leave-safe-mode");
                    _qNotPlugin = true;
                    AddHistory("not-plugin", decision.Message);
                    eventName = decision.GuardMissing ? "loader-guard-missing" : "ladder-not-plugin";
                    if (!childExited)
                    {
                        if (_budget.TryConsume(now, _options.MaxRelaunches, _options.RelaunchWindow))
                        {
                            reserved = now;
                            relaunch = true;
                            _holding = false;
                            message += $"; relaunching ({_budget.InWindow(now, _options.RelaunchWindow)}/{_options.MaxRelaunches} in {_options.RelaunchWindow.TotalMinutes:0} min)";
                        }
                        else
                        {
                            _holding = true;
                            _lastAlertByKey[ReminderKey] = now;
                            message += $"; relaunch bound ({_options.MaxRelaunches} per {_options.RelaunchWindow.TotalMinutes:0} min) spent, keeping the game as it is and alerting only";
                        }
                    }
                    break;
            }

            if (childExited)
                message += "; LocalAdmin's crash handling relaunches the game";
            Log("[Health] LAUNCH NOT READY: " + message, ConsoleColor.Red);
            outcome = new LaunchFailureOutcome(decision, relaunch, reserved, message);
            return new Cause(eventName, message, null, Always: true);
        });
        return outcome;
    }

    /// <summary>
    /// After a FATAL loader fallback on a ready server, quarantines the plugins the launch blames
    /// so a relaunch brings the others back. Returns null when there is nothing to do (no FATAL,
    /// already handled, or not attributable: the server then stays degraded, which already alerted).
    /// </summary>
    internal FatalRecovery? TakeFatalRecovery()
    {
        FatalRecovery? recovery = null;
        Mutate(() =>
        {
            if (_fatal.Count == 0 || _fatalHandled || _launch.ActivationOwned || !_options.WatchdogEnabled ||
                _readiness != ChildReadinessStates.Ready)
                return null;
            _fatalHandled = true;

            var culprits = _attribution.Implicated.Where(n => !LaunchAttribution.Contains(_qSkip, n)).ToList();
            if (culprits.Count == 0)
            {
                Log("[Health] The FATAL loader fallback cannot be attributed to a plugin; staying degraded.", ConsoleColor.Yellow);
                return null;
            }

            var message = $"loader fell back after FATAL ({_fatal[0]}); quarantining {string.Join(", ", culprits)} so a relaunch brings the other plugins back";
            SetQuarantine(_qSkip.Concat(culprits).ToList(), false, message, "fatal-quarantine");
            recovery = new FatalRecovery(culprits, message);
            Log("[Health] " + message, ConsoleColor.Yellow);
            return null; // The watchdog alerts once it knows when the relaunch happens.
        });
        return recovery;
    }

    internal void NoteFatalRecoveryScheduled(FatalRecovery recovery, string when)
    {
        Mutate(() =>
        {
            _qPendingRestart = when;
            return new Cause("fatal-recovery", $"{recovery.Message}; relaunch {when}", null, Always: true);
        });
    }

    // ------------------------------------------------------------------ steady state

    /// <summary>
    /// Records a steady-state UDP check. Returns the consecutive failure count. A bound port alone
    /// never makes a child ready: a launch that failed readiness, or one a managed activation
    /// verified, becomes ready only through <see cref="MarkReady"/> after a full readiness probe.
    /// </summary>
    internal int RecordSteadyCheck(bool? udpBound, string detail)
    {
        var failures = 0;
        Mutate(() =>
        {
            _lastCheckAt = _clock();
            _lastCheck = detail;
            if (udpBound == true)
            {
                _udpFailures = 0;
                _steadyFailure = null;
                // A ready child that got its port back has recovered; a child that never became
                // ready keeps holding until a full probe confirms it.
                if (_readiness == ChildReadinessStates.Ready)
                    _holding = false;
            }
            else if (udpBound == false)
            {
                _udpFailures++;
            }
            failures = _udpFailures;
            return null;
        });
        return failures;
    }

    /// <summary>
    /// A ready child stopped serving. Returns the budget reservation when the watchdog may
    /// relaunch, or null when the bound is spent and it must hold.
    /// </summary>
    internal DateTime? ReportSteadyUnhealthy(string reason)
    {
        DateTime? reserved = null;
        Mutate(() =>
        {
            var now = _clock();
            _steadyFailure = reason;
            var max = _options.MaxRelaunches;
            if (_budget.TryConsume(now, max, _options.RelaunchWindow))
            {
                reserved = now;
                _holding = false;
                var n = _budget.InWindow(now, _options.RelaunchWindow);
                var message = $"{reason}; relaunching the game child ({n}/{max} in {_options.RelaunchWindow.TotalMinutes:0} min)";
                Log("[Health] UNHEALTHY: " + message, ConsoleColor.Red);
                return new Cause("unhealthy-relaunch", message, null, Always: true);
            }

            var wasHolding = _holding;
            _holding = true;
            if (!wasHolding)
                _lastAlertByKey[ReminderKey] = now;
            var holdMessage = $"{reason}; relaunch bound ({max} per {_options.RelaunchWindow.TotalMinutes:0} min) spent, holding and alerting only";
            if (!wasHolding)
                Log("[Health] UNHEALTHY: " + holdMessage, ConsoleColor.Red);
            return wasHolding ? null : new Cause("unhealthy-holding", holdMessage, "holding", Always: true);
        });
        return reserved;
    }

    internal void RefundRelaunch(DateTime reservedAtUtc)
    {
        lock (_lock)
            _budget.Refund(reservedAtUtc);
    }

    /// <summary>While holding, re-sends the unhealthy alert at the configured low rate.</summary>
    internal void RemindIfHolding()
    {
        Mutate(() => _holding && _status == ChildHealthStatuses.Unhealthy
            ? new Cause("still-unhealthy", "still unhealthy; the watchdog relaunch bound is spent: " + FirstReason(), ReminderKey)
            : null);
    }

    // ------------------------------------------------------------------ operator

    /// <summary>Clears quarantine and safe mode; the next launch tries the full plugin set.</summary>
    internal bool ClearQuarantine(string why)
    {
        var cleared = false;
        Mutate(() =>
        {
            var cause = ClearQuarantineCore(why);
            cleared = cause != null;
            return cause;
        });
        return cleared;
    }

    internal ChildHealthSnapshot Snapshot()
    {
        lock (_lock)
            return BuildSnapshot();
    }

    internal static string Serialize(ChildHealthSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, OpsJsonContext.Default.ChildHealthSnapshot);

    internal static string Serialize(ChildHealthAlertEvent alert) =>
        JsonSerializer.Serialize(alert, OpsJsonContext.Default.ChildHealthAlertEvent);

    // ------------------------------------------------------------------ internals

    private sealed record Cause(string Event, string Message, string? DedupeKey, bool Always = false);

    private void SetQuarantine(List<string> skip, bool safeMode, string reason, string action)
    {
        _qSkip = skip.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _qSafeMode = safeMode;
        _qReason = reason;
        _qSince ??= _clock();
        _qFingerprint ??= _lastFingerprint;
        AddHistory(action, reason);
    }

    private Cause? ClearQuarantineCore(string why)
    {
        if (!QuarantineActiveCore && !_qNotPlugin)
            return null;

        var was = _qSafeMode ? "safe mode" : _qSkip.Count > 0 ? "quarantine of " + string.Join(", ", _qSkip) : "bounded relaunch episode";
        _qSkip = new List<string>();
        _qSafeMode = false;
        _qNotPlugin = false;
        _qReason = null;
        _qSince = null;
        _qFingerprint = null;
        _qPendingRestart = null;
        AddHistory("cleared", why);
        Log($"[Health] Cleared {was}: {why}. The next launch tries the full plugin set.", ConsoleColor.Cyan);
        return new Cause("quarantine-cleared", $"cleared {was}: {why}; the next launch tries the full plugin set", null, Always: true);
    }

    private void AddHistory(string action, string detail)
    {
        _qHistory.Add(new QuarantineHistoryEntry
        {
            At = ActivationRecordStore.FormatTimestamp(_clock()),
            Action = action,
            Detail = LoaderGuardMarkers.Bound(detail)
        });
        while (_qHistory.Count > 20)
            _qHistory.RemoveAt(0);
    }

    private void RestorePersisted(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            var file = JsonSerializer.Deserialize(File.ReadAllText(path), OpsJsonContext.Default.PersistedHealthFile);
            var q = file?.Quarantine;
            if (q == null)
                return;
            _qSkip = (q.Skip ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            _qSafeMode = q.SafeMode;
            _qNotPlugin = q.NotPluginProblem;
            _qReason = q.Reason;
            _qSince = ParseTimestamp(q.Since);
            _qFingerprint = q.Fingerprint;
            _qHistory.Clear();
            _qHistory.AddRange(q.History ?? new List<QuarantineHistoryEntry>());
            if (QuarantineActiveCore)
                Log($"[Health] Restored {(_qSafeMode ? "safe mode" : "quarantine of " + string.Join(", ", _qSkip))} from {path}: {_qReason}", ConsoleColor.Yellow);
        }
        catch (Exception ex)
        {
            Log($"[Health] Could not read {path}; starting without a quarantine: {ex.Message}", ConsoleColor.Yellow);
        }
    }

    private static DateTime? ParseTimestamp(string? value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private void Log(string text, ConsoleColor color) => _pendingLogs.Add((text, color));

    private void Mutate(Func<Cause?> change, bool suppressTransitionAlert = false)
    {
        ChildHealthSnapshot snapshot;
        ChildHealthAlertEvent? alert;
        IAlertHookRunner? runner;
        string? path;
        long sequence;
        List<(string Text, ConsoleColor Color)> logs;
        lock (_lock)
        {
            var cause = change();
            var previous = _status;
            var (status, _) = Evaluate();
            var now = _clock();
            if (status != previous)
            {
                _status = status;
                _statusSince = now;
            }

            alert = DecideAlert(previous, status, cause, now, suppressTransitionAlert);
            snapshot = BuildSnapshot();
            runner = _alerts;
            path = _statePath;
            sequence = ++_writeSequence;

            if (alert != null)
            {
                alert = alert with { Health = snapshot };
                if (runner == null)
                {
                    Log($"[Health] {alert.Event}: {alert.Message} (no alert command configured)", ConsoleColor.DarkGray);
                    alert = null;
                }
                else if (!AdmitAlert(now))
                {
                    _suppressedAlerts++;
                    Log($"[Health] Alert '{alert.Event}' suppressed by the alert rate limit.", ConsoleColor.Yellow);
                    alert = null;
                }
                else
                {
                    alert = alert with { SuppressedSinceLast = _suppressedAlerts };
                    _suppressedAlerts = 0;
                    _lastAlertAt = now;
                    snapshot = snapshot with { LastAlertAt = ActivationRecordStore.FormatTimestamp(now) };
                    alert = alert with { Health = snapshot };
                }
            }

            logs = _pendingLogs.ToList();
            _pendingLogs.Clear();
        }

        foreach (var (text, color) in logs)
        {
            try { ConsoleUtil.WriteLine(text, color); }
            catch { /* logging must not break health tracking */ }
        }

        Persist(path, snapshot, sequence);
        if (alert != null && runner != null)
            Dispatch(runner, alert);
    }

    private ChildHealthAlertEvent? DecideAlert(string previous, string status, Cause? cause, DateTime now, bool suppressTransition)
    {
        // Repeats of the same finding (every launch re-reports it) alert at the low repeat rate.
        if (cause is { DedupeKey: not null, Always: false })
        {
            if (_lastAlertByKey.TryGetValue(cause.DedupeKey, out var last) && now - last < _options.AlertRepeat)
                cause = null;
            else
                _lastAlertByKey[cause.DedupeKey] = now;
        }

        string? eventName = null, message = null;
        if (cause != null)
        {
            eventName = cause.Event;
            message = cause.Message;
        }
        else if (!suppressTransition && status != previous)
        {
            if (ChildHealthStatuses.IsProblem(status))
            {
                eventName = "status-changed";
                message = FirstReason();
            }
            else if (status == ChildHealthStatuses.Healthy && ChildHealthStatuses.IsProblem(_lastAlertedStatus))
            {
                eventName = "recovered";
                message = "the game child is healthy again";
            }
        }

        if (eventName == null)
            return null;

        _lastAlertedStatus = status;
        return new ChildHealthAlertEvent
        {
            Event = eventName,
            Message = message ?? string.Empty,
            PreviousStatus = previous,
            Status = status,
            Host = Environment.MachineName,
            OccurredAt = ActivationRecordStore.FormatTimestamp(now),
            Health = null!
        };
    }

    private bool AdmitAlert(DateTime now)
    {
        while (_alertTimes.Count > 0 && now - _alertTimes.Peek() >= _options.AlertBurstWindow)
            _alertTimes.Dequeue();
        if (_alertTimes.Count >= _options.AlertBurst)
            return false;
        _alertTimes.Enqueue(now);
        return true;
    }

    private void Dispatch(IAlertHookRunner runner, ChildHealthAlertEvent alert)
    {
        string json;
        try
        {
            json = Serialize(alert);
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"[Health] Could not serialize the alert: {ex.Message}", ConsoleColor.Yellow);
            return;
        }

        lock (_lock)
        {
            // Alerts run one at a time, in order, off the caller's thread.
            var previous = _lastAlert;
            _lastAlert = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); }
                catch { /* an earlier alert's failure is already logged */ }

                try
                {
                    var outcome = await runner.RunAsync(json).ConfigureAwait(false);
                    ConsoleUtil.WriteLine(outcome.Ok
                            ? $"[Health] Alert '{alert.Event}' delivered to the alert command."
                            : $"[Health] Alert command failed for '{alert.Event}': {outcome.Error}",
                        outcome.Ok ? ConsoleColor.DarkGray : ConsoleColor.Yellow);
                }
                catch (Exception ex)
                {
                    ConsoleUtil.WriteLine($"[Health] Alert command failed for '{alert.Event}': {ex.Message}", ConsoleColor.Yellow);
                }
            });
        }
    }

    private void Persist(string? path, ChildHealthSnapshot snapshot, long sequence)
    {
        if (string.IsNullOrEmpty(path))
            return;

        lock (_writeLock)
        {
            if (sequence <= _writtenSequence)
                return;
            _writtenSequence = sequence;
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                var temp = path + ".tmp";
                File.WriteAllText(temp, Serialize(snapshot) + "\n", new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                ConsoleUtil.WriteLine($"[Health] Could not write {path}: {ex.Message}", ConsoleColor.Yellow);
            }
        }
    }

    /// <summary>Overall status and reasons, most severe first. Unhealthy > degraded > warning > starting > healthy.</summary>
    private (string Status, List<string> Reasons) Evaluate()
    {
        var unhealthy = new List<string>();
        if (_readiness == ChildReadinessStates.Failed && _readinessFailure != null)
            unhealthy.Add(_readinessFailure);
        if (_steadyFailure != null)
            unhealthy.Add(_steadyFailure);
        if (_holding && unhealthy.Count > 0)
            unhealthy.Add("watchdog relaunch bound spent; holding");

        var degraded = new List<string>();
        // _qReason is null once the quarantine is cleared while this launch still runs under it.
        const string clearedNote = "cleared; the next launch tries the full plugin set";
        if (_launch.SafeMode)
            degraded.Add($"safe mode: running without plugins ({_qReason ?? clearedNote})");
        else if (_launch.Skip.Count > 0)
            degraded.Add($"quarantined plugins: {string.Join(", ", _launch.Skip)} ({_qReason ?? clearedNote})");
        if (QuarantineActiveCore && !_launch.SafeMode && _launch.Skip.Count == 0 && !_launch.ActivationOwned)
        {
            degraded.Add(_qSafeMode
                ? "safe mode applies from the next launch: " + _qReason
                : $"quarantine of {string.Join(", ", _qSkip)} applies from the next launch{(_qPendingRestart != null ? " (" + _qPendingRestart + ")" : string.Empty)}: {_qReason}");
        }
        degraded.AddRange(_fatal.Select(f => "running without plugins: " + f));

        var warnings = new List<string>();
        warnings.AddRange(_attribution.Failed
            .Where(f => !LaunchAttribution.Contains(_launch.Skip, f))
            .Select(f => "plugin failed and is not running: " + f));
        warnings.AddRange(_skipped.Select(s => "loader skipped an unreadable directory: " + s));
        warnings.AddRange(_duplicates.Select(d => "loader skipped a duplicate plugin assembly: " + d));
        if (_prelaunchCommand is { Ok: false } failedCommand)
            warnings.Add($"prelaunch command failed: {failedCommand.Error}");
        if (_prelaunch != null)
        {
            warnings.AddRange(_prelaunch.Findings
                .Where(f => f.Kind != PrelaunchFindingKinds.Truncated)
                .Select(f => "prelaunch: " + f));
        }

        var reasons = unhealthy.Concat(degraded).Concat(warnings).ToList();
        if (!_options.WatchdogEnabled && reasons.Count == 0)
            return (ChildHealthStatuses.Disabled, reasons);
        if (unhealthy.Count > 0)
            return (ChildHealthStatuses.Unhealthy, reasons);
        if (degraded.Count > 0)
            return (ChildHealthStatuses.Degraded, reasons);
        if (warnings.Count > 0)
            return (ChildHealthStatuses.Warning, reasons);
        if (_options.WatchdogEnabled && _readiness != ChildReadinessStates.Ready)
        {
            reasons.Add(_readiness == ChildReadinessStates.Activation
                ? "managed activation owns this launch"
                : "waiting for readiness");
            return (ChildHealthStatuses.Starting, reasons);
        }
        return (ChildHealthStatuses.Healthy, reasons);
    }

    private string FirstReason()
    {
        var (_, reasons) = Evaluate();
        return reasons.Count > 0 ? reasons[0] : _status;
    }

    private ChildHealthSnapshot BuildSnapshot()
    {
        var now = _clock();
        var (_, reasons) = Evaluate();
        return new ChildHealthSnapshot
        {
            Status = _status,
            Reasons = reasons,
            StatusSince = ActivationRecordStore.FormatTimestamp(_statusSince),
            UpdatedAt = ActivationRecordStore.FormatTimestamp(now),
            Port = _port,
            Lane = _lane,
            WatchdogEnabled = _options.WatchdogEnabled,
            ChildPid = _childPid,
            ChildStartedAt = Format(_childStartedAt),
            Readiness = _readiness,
            ReadyAt = Format(_readyAt),
            LastCheckAt = Format(_lastCheckAt),
            LastCheck = _lastCheck,
            UdpConsecutiveFailures = _udpFailures,
            LoaderGuard = new LoaderGuardSnapshot
            {
                ActiveSeen = _activeSeen,
                ActiveVersion = _activeVersion,
                Fatal = _fatal.ToList(),
                SkippedDirs = _skipped.ToList(),
                Duplicates = _duplicates.ToList(),
                PluginFailed = _attribution.Failed.ToList(),
                Enabling = _attribution.OutstandingEnabling,
                QuarantinedSeen = _quarantinedSeen.ToList(),
                SafeModeSeen = _safeModeSeen
            },
            Prelaunch = _prelaunch == null ? null : new PrelaunchSnapshot
            {
                CheckedAt = Format(_prelaunchAt) ?? string.Empty,
                Complete = _prelaunch.Complete,
                ElapsedMs = (long)_prelaunch.Elapsed.TotalMilliseconds,
                Roots = _prelaunch.Roots.ToList(),
                Findings = _prelaunch.Findings.Select(f => new PrelaunchFindingSnapshot
                {
                    Severity = f.Severity,
                    Kind = f.Kind,
                    Path = f.Path,
                    Detail = f.Detail
                }).ToList()
            },
            PrelaunchCommand = _prelaunchCommand,
            Quarantine = new QuarantineSnapshot
            {
                Active = QuarantineActiveCore,
                Skip = _qSkip.ToList(),
                SafeMode = _qSafeMode,
                Reason = _qReason,
                Since = Format(_qSince),
                Fingerprint = _qFingerprint,
                NotPluginProblem = _qNotPlugin,
                PendingRestart = _qPendingRestart,
                History = _qHistory.ToList()
            },
            Launch = new LaunchSnapshot
            {
                ActivationOwned = _launch.ActivationOwned,
                Skip = _launch.Skip.ToList(),
                SafeMode = _launch.SafeMode
            },
            Watchdog = new WatchdogSnapshot
            {
                RelaunchesInWindow = _budget.InWindow(now, _options.RelaunchWindow),
                MaxRelaunches = _options.MaxRelaunches,
                WindowMinutes = (int)_options.RelaunchWindow.TotalMinutes,
                TotalRelaunches = _budget.Total,
                LastRelaunchAt = Format(_budget.Last),
                Holding = _holding
            },
            LastAlertAt = Format(_lastAlertAt)
        };
    }

    private static string? Format(DateTime? value) =>
        value.HasValue ? ActivationRecordStore.FormatTimestamp(value.Value) : null;

    private static bool AddOnce(List<string> list, string item)
    {
        if (list.Contains(item, StringComparer.Ordinal))
            return false;
        if (list.Count < 50)
            list.Add(item);
        return true;
    }

    private static string Summarize(IEnumerable<string> items)
    {
        var list = items.ToList();
        var shown = string.Join("; ", list.Take(3));
        return list.Count > 3 ? $"{shown}; and {list.Count - 3} more" : shown;
    }
}
