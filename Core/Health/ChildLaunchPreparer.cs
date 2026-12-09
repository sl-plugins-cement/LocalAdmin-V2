// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LocalAdmin.V2.IO;

namespace LocalAdmin.V2.Core.Health;

/// <summary>
/// The operator's pre-launch command (<c>prelaunch_command</c>), run right before every game child
/// spawn, for example to give root-owned files in the LabAPI tree back to the game account. It
/// gets a hard timeout; a failure or timeout is logged and recorded in health, never blocks the
/// launch, and never throws.
/// </summary>
internal sealed class PrelaunchCommand
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private const int MaximumLoggedLines = 50;

    internal PrelaunchCommand(string command, string? arguments, ushort port, TimeSpan? timeout = null)
    {
        if (!Path.IsPathFullyQualified(command))
            throw new ArgumentException("prelaunch_command must be an absolute path.", nameof(command));
        Command = command;
        var portText = port.ToString(CultureInfo.InvariantCulture);
        Arguments = HookProcess.SplitArguments(arguments)
            .Select(a => a.Replace("$port", portText, StringComparison.Ordinal))
            .ToList();
        Timeout = timeout ?? DefaultTimeout;
    }

    internal string Command { get; }
    internal IReadOnlyList<string> Arguments { get; }
    internal TimeSpan Timeout { get; }

    internal string DisplayText => Arguments.Count == 0 ? Command : Command + " " + string.Join(' ', Arguments);

    /// <summary>Builds the command from the config, or null when unset or invalid (logged).</summary>
    internal static PrelaunchCommand? FromConfig(Config config, ushort port)
    {
        if (string.IsNullOrWhiteSpace(config.PrelaunchCommand))
            return null;
        try
        {
            return new PrelaunchCommand(config.PrelaunchCommand, config.PrelaunchCommandArgs, port);
        }
        catch (ArgumentException ex)
        {
            ConsoleUtil.WriteLine($"[Prelaunch] Command disabled: {ex.Message}", ConsoleColor.Red);
            return null;
        }
    }

    /// <summary>Runs the command synchronously, bounded by <see cref="Timeout"/>, and logs its output.</summary>
    internal HookProcessOutcome Run()
    {
        HookProcessOutcome outcome;
        try
        {
            outcome = HookProcess.RunAsync(Command, Arguments, null, Timeout).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            outcome = new HookProcessOutcome(false, null, false, ex.Message, string.Empty, string.Empty, TimeSpan.Zero);
        }

        try
        {
            Log(outcome.Stdout, "stdout", ConsoleColor.Gray);
            Log(outcome.Stderr, "stderr", ConsoleColor.Yellow);
            ConsoleUtil.WriteLine(outcome.Ok
                    ? $"[Prelaunch] {DisplayText} finished in {outcome.Elapsed.TotalMilliseconds:0} ms."
                    : $"[Prelaunch] {DisplayText} failed ({outcome.Error}); launching the game anyway.",
                outcome.Ok ? ConsoleColor.DarkGreen : ConsoleColor.Red);
        }
        catch
        {
            // Logging must not break the launch.
        }
        return outcome;
    }

    private static void Log(string text, string stream, ConsoleColor color)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        var lines = text.Replace("\r", string.Empty).Split('\n');
        foreach (var line in lines.Take(MaximumLoggedLines))
            ConsoleUtil.WriteLine($"[Prelaunch] [{stream}] {line}", color);
        if (lines.Length > MaximumLoggedLines)
            ConsoleUtil.WriteLine($"[Prelaunch] [{stream}] ... {lines.Length - MaximumLoggedLines} more lines", color);
    }
}

/// <summary>
/// Everything that happens right before a game child is spawned, in order: the operator's
/// pre-launch command, the loader access check (which therefore sees the fixed state), and the
/// launch plan with its loader guard variables. Never throws.
/// </summary>
internal sealed class ChildLaunchPreparer
{
    /// <summary>Starts the loader walk; returns the task and whether it finished before launch.</summary>
    internal delegate Task<PrelaunchReport> StartWalk(string gameWorkingDirectory, ushort port, out bool finishedBeforeLaunch);

    private readonly ChildHealthMonitor _monitor;
    private readonly PrelaunchCommand? _command;
    private readonly StartWalk _startWalk;

    internal ChildLaunchPreparer(ChildHealthMonitor monitor, PrelaunchCommand? command, StartWalk? startWalk = null)
    {
        _monitor = monitor;
        _command = command;
        _startWalk = startWalk ?? PrelaunchLoaderCheck.StartForLaunch;
    }

    internal ChildLaunchPlan Prepare(string gameWorkingDirectory, ushort port, bool activationOwned, ProcessStartInfo startInfo)
    {
        if (_command != null)
        {
            try
            {
                _monitor.RecordPrelaunchCommand(_command.DisplayText, _command.Run());
            }
            catch (Exception ex)
            {
                ConsoleUtil.WriteLine($"[Prelaunch] Command could not run: {ex.Message}", ConsoleColor.Yellow);
            }
        }

        var plan = new ChildLaunchPlan(activationOwned, Array.Empty<string>(), false);
        try
        {
            var options = _monitor.Options;
            if (options.PrelaunchCheckEnabled || options.WatchdogEnabled)
            {
                var walk = _startWalk(gameWorkingDirectory, port, out var finished);
                if (finished)
                {
                    _monitor.ApplyPrelaunch(walk.GetAwaiter().GetResult());
                }
                else
                {
                    ConsoleUtil.WriteLine("[Health] Prelaunch loader check is still running; launching anyway.", ConsoleColor.DarkGray);
                    _ = walk.ContinueWith(t => _monitor.ApplyPrelaunch(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
                }
            }

            plan = _monitor.PlanLaunch(activationOwned);
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"[Health] Prelaunch preparation failed; launching with the full plugin set: {ex.Message}", ConsoleColor.Yellow);
        }

        try
        {
            ChildLaunchEnvironment.Apply(startInfo, plan);
        }
        catch (Exception ex)
        {
            ConsoleUtil.WriteLine($"[Health] Could not set the loader guard variables: {ex.Message}", ConsoleColor.Yellow);
        }
        return plan;
    }
}
