// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalAdmin.V2.Commands.Meta;
using LocalAdmin.V2.Core.Policy;
using LocalAdmin.V2.IO;
using LocalAdmin.V2.JSON;

namespace LocalAdmin.V2.Commands;

internal sealed record HealthTypedResponse
{
    [JsonPropertyName("operation")]
    public required string Operation { get; init; }

    [JsonPropertyName("subject")]
    public required string Subject { get; init; }

    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("detail")]
    public required string Detail { get; init; }

    [JsonPropertyName("pid")]
    public required int? Pid { get; init; }

    [JsonPropertyName("process_running")]
    public required bool ProcessRunning { get; init; }

    [JsonPropertyName("console_connected")]
    public required bool ConsoleConnected { get; init; }

    [JsonPropertyName("heartbeat_ready")]
    public required bool HeartbeatReady { get; init; }

    [JsonPropertyName("udp_bound")]
    public required bool? UdpBound { get; init; }

    [JsonPropertyName("players")]
    public required int? Players { get; init; }

    [JsonPropertyName("consecutive_watchdog_restarts")]
    public required int ConsecutiveWatchdogRestarts { get; init; }

    [JsonPropertyName("last_loader_fault")]
    public required string? LastLoaderFault { get; init; }

    [JsonPropertyName("inaccessible_paths")]
    public required string[] InaccessiblePaths { get; init; }

    [JsonPropertyName("nested_plugin_dlls")]
    public required string[] NestedPluginDlls { get; init; }

    [JsonPropertyName("prelaunch_healed")]
    public required bool PrelaunchHealed { get; init; }

    [JsonPropertyName("observed_at")]
    public required string ObservedAt { get; init; }
}

/// <summary>
/// <c>health</c>: reports current child startup readiness, UDP listener status, prelaunch loader
/// access findings, and watchdog restart count. Quiet on the command channel so periodic pollers
/// never clutter the console or LocalAdmin log.
/// </summary>
internal sealed class HealthCommand : CommandBase
{
    internal const string OperationName = "server.health";

    public HealthCommand()
        : base("Health", "Reports child readiness, UDP binding, and prelaunch loader findings (ctl <port> localadmin health).") { }

    internal override bool EchoToChannelOnly => true;

    internal override void Execute(string[] arguments)
    {
        var la = Core.LocalAdmin.Singleton!;
        var subject = Core.LocalAdmin.Configuration?.OpsLane ?? string.Empty;
        var snapshot = la.GetChildHealthSnapshot();
        var response = FromSnapshot(subject, snapshot);
        var typedLine = Serialize(response);

        if (ConsoleUtil.HasChannelSink)
        {
            ConsoleUtil.WriteChannelOnly(typedLine);
            return;
        }

        ConsoleUtil.WriteLine(
            $"Health: state={response.State} ok={response.Ok} pid={response.Pid} udp={response.UdpBound} " +
            $"players={response.Players} watchdog_restarts={response.ConsecutiveWatchdogRestarts} detail={response.Detail}",
            response.Ok ? ConsoleColor.DarkGreen : ConsoleColor.Yellow);
        if (response.InaccessiblePaths.Length > 0)
            ConsoleUtil.WriteLine($"  Inaccessible loader paths: {string.Join(", ", response.InaccessiblePaths)}", ConsoleColor.Red);
        if (response.NestedPluginDlls.Length > 0)
            ConsoleUtil.WriteLine($"  Nested plugin DLLs: {string.Join(", ", response.NestedPluginDlls)}", ConsoleColor.Yellow);
    }

    internal static HealthTypedResponse FromSnapshot(string subject, ChildReadinessSnapshot snapshot) => new()
    {
        Operation = OperationName,
        Subject = subject,
        Ok = snapshot.Ok,
        State = snapshot.State,
        Detail = snapshot.Detail,
        Pid = snapshot.ChildPid,
        ProcessRunning = snapshot.ProcessRunning,
        ConsoleConnected = snapshot.ConsoleConnected,
        HeartbeatReady = snapshot.HeartbeatReady,
        UdpBound = snapshot.UdpBound,
        Players = snapshot.LastPlayers,
        ConsecutiveWatchdogRestarts = snapshot.ConsecutiveWatchdogRestarts,
        LastLoaderFault = snapshot.LastLoaderFault,
        InaccessiblePaths = snapshot.InaccessiblePaths.ToArray(),
        NestedPluginDlls = snapshot.NestedPluginDlls.ToArray(),
        PrelaunchHealed = snapshot.PrelaunchHealed,
        ObservedAt = snapshot.ObservedAtUtc
    };

    internal static string Serialize(HealthTypedResponse response) =>
        RestartWhenCommand.TypedResponsePrefix +
        JsonSerializer.Serialize(response, OpsJsonContext.Default.HealthTypedResponse);
}
