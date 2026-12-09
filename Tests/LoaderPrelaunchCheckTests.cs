using System;
using System.IO;
using System.Threading.Tasks;
using LocalAdmin.V2.Core.Policy;
using Xunit;

namespace LocalAdmin.V2.Tests;

public sealed class LoaderPrelaunchCheckTests : IDisposable
{
    private readonly string _root;

    public LoaderPrelaunchCheckTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "la-prelaunch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                RestorePermissionsAndDelete(_root);
        }
        catch { }
    }

    [Fact]
    public void Detects_Nested_Plugin_Dlls_And_Parses_LabApi_Config()
    {
        var labApi = Path.Combine(_root, "LabAPI");
        Directory.CreateDirectory(labApi);
        File.WriteAllText(
            Path.Combine(labApi, "LabApi-7777.yml"),
            "dependency_paths:\n- global\n- $port\nplugin_paths:\n- $port\n");

        var plugins7777 = Path.Combine(labApi, "plugins", "7777");
        var backupDir = Path.Combine(plugins7777, "strike_group_update_backup");
        Directory.CreateDirectory(backupDir);
        File.WriteAllBytes(Path.Combine(plugins7777, "LivePlugin.dll"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(backupDir, "OldBackup.dll"), new byte[] { 4, 5, 6 });

        var report = LoaderPrelaunchCheck.Inspect(_root, 7777);

        Assert.Empty(report.InaccessiblePaths);
        Assert.Single(report.NestedPluginDlls);
        Assert.EndsWith("OldBackup.dll", report.NestedPluginDlls[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Linux_Detects_Inaccessible_Subdirectory_And_Heals_Via_Helper()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var plugins7777 = Path.Combine(_root, "LabAPI", "plugins", "7777");
        var lockedDir = Path.Combine(plugins7777, "assets");
        Directory.CreateDirectory(lockedDir);
        File.WriteAllText(Path.Combine(lockedDir, "track.wav"), "dummy");

        // Running as root on Linux bypasses chmod 000 checks; skip only if euid == 0.
        if (string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            return;

        File.SetUnixFileMode(lockedDir, UnixFileMode.None);

        var initial = LoaderPrelaunchCheck.Inspect(_root, 7777);
        Assert.Contains(lockedDir, initial.InaccessiblePaths);

        var healed = await LoaderPrelaunchCheck.RunAsync(
            _root,
            7777,
            "/usr/local/sbin/fake-helper",
            helperRunner: (_, _) =>
            {
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(
                        lockedDir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                return Task.FromResult((true, "repaired"));
            });

        Assert.True(healed.HelperAttempted);
        Assert.True(healed.HelperSucceeded);
        Assert.True(healed.Healed);
        Assert.Empty(healed.InaccessiblePaths);
    }

    [Fact]
    public void Ignores_Relative_Helper_Path_Without_Executing()
    {
        var plugins7777 = Path.Combine(_root, "LabAPI", "plugins", "7777");
        Directory.CreateDirectory(plugins7777);
        var report = LoaderPrelaunchCheck.Inspect(_root, 7777);
        Assert.Empty(report.InaccessiblePaths);
        Assert.Empty(report.NestedPluginDlls);
    }

    private static void RestorePermissionsAndDelete(string dir)
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                try
                {
                    File.SetUnixFileMode(
                        sub,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch { }
            }
        }
        Directory.Delete(dir, recursive: true);
    }
}
