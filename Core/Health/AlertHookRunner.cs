// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAdmin.V2.Core.Health;

internal sealed record HookProcessOutcome(
    bool Ok,
    int? ExitCode,
    bool TimedOut,
    string? Error,
    string Stdout,
    string Stderr,
    TimeSpan Elapsed);

/// <summary>
/// Runs one operator-configured command: no shell, an absolute executable path, optional stdin,
/// bounded output capture and a hard timeout after which the process tree is killed. Failures are
/// returned, never thrown.
/// </summary>
internal static class HookProcess
{
    private const int MaximumCapturedCharacters = 16 * 1024;

    internal static async Task<HookProcessOutcome> RunAsync(
        string command,
        IReadOnlyList<string> arguments,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        var startInfo = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex)
        {
            return new HookProcessOutcome(false, null, false, $"could not start: {ex.Message}", string.Empty, string.Empty, started.Elapsed);
        }

        using (process)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);

            var stdout = DrainAsync(process.StandardOutput);
            var stderr = DrainAsync(process.StandardError);
            try
            {
                try
                {
                    if (stdin != null)
                    {
                        await process.StandardInput.WriteAsync(stdin.AsMemory(), deadline.Token).ConfigureAwait(false);
                        await process.StandardInput.WriteLineAsync().ConfigureAwait(false);
                        await process.StandardInput.FlushAsync(deadline.Token).ConfigureAwait(false);
                    }
                }
                catch (IOException)
                {
                    // The command may exit without reading stdin; its exit code still decides.
                }
                finally
                {
                    try { process.StandardInput.Close(); }
                    catch { /* already closed by the child */ }
                }

                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                return new HookProcessOutcome(false, null, true,
                    $"timed out after {timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s and was killed",
                    await CompleteOrEmpty(stdout).ConfigureAwait(false),
                    await CompleteOrEmpty(stderr).ConfigureAwait(false),
                    started.Elapsed);
            }

            var errorText = await CompleteOrEmpty(stderr).ConfigureAwait(false);
            var outputText = await CompleteOrEmpty(stdout).ConfigureAwait(false);
            var firstError = errorText.Split('\n', 2)[0].Trim();
            return process.ExitCode == 0
                ? new HookProcessOutcome(true, 0, false, null, outputText, errorText, started.Elapsed)
                : new HookProcessOutcome(false, process.ExitCode, false,
                    $"exited {process.ExitCode}{(firstError.Length > 0 ? ": " + Bound(firstError, 300) : string.Empty)}",
                    outputText, errorText, started.Elapsed);
        }
    }

    /// <summary>Splits the argument string on whitespace, keeping double-quoted groups together.</summary>
    internal static IReadOnlyList<string> SplitArguments(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var c in text)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                    result.Add(current.ToString());
                current.Clear();
                hasToken = false;
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
            result.Add(current.ToString());
        return result;
    }

    private static string Bound(string text, int max) => text.Length <= max ? text : text[..max];

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        var captured = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (read == 0)
                return captured.ToString().Trim();
            if (captured.Length < MaximumCapturedCharacters)
                captured.Append(buffer, 0, Math.Min(read, MaximumCapturedCharacters - captured.Length));
        }
    }

    private static async Task<string> CompleteOrEmpty(Task<string> task)
    {
        // A grandchild that inherited the pipes can keep them open after the command exits.
        var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        if (finished != task)
            return string.Empty;
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort; the timeout is reported either way.
        }
    }
}

internal sealed record AlertHookOutcome(bool Ok, int? ExitCode, bool TimedOut, string? Error);

internal interface IAlertHookRunner
{
    Task<AlertHookOutcome> RunAsync(string eventJson, CancellationToken cancellationToken = default);
}

/// <summary>Runs the operator's alert command with the event JSON on stdin.</summary>
internal sealed class AlertHookRunner : IAlertHookRunner
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly string _command;
    private readonly IReadOnlyList<string> _arguments;
    private readonly TimeSpan _timeout;

    internal AlertHookRunner(string command, IReadOnlyList<string> arguments, TimeSpan? timeout = null)
    {
        if (!Path.IsPathFullyQualified(command))
            throw new ArgumentException("child_health_alert_command must be an absolute path.", nameof(command));
        _command = command;
        _arguments = arguments;
        _timeout = timeout ?? DefaultTimeout;
    }

    internal string Command => _command;

    public async Task<AlertHookOutcome> RunAsync(string eventJson, CancellationToken cancellationToken = default)
    {
        var outcome = await HookProcess.RunAsync(_command, _arguments, eventJson, _timeout, cancellationToken).ConfigureAwait(false);
        return new AlertHookOutcome(outcome.Ok, outcome.ExitCode, outcome.TimedOut, outcome.Error);
    }

    internal static IReadOnlyList<string> SplitArguments(string? text) => HookProcess.SplitArguments(text);
}
