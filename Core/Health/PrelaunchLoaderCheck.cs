// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAdmin.V2.Core.Health;

internal static class PrelaunchFindingKinds
{
    internal const string UnreadableDirectory = "unreadable-directory";
    internal const string UnreadableFile = "unreadable-file";
    internal const string UnreadableConfig = "unreadable-config";
    internal const string NestedPluginDll = "nested-plugin-dll";
    internal const string Truncated = "walk-truncated";
    internal const string CheckFailed = "check-failed";
}

internal sealed record PrelaunchFinding(string Severity, string Kind, string Path, string Detail)
{
    internal const string Error = "error";
    internal const string Warning = "warning";

    public override string ToString() => $"{Kind} {Path}: {Detail}";
}

/// <param name="Fingerprint">SHA-256 over the relative path, size and modification time of every
/// file in the plugin and dependency trees (and every directory that could not be listed), or null
/// when the walk did not complete.</param>
internal sealed record PrelaunchReport(
    IReadOnlyList<PrelaunchFinding> Findings,
    IReadOnlyList<string> Roots,
    bool Complete,
    TimeSpan Elapsed,
    string? Fingerprint = null)
{
    internal static PrelaunchReport Failed(string detail, TimeSpan elapsed) => new(
        new[] { new PrelaunchFinding(PrelaunchFinding.Warning, PrelaunchFindingKinds.CheckFailed, string.Empty, detail) },
        Array.Empty<string>(),
        false,
        elapsed);
}

internal sealed record LoaderFileEntry(string Path, long Length, long LastWriteUtcTicks);

/// <summary>The directories the LabAPI loader reads for one port.</summary>
internal sealed record LabApiLoaderLayout(
    string LabApiDirectory,
    string ConfigFile,
    IReadOnlyList<string> PluginRoots,
    IReadOnlyList<string> DependencyRoots,
    IReadOnlyList<string> ConfigRoots,
    PrelaunchFinding? ConfigProblem);

/// <summary>
/// Resolves the LabAPI loader directories the way LabAPI does: its <c>PathManager</c> uses
/// <c>AppData</c> under the game working directory when <c>hoster_policy.txt</c> there sets
/// <c>gamedir_for_configs: true</c>, otherwise the user's ApplicationData folder (which .NET and
/// Mono resolve from <c>XDG_CONFIG_HOME</c>, else <c>~/.config</c>, on Linux). The loader ignores
/// the game's <c>-appdatapath</c> argument. <c>LabApi-&lt;port&gt;.yml</c> lists the plugin and
/// dependency paths, with <c>$port</c> replaced by the port; a missing file means the defaults.
/// </summary>
internal static class LabApiLoaderPaths
{
    private static readonly string[] DefaultPaths = { "global", "$port" };

    internal static string ResolveAppDataDirectory(string gameWorkingDirectory)
    {
        if (UsesGameDirForConfigs(gameWorkingDirectory))
            return Path.Combine(gameWorkingDirectory, "AppData");
        return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    }

