// Enhanced LocalAdmin fork.
// Licensed under The MIT License (see repository LICENSE file).

using System;

namespace LocalAdmin.V2.Core.Health;

internal enum LoaderGuardMarkerKind : byte
{
    Active,
    SkippedDirectory,
    Duplicate,
    Fatal,
    Enabling,
    PluginFailed,
    Quarantined,
    SafeMode
}

/// <param name="Detail">The text after the marker keyword, trimmed.</param>
/// <param name="FileName">The plugin DLL file name for ENABLING, PLUGIN-FAILED and QUARANTINED.</param>
/// <param name="Stage">load, instantiate or enable for PLUGIN-FAILED.</param>
internal sealed record LoaderGuardMarker(LoaderGuardMarkerKind Kind, string Detail, string? FileName = null, string? Stage = null);

/// <summary>
/// Parses the markers the patched LabAPI loader writes to the game console. The token
/// <c>[LoaderGuard]</c> sits inside the log message, so LabAPI's own prefixes (for example
/// <c>[ERROR] [LabApi] [LOADER]</c>) and colour codes may precede it. Contract:
/// <c>ACTIVE &lt;guardVersion&gt;</c>, <c>SKIPPED-DIR &lt;path&gt; (&lt;Type&gt;: &lt;message&gt;)</c>,
/// <c>DUPLICATE &lt;assembly&gt; &lt;skippedPath&gt; kept &lt;keptPath&gt;</c>, <c>FATAL &lt;message&gt;</c>,
/// <c>ENABLING &lt;fileName&gt; &lt;path&gt;</c>,
/// <c>PLUGIN-FAILED &lt;fileName&gt; &lt;path&gt; &lt;load|instantiate|enable&gt; (&lt;Type&gt;: &lt;message&gt;)</c>,
/// <c>QUARANTINED &lt;fileName&gt; &lt;path&gt;</c> and <c>SAFE-MODE</c>.
/// </summary>
internal static class LoaderGuardMarkers
{
    internal const string Token = "[LoaderGuard]";

    internal static bool TryParse(string? line, out LoaderGuardMarker? marker)
    {
        marker = null;
        if (string.IsNullOrEmpty(line))
            return false;

        var index = line.IndexOf(Token, StringComparison.Ordinal);
        if (index < 0)
            return false;

        var rest = line.AsSpan(index + Token.Length).TrimStart();
        var keywordEnd = rest.IndexOfAny(' ', '\t');
        var keyword = (keywordEnd < 0 ? rest : rest[..keywordEnd]).ToString();
        var detail = keywordEnd < 0 ? string.Empty : rest[(keywordEnd + 1)..].Trim().ToString();

        switch (keyword)
        {
            case "ACTIVE":
                marker = new(LoaderGuardMarkerKind.Active, Bound(detail));
                return true;
            case "SKIPPED-DIR":
                marker = new(LoaderGuardMarkerKind.SkippedDirectory, Bound(detail));
                return true;
            case "DUPLICATE":
                marker = new(LoaderGuardMarkerKind.Duplicate, Bound(detail));
                return true;
            case "FATAL":
                marker = new(LoaderGuardMarkerKind.Fatal, Bound(detail));
                return true;
            case "SAFE-MODE":
                marker = new(LoaderGuardMarkerKind.SafeMode, Bound(detail));
                return true;
            case "ENABLING" or "QUARANTINED":
            {
                var fileName = LeadingDllName(detail, out _);
                if (fileName == null)
                    return false;
                marker = new(keyword == "ENABLING" ? LoaderGuardMarkerKind.Enabling : LoaderGuardMarkerKind.Quarantined,
                    Bound(detail), fileName);
                return true;
            }
            case "PLUGIN-FAILED":
            {
                var fileName = LeadingDllName(detail, out var afterName);
                if (fileName == null)
                    return false;
                marker = new(LoaderGuardMarkerKind.PluginFailed, Bound(detail), fileName, FailureStage(afterName));
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// The plugin file name that starts <paramref name="detail"/>: the shortest run of tokens
    /// ending in <c>.dll</c>, so a file name with spaces still parses.
    /// </summary>
    private static string? LeadingDllName(string detail, out string remainder)
    {
        remainder = string.Empty;
        var search = 0;
        while (true)
        {
            var dll = detail.IndexOf(".dll", search, StringComparison.OrdinalIgnoreCase);
            if (dll < 0)
                return null;
            var end = dll + 4;
            if (end == detail.Length || char.IsWhiteSpace(detail[end]))
            {
                remainder = detail[end..].Trim();
                var name = detail[..end].Trim();
                return name.Length == 0 ? null : name;
            }
            search = end;
        }
    }

    private static string? FailureStage(string afterName)
    {
        // "<path> <stage> (<Type>: <message>)": the stage is the last word before the exception.
        var paren = afterName.IndexOf(" (", StringComparison.Ordinal);
        var head = (paren < 0 ? afterName : afterName[..paren]).TrimEnd();
        var space = head.LastIndexOf(' ');
        var stage = space < 0 ? head : head[(space + 1)..];
        return stage is "load" or "instantiate" or "enable" ? stage : null;
    }

    /// <summary>The file name part of a path written with either separator.</summary>
    internal static string FileNameOf(string path)
    {
        var trimmed = path.Trim().Trim('\'', '"');
        var slash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        return slash < 0 ? trimmed : trimmed[(slash + 1)..];
    }

    internal static string Bound(string text, int maxLength = 400) =>
        text.Length <= maxLength ? text : text[..(maxLength - 3)] + "...";
}
