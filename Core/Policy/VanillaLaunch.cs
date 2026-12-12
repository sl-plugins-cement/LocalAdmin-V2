using System;
using System.IO;

namespace LocalAdmin.V2.Core.Policy;

// The loader reads this port's config once and serializes it back before loading
// assemblies. Preserve the original file itself (including its ACL), not a YAML copy.
internal sealed class VanillaLaunch
{
    private const string EmptyPaths = "dependency_paths: []\nplugin_paths: []\nload_unsupported_plugins: false\n";
    private const string Reserialized = """
        # List of dependency paths relative to the Dependencies folder to load from. Use $port to load from the server port's folder.
        dependency_paths: []
        # List of plugin paths relative to the Plugins folder to load from. Use $port to load from the server port's folder.
        plugin_paths: []
        # Whether to allow loading plugins even if they were built for a different major version of LabAPI.
        load_unsupported_plugins: false
        """;
    private readonly string _path;
    private readonly string _backup;

    internal VanillaLaunch(string root, ushort port)
    {
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException("child_startup_labapi_root must be an absolute LabAPI directory.");
        _path = Path.Combine(root, $"LabApi-{port}.yml");
        _backup = _path + ".localadmin-original";
    }

    internal void Prepare()
    {
        if (File.Exists(_backup) || File.GetAttributes(_path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Refusing to replace {_path} with a pending backup or file link.");

        string staging = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(staging, EmptyPaths);
            File.Replace(staging, _path, _backup);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    // Also run before resuming a managed activation, in case LocalAdmin itself
    // died between the swap and readiness. Never treat arbitrary YAML as ours.
    internal bool Restore()
    {
        if (!File.Exists(_backup))
            return false;
        if (!IsOurConfig(_path) || File.GetAttributes(_backup).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"LabAPI config changed during recovery. Left it untouched. Inspect {_backup}.");

        // Keep an edit racing the final rename recoverable as well.
        string replaced = _path + ".replaced-" + Guid.NewGuid().ToString("N");
        File.Replace(_backup, _path, replaced);
        if (!IsOurConfig(replaced))
            throw new IOException($"A concurrent LabAPI edit was preserved at {replaced}.");
        File.Delete(replaced);
        return true;
    }

    private static bool IsOurConfig(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            return false;
        string text = File.ReadAllText(path).ReplaceLineEndings("\n").TrimEnd('\n');
        return text == EmptyPaths.TrimEnd('\n') || text == Reserialized.ReplaceLineEndings("\n");
    }
}
