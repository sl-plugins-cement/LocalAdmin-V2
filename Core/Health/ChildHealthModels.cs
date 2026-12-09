// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace LocalAdmin.V2.Core.Health;

internal static class ChildHealthStatuses
{
    internal const string Disabled = "disabled";
    internal const string Starting = "starting";
    internal const string Healthy = "healthy";
    internal const string Warning = "warning";
    internal const string Degraded = "degraded";
    internal const string Unhealthy = "unhealthy";

    /// <summary>Statuses that need operator attention; a transition into or out of one alerts.</summary>
    internal static bool IsProblem(string status) => status is Warning or Degraded or Unhealthy;
}

internal static class ChildReadinessStates
{
    internal const string NotStarted = "not-started";
    internal const string Pending = "pending";
    internal const string Activation = "activation";
    internal const string Ready = "ready";
    internal const string Failed = "failed";
}

internal sealed record ChildHealthSnapshot
{
    [JsonPropertyName("protocol_version")] public int ProtocolVersion { get; init; } = 1;
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("reasons")] public required List<string> Reasons { get; init; }
    [JsonPropertyName("status_since")] public string? StatusSince { get; init; }
    [JsonPropertyName("updated_at")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("port")] public int Port { get; init; }
    [JsonPropertyName("lane")] public string? Lane { get; init; }
    [JsonPropertyName("watchdog_enabled")] public bool WatchdogEnabled { get; init; }
    [JsonPropertyName("child_pid")] public int? ChildPid { get; init; }
    [JsonPropertyName("child_started_at")] public string? ChildStartedAt { get; init; }
    [JsonPropertyName("readiness")] public required string Readiness { get; init; }
    [JsonPropertyName("ready_at")] public string? ReadyAt { get; init; }
    [JsonPropertyName("last_check_at")] public string? LastCheckAt { get; init; }
    [JsonPropertyName("last_check")] public string? LastCheck { get; init; }
    [JsonPropertyName("udp_consecutive_failures")] public int UdpConsecutiveFailures { get; init; }
    [JsonPropertyName("loader_guard")] public required LoaderGuardSnapshot LoaderGuard { get; init; }
    [JsonPropertyName("prelaunch")] public PrelaunchSnapshot? Prelaunch { get; init; }
    [JsonPropertyName("prelaunch_command")] public PrelaunchCommandSnapshot? PrelaunchCommand { get; init; }
    [JsonPropertyName("quarantine")] public required QuarantineSnapshot Quarantine { get; init; }
    [JsonPropertyName("launch")] public required LaunchSnapshot Launch { get; init; }
    [JsonPropertyName("watchdog")] public required WatchdogSnapshot Watchdog { get; init; }
    [JsonPropertyName("last_alert_at")] public string? LastAlertAt { get; init; }
}

internal sealed record LoaderGuardSnapshot
{
    /// <summary>Whether the patched loader announced itself for the current child.</summary>
    [JsonPropertyName("active_seen")] public bool ActiveSeen { get; init; }
    [JsonPropertyName("active_version")] public string? ActiveVersion { get; init; }
    [JsonPropertyName("fatal")] public required List<string> Fatal { get; init; }
    [JsonPropertyName("skipped_dirs")] public required List<string> SkippedDirs { get; init; }
    [JsonPropertyName("duplicates")] public required List<string> Duplicates { get; init; }
    [JsonPropertyName("plugin_failed")] public required List<string> PluginFailed { get; init; }
    [JsonPropertyName("enabling")] public string? Enabling { get; init; }
    [JsonPropertyName("quarantined_seen")] public required List<string> QuarantinedSeen { get; init; }
    [JsonPropertyName("safe_mode_seen")] public bool SafeModeSeen { get; init; }
}

