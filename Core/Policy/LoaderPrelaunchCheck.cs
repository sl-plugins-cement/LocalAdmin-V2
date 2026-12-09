// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAdmin.V2.Core.Policy;

internal sealed record LoaderPrelaunchReport
{
    public required IReadOnlyList<string> ScannedRoots { get; init; }
    public required IReadOnlyList<string> InaccessiblePaths { get; init; }
    public required IReadOnlyList<string> NestedPluginDlls { get; init; }
    public bool HelperAttempted { get; init; }
    public bool HelperSucceeded { get; init; }
    public bool Healed { get; init; }
    public string? HelperMessage { get; init; }

    public bool HasUnhealedInaccessible => InaccessiblePaths.Count > 0;
}

/// <summary>
/// Fast, best-effort prelaunch filesystem check run under LocalAdmin's service account right before
/// spawning SCPSL. Detects unreadable directories/DLLs that would abort LabAPI's recursive
/// <c>DirectoryInfo.GetFiles("*.dll", SearchOption.AllDirectories)</c> and flags stray nested
/// plugin DLLs (such as unzipped backup directories placed inside <c>LabAPI/plugins/&lt;port&gt;</c>).
/// When configured with a root-owned fixed-path permission normalizer helper, invokes it once and
/// re-scans before launch.
/// </summary>
internal static class LoaderPrelaunchCheck
{
    private static readonly TimeSpan HelperTimeout = TimeSpan.FromSeconds(15);

    internal static async Task<LoaderPrelaunchReport> RunAsync(
        string gameUserDataRoot,
        ushort port,
        string? permissionHelperPath,
        Func<string, CancellationToken, Task<(bool Succeeded, string Output)>>? helperRunner = null,
        CancellationToken cancellationToken = default)
    {
        var initial = Inspect(gameUserDataRoot, port);
        if (initial.InaccessiblePaths.Count == 0 || string.IsNullOrWhiteSpace(permissionHelperPath))
            return initial;

        var trimmedHelper = permissionHelperPath.Trim();
        if (!Path.IsPathFullyQualified(trimmedHelper))
        {
            return initial with
            {
                HelperAttempted = false,
                HelperSucceeded = false,
                Healed = false,
                HelperMessage = $"prelaunch_permission_helper must be an absolute path: '{trimmedHelper}'"
            };
        }

        if (helperRunner == null && !File.Exists(trimmedHelper))
        {
            return initial with
            {
                HelperAttempted = false,
                HelperSucceeded = false,
                Healed = false,
                HelperMessage = $"prelaunch_permission_helper does not exist: '{trimmedHelper}'"
            };
        }

        var runner = helperRunner ?? RunDefaultHelperAsync;
        (bool Succeeded, string Output) result;
        try
        {
            result = await runner(trimmedHelper, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = (false, ex.Message);
        }

        var rescan = Inspect(gameUserDataRoot, port);
        return rescan with
        {
            HelperAttempted = true,
            HelperSucceeded = result.Succeeded,
            Healed = rescan.InaccessiblePaths.Count == 0,
            HelperMessage = string.IsNullOrWhiteSpace(result.Output) ? null : result.Output
        };
    }

    internal static LoaderPrelaunchReport Inspect(string gameUserDataRoot, ushort port)
    {
        var portText = port.ToString(CultureInfo.InvariantCulture);
        var labApiRoot = Path.Combine(gameUserDataRoot, "LabAPI");
        var (pluginEntries, dependencyEntries) = ParseLabApiLoaderPaths(labApiRoot, portText);

        var pluginRoots = ResolveRoots(Path.Combine(labApiRoot, "plugins"), pluginEntries, portText, defaultEntries: new[] { portText });
        var dependencyRoots = ResolveRoots(Path.Combine(labApiRoot, "dependencies"), dependencyEntries, portText, defaultEntries: new[] { "global", portText });
        var configRoot = Path.Combine(labApiRoot, "configs", portText);

        var scannedRoots = new List<string>();
        var inaccessible = new List<string>();
        var nestedDlls = new List<string>();
        var seenInaccessible = new HashSet<string>(StringComparer.Ordinal);
        var seenNested = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in pluginRoots)
        {
            scannedRoots.Add(root);
            ScanRoot(root, checkNestedDlls: true, inaccessible, seenInaccessible, nestedDlls, seenNested);
        }

        foreach (var root in dependencyRoots)
        {
            scannedRoots.Add(root);
            ScanRoot(root, checkNestedDlls: false, inaccessible, seenInaccessible, nestedDlls, seenNested);
        }

        if (Directory.Exists(configRoot))
        {
            scannedRoots.Add(configRoot);
            ScanRoot(configRoot, checkNestedDlls: false, inaccessible, seenInaccessible, nestedDlls, seenNested);
        }

        inaccessible.Sort(StringComparer.Ordinal);
        nestedDlls.Sort(StringComparer.Ordinal);

        return new LoaderPrelaunchReport
        {
            ScannedRoots = scannedRoots,
            InaccessiblePaths = inaccessible,
            NestedPluginDlls = nestedDlls
        };
    }

