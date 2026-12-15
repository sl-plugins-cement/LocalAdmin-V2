// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Text.Json;
using LocalAdmin.V2.Commands;

namespace LocalAdmin.V2.Core.CommandChannel;

/// <summary>
/// Recognizes the managed-activation command (<c>ops &lt;request id&gt; &lt;verb&gt; ...</c>) and its
/// reply on the client side. The reply carries the request id, so a client can pick its own
/// answer out of the console stream that every command-channel client shares.
/// </summary>
internal static class OpsCommandLine
{
    /// <summary>
    /// Reads the canonical request id of an <c>ops</c> command line using the same single-space
    /// tokenization as <see cref="LocalAdmin"/>'s command dispatcher.
    /// </summary>
    internal static bool TryGetRequestId(string command, out string requestId)
    {
        requestId = string.Empty;
        var parts = command.Split(' ');
        if (parts.Length < 2 || !parts[0].Equals("ops", StringComparison.OrdinalIgnoreCase))
            return false;

        // The same canonical form LocalAdmin accepts; any other id is answered as an error.
        if (!Guid.TryParseExact(parts[1], "D", out var parsed) || parsed.ToString("D") != parts[1])
            return false;

        requestId = parts[1];
        return true;
    }

    /// <summary>
    /// Reads the raw request id token from any <c>ops</c> command line, including malformed,
    /// empty (extra space), or missing ids, matching the <c>request_id</c> field
    /// <see cref="OpsCommand.Execute"/> writes in its error reply.
    /// </summary>
    internal static bool TryGetAnyRequestId(string command, out string requestId)
    {
        requestId = string.Empty;
        var parts = command.Split(' ');
        if (parts.Length == 0 || !parts[0].Equals("ops", StringComparison.OrdinalIgnoreCase))
            return false;

        requestId = parts.Length >= 2 ? parts[1] : string.Empty;
        return true;
    }

    /// <summary>Reads the request id an <c>ops</c> reply line answers.</summary>
    internal static bool TryGetReplyRequestId(string line, out string requestId)
    {
        requestId = string.Empty;
        var trimmed = line.AsSpan().Trim();
        if (!trimmed.StartsWith(OpsCommand.ResponsePrefix, StringComparison.Ordinal))
            return false;

        try
        {
            using var document = JsonDocument.Parse(trimmed[OpsCommand.ResponsePrefix.Length..].ToString());
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("request_id", out var id) ||
                id.ValueKind != JsonValueKind.String)
                return false;

            requestId = id.GetString() ?? string.Empty;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Reads the request id from the console echo of an <c>ops</c> command.</summary>
    internal static bool TryGetEchoRequestId(string line, out string requestId)
    {
        requestId = string.Empty;
        var trimmed = line.Trim();
        return trimmed.StartsWith(">>> ", StringComparison.Ordinal) && TryGetRequestId(trimmed[4..], out requestId);
    }
}
