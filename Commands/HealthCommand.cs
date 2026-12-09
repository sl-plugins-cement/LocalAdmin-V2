// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Text.Json;
using LocalAdmin.V2.Commands.Meta;
using LocalAdmin.V2.Core.Health;
using LocalAdmin.V2.IO;
using LocalAdmin.V2.JSON;

namespace LocalAdmin.V2.Commands;

/// <summary>
/// <c>health</c>: the game child's health as one typed JSON line (<c>health.status</c>).
/// <c>health clear</c> drops the plugin quarantine / safe mode so the next launch tries the full
/// plugin set (<c>health.clear</c>). The running game is left alone.
/// </summary>
internal sealed class HealthCommand : CommandBase
{
    internal const string StatusOperation = "health.status";
    internal const string ClearOperation = "health.clear";

    private readonly ChildHealthMonitor _monitor;

    public HealthCommand(ChildHealthMonitor monitor)
        : base("Health", "Child health as JSON (health), or drop the plugin quarantine / safe mode for the next launch (health clear).")
    {
        _monitor = monitor;
    }

    internal override void Execute(string[] arguments)
    {
        var subject = Core.LocalAdmin.Configuration?.OpsLane ?? string.Empty;
        HealthTypedResponse response;
        if (arguments.Length == 0 || arguments is ["status"])
        {
            response = Create(StatusOperation, subject, _monitor.Snapshot(), null);
        }
        else if (arguments is ["clear"])
        {
            _monitor.ClearQuarantine("cleared by an operator (health clear)");
            response = Create(ClearOperation, subject, _monitor.Snapshot(), null);
        }
        else
        {
            response = Create(StatusOperation, subject, null, "Usage: health [status|clear]");
        }

        ConsoleUtil.WriteLine(Serialize(response), response.Ok ? ConsoleColor.Gray : ConsoleColor.Yellow);
    }

    internal static HealthTypedResponse Create(string operation, string subject, ChildHealthSnapshot? value, string? error) => new()
    {
        Operation = operation,
        Subject = subject,
        Ok = error == null,
        Value = value,
        Error = error
    };

    internal static string Serialize(HealthTypedResponse response) =>
        RestartWhenCommand.TypedResponsePrefix +
        JsonSerializer.Serialize(response, OpsJsonContext.Default.HealthTypedResponse);
}