    internal static (List<string> PluginPaths, List<string> DependencyPaths) ParseLabApiLoaderPaths(string labApiRoot, string portText)
    {
        var pluginPaths = new List<string>();
        var dependencyPaths = new List<string>();
        var configFile = Path.Combine(labApiRoot, $"LabApi-{portText}.yml");

        if (!File.Exists(configFile))
            return (pluginPaths, dependencyPaths);

        string[] lines;
        try
        {
            lines = File.ReadAllLines(configFile);
        }
        catch
        {
            return (pluginPaths, dependencyPaths);
        }

        List<string>? current = null;
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            if (!char.IsWhiteSpace(rawLine[0]))
            {
                if (trimmed.StartsWith("plugin_paths:", StringComparison.OrdinalIgnoreCase))
                {
                    current = pluginPaths;
                    continue;
                }

                if (trimmed.StartsWith("dependency_paths:", StringComparison.OrdinalIgnoreCase))
                {
                    current = dependencyPaths;
                    continue;
                }

                if (trimmed.StartsWith('-'))
                {
                    if (current != null)
                        AddYamlListValue(current, trimmed);
                    continue;
                }

                current = null;
                continue;
            }

            if (current != null && trimmed.StartsWith('-'))
                AddYamlListValue(current, trimmed);
        }

        return (pluginPaths, dependencyPaths);
    }

    private static void AddYamlListValue(List<string> target, string trimmedLine)
    {
        var value = trimmedLine[1..].Trim();
        var hashIndex = value.IndexOf('#');
        if (hashIndex >= 0)
            value = value[..hashIndex].Trim();
        value = value.Trim('"', '\'');
        if (value.Length > 0 && !target.Contains(value, StringComparer.Ordinal))
            target.Add(value);
    }

    private static List<string> ResolveRoots(string baseDir, List<string> configuredEntries, string portText, string[] defaultEntries)
    {
        var entries = configuredEntries.Count > 0 ? configuredEntries : defaultEntries.ToList();
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var resolved = entry.Replace("$port", portText, StringComparison.Ordinal);
            var full = Path.GetFullPath(Path.Combine(baseDir, resolved));
            if (seen.Add(full))
                roots.Add(full);
        }
        return roots;
    }

    private static void ScanRoot(
        string rootPath,
        bool checkNestedDlls,
        List<string> inaccessible,
        HashSet<string> seenInaccessible,
        List<string> nestedDlls,
        HashSet<string> seenNested)
    {
        if (!Directory.Exists(rootPath))
            return;

        var stack = new Stack<(string Path, int Depth)>();
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
        stack.Push((rootPath, 0));

        while (stack.Count > 0)
        {
            var (currentDir, depth) = stack.Pop();
            if (!visitedDirs.Add(currentDir))
                continue;

            IEnumerable<string> entries;
            try
            {
                // Materialize immediately so directory-handle permission errors happen inside this try.
                entries = Directory.GetFileSystemEntries(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (seenInaccessible.Add(currentDir))
                    inaccessible.Add(currentDir);
                continue;
            }

            foreach (var entry in entries)
            {
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    if (seenInaccessible.Add(entry))
                        inaccessible.Add(entry);
                    continue;
                }

                // Do not traverse symlinked directories endlessly, but still check real subdirectories.
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        // Check if target directory itself is readable without risking symlink loops.
                        try
                        {
                            _ = Directory.GetFileSystemEntries(entry);
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            if (seenInaccessible.Add(entry))
                                inaccessible.Add(entry);
                        }
                        continue;
                    }

                    stack.Push((entry, depth + 1));
                    continue;
                }

                if (entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    if (checkNestedDlls && depth >= 1 && seenNested.Add(entry))
                        nestedDlls.Add(entry);

                    if (!CanReadFile(entry) && seenInaccessible.Add(entry))
                        inaccessible.Add(entry);
                }
            }
        }
    }

    private static bool CanReadFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static async Task<(bool Succeeded, string Output)> RunDefaultHelperAsync(string helperPath, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (OperatingSystem.IsLinux() && !IsLinuxRoot())
        {
            startInfo.FileName = "/usr/bin/sudo";
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add(helperPath);
        }
        else
        {
            startInfo.FileName = helperPath;
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            return (false, $"Failed to start permission helper '{helperPath}'.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HelperTimeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            return (false, $"Permission helper '{helperPath}' timed out after {(int)HelperTimeout.TotalSeconds}s.");
        }

        var combined = CombineBounded(await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        return (process.ExitCode == 0, combined);
    }

    private static bool IsLinuxRoot()
    {
        try
        {
            return string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string CombineBounded(string stdout, string stderr)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout))
            sb.Append(stdout.Trim());
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (sb.Length > 0)
                sb.Append(" | ");
            sb.Append(stderr.Trim());
        }
        var text = sb.ToString();
        return text.Length <= 400 ? text : text[..397] + "...";
    }
}
