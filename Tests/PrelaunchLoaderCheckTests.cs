using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Health;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class PrelaunchLoaderCheckTests : IDisposable
{
    private readonly string _appData = Path.Combine(Path.GetTempPath(), "la-prelaunch-" + Guid.NewGuid().ToString("N"));

    private string LabApi => Path.Combine(_appData, "SCP Secret Laboratory", "LabAPI");

    private string Make(params string[] parts)
    {
        var path = Path.Combine(new[] { LabApi }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (Path.HasExtension(path))
            File.WriteAllText(path, "x");
        else
            Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Real filesystem, except the listed directories throw like a 0750 root:root folder.</summary>
    private sealed class DenyingFileSystem : ILoaderFileSystem
    {
        private readonly HashSet<string> _denied;

        internal DenyingFileSystem(params string[] denied) =>
            _denied = new HashSet<string>(denied.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

        public bool DirectoryExists(string path) => RealLoaderFileSystem.Instance.DirectoryExists(path);

        public (IReadOnlyList<string> Directories, IReadOnlyList<LoaderFileEntry> Files) List(string path)
        {
            if (_denied.Contains(Path.GetFullPath(path)))
                throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
            return RealLoaderFileSystem.Instance.List(path);
        }

        public void ProbeRead(string path)
        {
            if (_denied.Contains(Path.GetFullPath(path)))
                throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
            RealLoaderFileSystem.Instance.ProbeRead(path);
        }
    }

    [Fact]
    public void Resolves_Default_Roots_With_The_Port()
    {
        var layout = LabApiLoaderPaths.Resolve(_appData, 7841);
        Assert.Equal(Path.Combine(LabApi, "LabApi-7841.yml"), layout.ConfigFile);
        Assert.Equal(new[] { Path.Combine(LabApi, "plugins", "global"), Path.Combine(LabApi, "plugins", "7841") }, layout.PluginRoots);
        Assert.Equal(new[] { Path.Combine(LabApi, "dependencies", "global"), Path.Combine(LabApi, "dependencies", "7841") }, layout.DependencyRoots);
        Assert.Equal(new[] { Path.Combine(LabApi, "configs", "7841") }, layout.ConfigRoots);
    }

    [Fact]
    public void Reads_Plugin_And_Dependency_Paths_From_The_LabApi_Config()
    {
        Directory.CreateDirectory(LabApi);
        File.WriteAllLines(Path.Combine(LabApi, "LabApi-7841.yml"), new[]
        {
            "# List of dependency paths relative to the Dependencies folder to load from.",
            "dependency_paths:",
            "- shared",
            "# List of plugin paths relative to the Plugins folder to load from. Use $port to load from the server port's folder.",
            "plugin_paths:",
            "- '$port'",
            "- \"extra/$port\"",
            "load_unsupported_plugins: false"
        });

        var layout = LabApiLoaderPaths.Resolve(_appData, 7841);
        Assert.Equal(new[] { Path.Combine(LabApi, "plugins", "7841"), Path.Combine(LabApi, "plugins", "extra", "7841") }, layout.PluginRoots);
        Assert.Equal(new[] { Path.Combine(LabApi, "dependencies", "shared") }, layout.DependencyRoots);

        LabApiLoaderPaths.ParseConfig(new[] { "plugin_paths: [global, $port]" }, out var flow, out var deps);
        Assert.Equal(new[] { "global", "$port" }, flow);
        Assert.Equal(new[] { "global", "$port" }, deps);
    }

    [Fact]
    public void Reports_An_Unreadable_Directory_In_A_Plugin_Root()
    {
        Make("plugins", "7841", "Good.dll");
        var denied = Make("plugins", "7841", "copied-as-root");

        var report = new PrelaunchLoaderCheck(new DenyingFileSystem(denied)).Run(LabApiLoaderPaths.Resolve(_appData, 7841));

        var finding = Assert.Single(report.Findings);
        Assert.Equal(PrelaunchFinding.Error, finding.Severity);
        Assert.Equal(PrelaunchFindingKinds.UnreadableDirectory, finding.Kind);
        Assert.Equal(denied, finding.Path);
        Assert.Contains("UnauthorizedAccessException", finding.Detail);
        Assert.True(report.Complete);
    }

    [Fact]
    public void Reports_An_Unreadable_Root_That_Only_Looks_Missing()
    {
        var plugins = Make("plugins");
        var report = new PrelaunchLoaderCheck(new HiddenRootFileSystem(plugins)).Run(LabApiLoaderPaths.Resolve(_appData, 7841));

        Assert.Contains(report.Findings, f => f.Kind == PrelaunchFindingKinds.UnreadableDirectory && f.Path == plugins);
    }

    /// <summary>The plugins folder cannot be listed, so its subfolders do not appear to exist.</summary>
    private sealed class HiddenRootFileSystem : ILoaderFileSystem
    {
        private readonly string _hidden;
        internal HiddenRootFileSystem(string hidden) => _hidden = hidden;

        public bool DirectoryExists(string path) =>
            !path.StartsWith(_hidden + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            RealLoaderFileSystem.Instance.DirectoryExists(path);

        public (IReadOnlyList<string> Directories, IReadOnlyList<LoaderFileEntry> Files) List(string path) =>
            string.Equals(path, _hidden, StringComparison.OrdinalIgnoreCase)
                ? throw new UnauthorizedAccessException("denied")
                : RealLoaderFileSystem.Instance.List(path);

        public void ProbeRead(string path) => RealLoaderFileSystem.Instance.ProbeRead(path);
    }

    [Fact]
    public void Reports_A_Stray_Dll_Nested_Below_A_Plugin_Root()
    {
        Make("plugins", "7841", "SomePlugin.dll");
        var stray = Make("plugins", "7841", "backup", "SomePlugin.dll");
        Make("dependencies", "7841", "lib", "Nested.dll"); // nested dependencies are normal

        var report = new PrelaunchLoaderCheck().Run(LabApiLoaderPaths.Resolve(_appData, 7841));

        var finding = Assert.Single(report.Findings);
        Assert.Equal(PrelaunchFindingKinds.NestedPluginDll, finding.Kind);
        Assert.Equal(PrelaunchFinding.Warning, finding.Severity);
        Assert.Equal(stray, finding.Path);
    }

    [Fact]
    public void Tolerates_Missing_Directories()
    {
        var report = new PrelaunchLoaderCheck().Run(LabApiLoaderPaths.Resolve(_appData, 7841));
        Assert.Empty(report.Findings);
        Assert.True(report.Complete);
        Assert.NotNull(report.Fingerprint);
        Assert.Equal(5, report.Roots.Count);
    }

    [Fact]
    public void Stops_At_The_Entry_Budget_And_Reports_It()
    {
        for (var i = 0; i < 20; i++)
            Make("plugins", "7841", $"P{i}.dll");
        var report = new PrelaunchLoaderCheck(maxEntries: 5).Run(LabApiLoaderPaths.Resolve(_appData, 7841));
        Assert.False(report.Complete);
        Assert.Null(report.Fingerprint);
        Assert.Contains(report.Findings, f => f.Kind == PrelaunchFindingKinds.Truncated);
    }

    [Fact]
    public void Fingerprint_Follows_Plugin_And_Dependency_Files_Only()
    {
        var plugin = Make("plugins", "7841", "A.dll");
        var check = new PrelaunchLoaderCheck();
        var layout = LabApiLoaderPaths.Resolve(_appData, 7841);
        var first = check.Run(layout).Fingerprint;
        Assert.Equal(first, check.Run(layout).Fingerprint);

        Make("configs", "7841", "a", "config.yml");
        Assert.Equal(first, check.Run(layout).Fingerprint);

        File.SetLastWriteTimeUtc(plugin, DateTime.UtcNow.AddMinutes(-5));
        var touched = check.Run(layout).Fingerprint;
        Assert.NotEqual(first, touched);

        Make("dependencies", "global", "Lib.dll");
        Assert.NotEqual(touched, check.Run(layout).Fingerprint);
    }

    [Fact]
    public async Task Launch_Wait_Never_Throws_For_A_Bad_Working_Directory()
    {
        var task = PrelaunchLoaderCheck.StartForLaunch("\0invalid", 7841, out _);
        Assert.NotNull(await task);
    }

    public void Dispose()
    {
        try { Directory.Delete(_appData, true); }
        catch { /* test cleanup */ }
    }
}