    internal static LabApiLoaderLayout Resolve(string appDataDirectory, ushort port)
    {
        var labApi = Path.Combine(appDataDirectory, "SCP Secret Laboratory", "LabAPI");
        var configFile = Path.Combine(labApi, $"LabApi-{port.ToString(CultureInfo.InvariantCulture)}.yml");

        IReadOnlyList<string> pluginPaths = DefaultPaths;
        IReadOnlyList<string> dependencyPaths = DefaultPaths;
        PrelaunchFinding? problem = null;
        try
        {
            if (File.Exists(configFile))
                ParseConfig(File.ReadAllLines(configFile), out pluginPaths, out dependencyPaths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // LabAPI logs the same failure and falls back to its defaults.
            problem = new PrelaunchFinding(PrelaunchFinding.Warning, PrelaunchFindingKinds.UnreadableConfig, configFile,
                $"{ex.GetType().Name}: {ex.Message} (LabAPI falls back to its default paths)");
        }

        var portText = port.ToString(CultureInfo.InvariantCulture);
        string Root(string parent, string relative) =>
            Path.GetFullPath(Path.Combine(labApi, parent, relative.Replace("$port", portText, StringComparison.Ordinal)));

        return new LabApiLoaderLayout(
            labApi,
            configFile,
            pluginPaths.Select(p => Root("plugins", p)).Distinct(PathComparer).ToList(),
            dependencyPaths.Select(p => Root("dependencies", p)).Distinct(PathComparer).ToList(),
            new[] { Root("configs", portText) },
            problem);
    }

    /// <summary>
    /// Reads <c>plugin_paths</c> and <c>dependency_paths</c> from the YAML LabAPI writes (block
    /// lists, or a flow list). A key that is absent keeps the default.
    /// </summary>
    internal static void ParseConfig(IEnumerable<string> lines, out IReadOnlyList<string> pluginPaths, out IReadOnlyList<string> dependencyPaths)
    {
        List<string>? plugins = null, dependencies = null;
        List<string>? current = null;
        foreach (var raw in lines)
        {
            var line = StripComment(raw);
            if (line.Trim().Length == 0)
                continue;

            if (!char.IsWhiteSpace(line[0]) && line[0] != '-')
            {
                current = null;
                var colon = line.IndexOf(':');
                if (colon < 0)
                    continue;
                var key = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                List<string>? target = key switch
                {
                    "plugin_paths" => plugins = new List<string>(),
                    "dependency_paths" => dependencies = new List<string>(),
                    _ => null
                };
                if (target == null)
                    continue;
                if (value.StartsWith('[') && value.EndsWith(']'))
                {
                    target.AddRange(value[1..^1].Split(',').Select(Unquote).Where(v => v.Length > 0));
                    continue;
                }
                current = target;
                continue;
            }

            var trimmed = line.Trim();
            if (current != null && trimmed.StartsWith('-'))
            {
                var item = Unquote(trimmed[1..]);
                if (item.Length > 0)
                    current.Add(item);
            }
        }

        pluginPaths = plugins ?? (IReadOnlyList<string>)DefaultPaths;
        dependencyPaths = dependencies ?? (IReadOnlyList<string>)DefaultPaths;
    }

    internal static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool UsesGameDirForConfigs(string gameWorkingDirectory)
    {
        try
        {
            var policy = Path.Combine(gameWorkingDirectory, "hoster_policy.txt");
            return File.Exists(policy) && File.ReadAllLines(policy)
                .Any(l => l.Contains("gamedir_for_configs: true", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static string StripComment(string line)
    {
        var hash = line.IndexOf('#');
        return hash < 0 ? line : line[..hash];
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
            value = value[1..^1];
        return value.Trim();
    }
}

/// <summary>Filesystem seam so tests can simulate access failures on any platform.</summary>
internal interface ILoaderFileSystem
{
    bool DirectoryExists(string path);

    /// <summary>Lists one directory: subdirectories and files. Throws when it cannot be listed.</summary>
    (IReadOnlyList<string> Directories, IReadOnlyList<LoaderFileEntry> Files) List(string path);

    /// <summary>Opens the file for reading and closes it again. Throws when it cannot be read.</summary>
    void ProbeRead(string path);
}

internal sealed class RealLoaderFileSystem : ILoaderFileSystem
{
    internal static readonly RealLoaderFileSystem Instance = new();

    // Match the loader's GetFiles: hidden and system entries count, and nothing inaccessible is skipped.
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public (IReadOnlyList<string> Directories, IReadOnlyList<LoaderFileEntry> Files) List(string path)
    {
        var dirs = new List<string>();
        var files = new List<LoaderFileEntry>();
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", Options))
        {
            if (entry is DirectoryInfo)
                dirs.Add(entry.FullName);
            else if (entry is FileInfo file)
                files.Add(new LoaderFileEntry(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks));
        }
        return (dirs, files);
    }

    public void ProbeRead(string path)
    {
        using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
    }
}

/// <summary>
/// Detection-only walk of the directories the LabAPI loader reads, as the LocalAdmin user. It
/// reports directories that cannot be listed (LabAPI's recursive <c>GetFiles</c> throws on them
/// and aborts server startup), DLLs that cannot be read, and DLLs nested below a plugin root (the
/// loader searches all subdirectories, so a <c>backup/</c> copy is loaded twice). It never
/// changes anything and never throws.
/// </summary>
internal sealed class PrelaunchLoaderCheck
{
    internal const int DefaultMaxEntries = 20000;
    internal const int MaxDepth = 16;
    internal static readonly TimeSpan DefaultWalkBudget = TimeSpan.FromSeconds(3);

    /// <summary>How long launch waits for the walk; a slower walk reports when it finishes.</summary>
    internal static readonly TimeSpan LaunchWait = TimeSpan.FromMilliseconds(500);

    private readonly ILoaderFileSystem _fs;
    private readonly int _maxEntries;
    private readonly TimeSpan _budget;

    internal PrelaunchLoaderCheck(ILoaderFileSystem? fileSystem = null, int maxEntries = DefaultMaxEntries, TimeSpan? budget = null)
    {
        _fs = fileSystem ?? RealLoaderFileSystem.Instance;
        _maxEntries = maxEntries;
        _budget = budget ?? DefaultWalkBudget;
    }

    /// <summary>
    /// Starts the walk on the thread pool and waits at most <see cref="LaunchWait"/>. The returned
    /// task completes with the report either way, so a slow filesystem never delays the launch.
    /// </summary>
    internal static Task<PrelaunchReport> StartForLaunch(string gameWorkingDirectory, ushort port, out bool completedBeforeLaunch)
    {
        var task = Task.Run(() =>
        {
            var started = Stopwatch.StartNew();
            try
            {
                var layout = LabApiLoaderPaths.Resolve(LabApiLoaderPaths.ResolveAppDataDirectory(gameWorkingDirectory), port);
                return new PrelaunchLoaderCheck().Run(layout);
            }
            catch (Exception ex)
            {
                return PrelaunchReport.Failed($"{ex.GetType().Name}: {ex.Message}", started.Elapsed);
            }
        });

        try
        {
            completedBeforeLaunch = task.Wait(LaunchWait);
        }
        catch
        {
            completedBeforeLaunch = true;
        }
        return task;
    }

    internal PrelaunchReport Run(LabApiLoaderLayout layout)
    {
        var started = Stopwatch.StartNew();
        var findings = new List<PrelaunchFinding>();
        var roots = new List<string>();
        var stamps = new List<string>();
        var complete = true;
        var entries = 0;

        try
        {
            if (layout.ConfigProblem != null)
                findings.Add(layout.ConfigProblem);

            var walks = layout.PluginRoots.Select(r => (Root: r, Kind: "plugins"))
                .Concat(layout.DependencyRoots.Select(r => (Root: r, Kind: "dependencies")))
                .Concat(layout.ConfigRoots.Select(r => (Root: r, Kind: "configs")));

            foreach (var (root, kind) in walks)
            {
                roots.Add(root);
                // Only the trees the loader loads code from feed the fingerprint.
                var walk = new RootWalk(root, kind == "plugins", kind == "configs" ? null : stamps, kind);
                if (!WalkRoot(layout.LabApiDirectory, walk, findings, started, ref entries))
                {
                    complete = false;
                    findings.Add(new PrelaunchFinding(PrelaunchFinding.Warning, PrelaunchFindingKinds.Truncated, root,
                        $"walk stopped after {entries} entries / {started.ElapsedMilliseconds} ms"));
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            complete = false;
            findings.Add(new PrelaunchFinding(PrelaunchFinding.Warning, PrelaunchFindingKinds.CheckFailed, string.Empty,
                $"{ex.GetType().Name}: {ex.Message}"));
        }

        return new PrelaunchReport(findings, roots, complete, started.Elapsed, complete ? Fingerprint(stamps) : null);
    }

    internal static string Fingerprint(IEnumerable<string> stamps)
    {
        var text = string.Join('\n', stamps.OrderBy(s => s, StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private sealed record RootWalk(string Root, bool IsPluginRoot, List<string>? Stamps, string Kind)
    {
        internal void Stamp(string path, string what)
        {
            if (Stamps == null)
                return;
            var relative = System.IO.Path.GetRelativePath(Root, path).Replace(System.IO.Path.DirectorySeparatorChar, '/');
            Stamps.Add($"{Kind}|{relative}|{what}");
        }
    }

    /// <returns>False when the entry or time budget ran out.</returns>
    private bool WalkRoot(string labApiDirectory, RootWalk walk, List<PrelaunchFinding> findings, Stopwatch started, ref int entries)
    {
        var root = walk.Root;
        var isPluginRoot = walk.IsPluginRoot;
        if (!_fs.DirectoryExists(root))
        {
            // LabAPI creates a missing root. A root that only looks missing because an ancestor
            // cannot be listed is the same failure as an unreadable root, so check the ancestors.
            CheckAncestors(labApiDirectory, root, findings);
            return true;
        }

        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            if (++entries > _maxEntries || started.Elapsed > _budget)
                return false;

            var (dir, depth) = stack.Pop();
            IReadOnlyList<string> dirs;
            IReadOnlyList<LoaderFileEntry> files;
            try
            {
                (dirs, files) = _fs.List(dir);
            }
            catch (Exception ex) when (IsAccessFailure(ex))
            {
                walk.Stamp(dir, "!unreadable");
                findings.Add(new PrelaunchFinding(PrelaunchFinding.Error, PrelaunchFindingKinds.UnreadableDirectory, dir,
                    $"{ex.GetType().Name}: {FirstLine(ex.Message)}"));
                continue;
            }

            foreach (var entry in files)
            {
                if (++entries > _maxEntries)
                    return false;
                var file = entry.Path;
                walk.Stamp(file, $"{entry.Length}|{entry.LastWriteUtcTicks}");
                if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    _fs.ProbeRead(file);
                }
                catch (Exception ex) when (IsAccessFailure(ex))
                {
                    findings.Add(new PrelaunchFinding(PrelaunchFinding.Error, PrelaunchFindingKinds.UnreadableFile, file,
                        $"{ex.GetType().Name}: {FirstLine(ex.Message)}"));
                }

                if (isPluginRoot && depth >= 1 && file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new PrelaunchFinding(PrelaunchFinding.Warning, PrelaunchFindingKinds.NestedPluginDll, file,
                        $"DLL in a subdirectory of plugin root {root}; LabAPI loads every *.dll below the root, so a copy here is loaded twice"));
                }
            }

            if (depth + 1 > MaxDepth)
                continue;
            foreach (var sub in dirs)
                stack.Push((sub, depth + 1));
        }

        return true;
    }

    private void CheckAncestors(string labApiDirectory, string root, List<PrelaunchFinding> findings)
    {
        var stop = Path.GetDirectoryName(Path.GetFullPath(labApiDirectory));
        for (var dir = Path.GetDirectoryName(root); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (_fs.DirectoryExists(dir))
            {
                try
                {
                    _fs.List(dir);
                }
                catch (Exception ex) when (IsAccessFailure(ex))
                {
                    findings.Add(new PrelaunchFinding(PrelaunchFinding.Error, PrelaunchFindingKinds.UnreadableDirectory, dir,
                        $"{ex.GetType().Name}: {FirstLine(ex.Message)} (hides loader root {root})"));
                }
                return;
            }

            if (stop != null && LabApiLoaderPaths.PathComparer.Equals(dir, stop))
                return;
        }
    }

    private static bool IsAccessFailure(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or SecurityException;

    private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();
}
