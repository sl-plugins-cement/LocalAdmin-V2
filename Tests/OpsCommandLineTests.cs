using LocalAdmin.V2.Core.CommandChannel;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class OpsCommandLineTests
{
    private const string RequestId = "3f2b8c1e-5d4a-4e7b-9a10-6c2d8e4f0a11";

    [Theory]
    [InlineData("ops " + RequestId + " status")]
    [InlineData("OPS " + RequestId + " arm 5c0f0e9a-7f6e-4d3c-8b2a-1a0f9e8d7c6b")]
    [InlineData("ops " + RequestId + " probe")]
    [InlineData("ops " + RequestId)]
    public void Reads_The_Request_Id_Of_An_Ops_Command(string command)
    {
        Assert.True(OpsCommandLine.TryGetRequestId(command, out var requestId));
        Assert.Equal(RequestId, requestId);
    }

    [Theory]
    [InlineData("players")]
    [InlineData("ops")]
    [InlineData("ops status")]
    [InlineData("ops  " + RequestId + " status")]
    [InlineData("opsx " + RequestId + " status")]
    [InlineData("ops 3F2B8C1E-5D4A-4E7B-9A10-6C2D8E4F0A11 status")]
    [InlineData("ops {" + RequestId + "} status")]
    [InlineData("echo ops " + RequestId + " status")]
    public void Other_Commands_Have_No_Request_Id(string command)
    {
        Assert.False(OpsCommandLine.TryGetRequestId(command, out _));
    }

    [Fact]
    public void Reads_The_Request_Id_A_Reply_Answers()
    {
        var line = "  @@SCPSL_OPS_V1@@{\"protocol_version\":1,\"request_id\":\"" + RequestId + "\",\"operation\":\"status\",\"ok\":true}  ";
        Assert.True(OpsCommandLine.TryGetReplyRequestId(line, out var requestId));
        Assert.Equal(RequestId, requestId);
    }

    [Theory]
    [InlineData("List of players (6):")]
    [InlineData("@@SCPSL_OPS_V1@@not json")]
    [InlineData("@@SCPSL_OPS_V1@@{\"operation\":\"status\"}")]
    [InlineData("@@SCPSL_OPS_V1@@{\"request_id\":7}")]
    [InlineData("@@SCPSL_OPS_V1@@[]")]
    [InlineData("@@SCPSL_OPS_TYPED_V1@@{\"operation\":\"players.count\",\"ok\":true,\"value\":3}")]
    public void Other_Lines_Are_Not_Ops_Replies(string line)
    {
        Assert.False(OpsCommandLine.TryGetReplyRequestId(line, out _));
    }

    [Fact]
    public void Reads_The_Request_Id_From_A_Console_Echo()
    {
        Assert.True(OpsCommandLine.TryGetEchoRequestId(">>> ops " + RequestId + " status", out var requestId));
        Assert.Equal(RequestId, requestId);
        Assert.False(OpsCommandLine.TryGetEchoRequestId("ops " + RequestId + " status", out _));
        Assert.False(OpsCommandLine.TryGetEchoRequestId(">>> players", out _));
    }

    [Theory]
    [InlineData("ops " + RequestId + " status", RequestId)]
    [InlineData("ops invalid status", "invalid")]
    [InlineData("ops  " + RequestId + " status", "")]
    [InlineData("ops 3F2B8C1E-5D4A-4E7B-9A10-6C2D8E4F0A11 status", "3F2B8C1E-5D4A-4E7B-9A10-6C2D8E4F0A11")]
    [InlineData("ops", "")]
    public void Reads_Raw_Request_Id_For_Any_Ops_Command(string command, string expected)
    {
        Assert.True(OpsCommandLine.TryGetAnyRequestId(command, out var requestId));
        Assert.Equal(expected, requestId);
    }

    [Theory]
    [InlineData("players")]
    [InlineData("opsx " + RequestId + " status")]
    [InlineData("echo ops invalid status")]
    public void Non_Ops_Commands_Have_No_Raw_Request_Id(string command)
    {
        Assert.False(OpsCommandLine.TryGetAnyRequestId(command, out _));
    }
}