/// <summary>
/// Plugins the next launches run without, and why. Persisted in the health file so it survives
/// relaunches and LocalAdmin restarts until the plugin/dependency trees change, a managed
/// activation starts, or an operator clears it.
/// </summary>
internal sealed record QuarantineSnapshot
{
    [JsonPropertyName("active")] public bool Active { get; init; }
    [JsonPropertyName("skip")] public List<string> Skip { get; init; } = new();
    [JsonPropertyName("safe_mode")] public bool SafeMode { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("since")] public string? Since { get; init; }
    [JsonPropertyName("fingerprint")] public string? Fingerprint { get; init; }
    /// <summary>Vanilla failed too (or the guard is missing), so failures use the bounded relaunch policy.</summary>
    [JsonPropertyName("not_plugin_problem")] public bool NotPluginProblem { get; init; }
    [JsonPropertyName("pending_restart")] public string? PendingRestart { get; init; }
    [JsonPropertyName("history")] public List<QuarantineHistoryEntry> History { get; init; } = new();
}

internal sealed record QuarantineHistoryEntry
{
    [JsonPropertyName("at")] public string? At { get; init; }
    [JsonPropertyName("action")] public string? Action { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

/// <summary>What the current child was launched with.</summary>
internal sealed record LaunchSnapshot
{
    [JsonPropertyName("activation_owned")] public bool ActivationOwned { get; init; }
    [JsonPropertyName("skip")] public required List<string> Skip { get; init; }
    [JsonPropertyName("safe_mode")] public bool SafeMode { get; init; }
}

/// <summary>The part of the health file read back when LocalAdmin starts.</summary>
internal sealed record PersistedHealthFile
{
    [JsonPropertyName("quarantine")] public QuarantineSnapshot? Quarantine { get; init; }
}

internal sealed record PrelaunchSnapshot
{
    [JsonPropertyName("checked_at")] public required string CheckedAt { get; init; }
    [JsonPropertyName("complete")] public bool Complete { get; init; }
    [JsonPropertyName("elapsed_ms")] public long ElapsedMs { get; init; }
    [JsonPropertyName("roots")] public required List<string> Roots { get; init; }
    [JsonPropertyName("findings")] public required List<PrelaunchFindingSnapshot> Findings { get; init; }
}

/// <summary>The last run of the operator's <c>prelaunch_command</c>.</summary>
internal sealed record PrelaunchCommandSnapshot
{
    [JsonPropertyName("command")] public required string Command { get; init; }
    [JsonPropertyName("ran_at")] public required string RanAt { get; init; }
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("exit_code")] public int? ExitCode { get; init; }
    [JsonPropertyName("timed_out")] public bool TimedOut { get; init; }
    [JsonPropertyName("elapsed_ms")] public long ElapsedMs { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}

internal sealed record PrelaunchFindingSnapshot
{
    [JsonPropertyName("severity")] public required string Severity { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("detail")] public required string Detail { get; init; }
}

internal sealed record WatchdogSnapshot
{
    [JsonPropertyName("relaunches_in_window")] public int RelaunchesInWindow { get; init; }
    [JsonPropertyName("max_relaunches")] public int MaxRelaunches { get; init; }
    [JsonPropertyName("window_minutes")] public int WindowMinutes { get; init; }
    [JsonPropertyName("total_relaunches")] public int TotalRelaunches { get; init; }
    [JsonPropertyName("last_relaunch_at")] public string? LastRelaunchAt { get; init; }
    /// <summary>The child is unhealthy and the relaunch bound is spent, so the watchdog only alerts.</summary>
    [JsonPropertyName("holding")] public bool Holding { get; init; }
}

/// <summary>The JSON written to the alert command's stdin.</summary>
internal sealed record ChildHealthAlertEvent
{
    [JsonPropertyName("protocol_version")] public int ProtocolVersion { get; init; } = 1;
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
    [JsonPropertyName("previous_status")] public string? PreviousStatus { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("host")] public required string Host { get; init; }
    [JsonPropertyName("occurred_at")] public required string OccurredAt { get; init; }
    [JsonPropertyName("suppressed_since_last")] public int SuppressedSinceLast { get; init; }
    [JsonPropertyName("health")] public required ChildHealthSnapshot Health { get; init; }
}

internal sealed record HealthTypedResponse
{
    [JsonPropertyName("operation")] public required string Operation { get; init; }
    [JsonPropertyName("subject")] public required string Subject { get; init; }
    [JsonPropertyName("ok")] public required bool Ok { get; init; }
    [JsonPropertyName("value")] public required ChildHealthSnapshot? Value { get; init; }
    [JsonPropertyName("error")] public required string? Error { get; init; }
}
