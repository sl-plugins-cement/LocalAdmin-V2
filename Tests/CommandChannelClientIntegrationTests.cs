using LocalAdmin.V2.Core.CommandChannel;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class CommandChannelClientIntegrationTests
{
    [Fact]
    public async Task Consecutive_Batch_Completes_On_Barrier_Without_Waiting_For_Silence()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        var received = new List<string>();
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            received.Add(command);
            server!.Broadcast(">>> " + command);
            server.Broadcast(command.StartsWith("echo ctl-", StringComparison.Ordinal)
                ? "ECHO#Echo response: " + command.Substring(5)
                : "reply: " + command);
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        try
        {
            var watch = Stopwatch.StartNew();
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, "first\nsecond\nthird", baseName, null, 2000, 0, 3000), output, error);
            Assert.Equal(0, result);
            Assert.Equal(new[] { "first", "second", "third" }, received.GetRange(0, 3));
            Assert.Equal("reply: first" + Environment.NewLine + "reply: second" + Environment.NewLine + "reply: third" + Environment.NewLine, output.ToString());
            Assert.Equal(string.Empty, error.ToString());
            Assert.True(watch.ElapsedMilliseconds < 1500, "Completion unexpectedly waited for silence");
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task Native_Client_Connects_Sends_Anchors_And_Reads_Reply()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            server!.Broadcast(">>> " + command);
            server.Broadcast("List of players (6):");
        });

        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();

        try
        {
            var result = await CommandChannelClient.SendAsync(
                new CommandChannelClientOptions(
                    7777,
                    "players",
                    baseName,
                    null,
                    ConnectTimeoutMs: 2000,
                    QuietMs: 100,
                    TimeoutMs: 3000),
                output,
                error);

            Assert.Equal(CommandChannelClient.SuccessExitCode, result);
            Assert.Equal("List of players (6):" + Environment.NewLine, output.ToString());
            Assert.Equal(string.Empty, error.ToString());
        }
        finally
        {
            server.Stop();
        }
    }
    [Fact]
    public async Task Large_Unicode_Profile_Command_Crosses_The_Named_Pipe_Unchanged()
    {
        var baseName = "LocalAdmin-Long-" + Guid.NewGuid().ToString("N");
        string json = "{\"v\":2,\"label\":\"金色称号\",\"color\":\"yellow\",\"listText\":\"" + new string('金', 4096) + "\",\"hoverText\":\"<b>金色</b>\"}";
        string command = "/pbadge profile setsaved 76561198000000000@steam " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.True(command.Length > 8192);
        var received = new List<string>();
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, line =>
        {
            received.Add(line);
            server!.Broadcast(">>> " + line);
            server.Broadcast(line.StartsWith("echo ctl-", StringComparison.Ordinal)
                ? "ECHO#Echo response: " + line.Substring(5) : "profile accepted");
        });
        var output = new StringWriter(); var error = new StringWriter();
        server.Start();
        try
        {
            int result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, command, baseName, null, 2000, 0, 5000), output, error);
            Assert.Equal(0, result);
            Assert.Equal(command, received[0]);
            Assert.Equal(string.Empty, error.ToString());
            Assert.Contains("profile accepted", output.ToString());
        }
        finally { server.Stop(); }
    }

    private const string RequestId = "3f2b8c1e-5d4a-4e7b-9a10-6c2d8e4f0a11";
    private const string OtherRequestId = "9d7e6f50-1c2b-4a39-8e47-0b1a2c3d4e5f";

    private static string OpsReply(string requestId) =>
        "@@SCPSL_OPS_V1@@{\"protocol_version\":1,\"request_id\":\"" + requestId + "\",\"operation\":\"status\",\"ok\":true}";

    [Fact]
    public async Task Ops_Command_Completes_On_Its_Reply_While_The_Console_Stays_Busy()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        var received = new List<string>();
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            received.Add(command);
            server!.Broadcast(">>> " + command);
            server.Broadcast(OpsReply(RequestId));
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        using var chatter = new System.Threading.CancellationTokenSource();
        var chatterTask = Task.Run(async () =>
        {
            // A console that never goes quiet: the silence window alone would run to the timeout.
            while (!chatter.IsCancellationRequested)
            {
                server.Broadcast("[INFO] round in progress");
                await Task.Delay(20);
            }
        });
        try
        {
            var watch = Stopwatch.StartNew();
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, "ops " + RequestId + " status", baseName, null, 2000, QuietMs: 5000, TimeoutMs: 15000), output, error);
            Assert.Equal(CommandChannelClient.SuccessExitCode, result);
            Assert.True(watch.ElapsedMilliseconds < 2000, $"Waited {watch.ElapsedMilliseconds} ms instead of returning on the reply");
            Assert.Contains(OpsReply(RequestId), output.ToString());
            Assert.Equal(string.Empty, error.ToString());
            Assert.Equal(new[] { "ops " + RequestId + " status" }, received);
        }
        finally
        {
            chatter.Cancel();
            await chatterTask;
            server.Stop();
        }
    }

    [Fact]
    public async Task Ops_Command_Sends_No_Echo_Barrier_In_Fast_Mode()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        var received = new List<string>();
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            received.Add(command);
            server!.Broadcast(">>> " + command);
            server.Broadcast(OpsReply(RequestId));
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        try
        {
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, "ops " + RequestId + " status", baseName, null, 2000, QuietMs: 0, TimeoutMs: 3000), output, error);
            Assert.Equal(CommandChannelClient.SuccessExitCode, result);
            Assert.Equal(OpsReply(RequestId) + Environment.NewLine, output.ToString());
            Assert.Equal(new[] { "ops " + RequestId + " status" }, received);
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task Reply_To_Another_Request_Does_Not_Complete_An_Ops_Command()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            server!.Broadcast(">>> " + command);
            server.Broadcast(OpsReply(OtherRequestId));
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        try
        {
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, "ops " + RequestId + " status", baseName, null, 2000, QuietMs: 0, TimeoutMs: 600), output, error);
            Assert.Equal(CommandChannelClient.UnconfirmedDeliveryExitCode, result);
            Assert.Equal(string.Empty, output.ToString());
            Assert.Contains("reply to this ops request was not received", error.ToString());
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task Another_Callers_Ops_Traffic_Stays_Out_Of_A_Console_Commands_Output()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            server!.Broadcast(">>> " + command);
            if (command.StartsWith("echo ctl-", StringComparison.Ordinal))
            {
                server.Broadcast("ECHO#Echo response: " + command.Substring(5));
                return;
            }

            // A status read from another caller lands between this command and its reply.
            server.Broadcast(">>> ops " + OtherRequestId + " status");
            server.Broadcast(OpsReply(OtherRequestId));
            server.Broadcast("List of players (6):");
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        try
        {
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, "players", baseName, null, 2000, QuietMs: 0, TimeoutMs: 3000), output, error);
            Assert.Equal(CommandChannelClient.SuccessExitCode, result);
            Assert.Equal("List of players (6):" + Environment.NewLine, output.ToString());
            Assert.Equal(string.Empty, error.ToString());
        }
        finally { server.Stop(); }
    }

    [Theory]
    [InlineData("ops invalid status", "invalid")]
    [InlineData("ops", "")]
    public async Task Malformed_Ops_Request_Preserves_Its_Own_Error_Reply(string commandText, string expectedId)
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        var errorReply = "@@SCPSL_OPS_V1@@{\"protocol_version\":1,\"request_id\":\"" + expectedId +
                         "\",\"operation\":\"status\",\"ok\":false,\"message\":\"The first argument must be a canonical request UUID.\"}";
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            server!.Broadcast(">>> " + command);
            if (command.StartsWith("echo ctl-", StringComparison.Ordinal))
            {
                server.Broadcast("ECHO#Echo response: " + command.Substring(5));
                return;
            }

            server.Broadcast(errorReply);
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        try
        {
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, commandText, baseName, null, 2000, QuietMs: 0, TimeoutMs: 3000), output, error);
            Assert.Equal(CommandChannelClient.SuccessExitCode, result);
            Assert.Equal(errorReply + Environment.NewLine, output.ToString());
            Assert.Equal(string.Empty, error.ToString());
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task Concurrent_Foreign_Status_Polling_Does_Not_Extend_Quiet_Window()
    {
        var baseName = "LocalAdmin-Test-" + Guid.NewGuid().ToString("N");
        CommandChannelServer? server = null;
        server = new CommandChannelServer(baseName, 7777, command =>
        {
            server!.Broadcast(">>> " + command);
            server.Broadcast("List of players (6):");
        });
        var output = new StringWriter();
        var error = new StringWriter();
        server.Start();
        using var polling = new System.Threading.CancellationTokenSource();
        var pollingTask = Task.Run(async () =>
        {
            // Another caller polls ops status far more frequently than QuietMs (250 ms).
            while (!polling.IsCancellationRequested)
            {
                server.Broadcast(">>> ops " + OtherRequestId + " status");
                server.Broadcast(OpsReply(OtherRequestId));
                await Task.Delay(25);
            }
        });
        try
        {
            var watch = Stopwatch.StartNew();
            var result = await CommandChannelClient.SendAsync(new CommandChannelClientOptions(
                7777, "players", baseName, null, 2000, QuietMs: 250, TimeoutMs: 5000), output, error);
            Assert.Equal(CommandChannelClient.SuccessExitCode, result);
            Assert.True(watch.ElapsedMilliseconds < 1500, $"Quiet window was extended to {watch.ElapsedMilliseconds} ms by foreign status traffic");
            Assert.Equal("List of players (6):" + Environment.NewLine, output.ToString());
            Assert.Equal(string.Empty, error.ToString());
        }
        finally
        {
            polling.Cancel();
            await pollingTask;
            server.Stop();
        }
    }
}
