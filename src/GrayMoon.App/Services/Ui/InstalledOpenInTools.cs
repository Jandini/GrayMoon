using GrayMoon.App.Components.Features;

namespace GrayMoon.App.Services.Ui;

/// <summary>
/// Which Open-in tools are installed on this machine. Desktop mode renders the recent-tool
/// buttons on the first paint, before the WebView posts its own detection result.
/// Keep the checks aligned with GrayMoon.Desktop's ToolAvailabilityService.
/// </summary>
internal static class InstalledOpenInTools
{
    private static readonly object Gate = new();
    private static IReadOnlySet<string>? _cached;

    /// <summary>
    /// One check per <see cref="FeatureOpenInTools.All"/> tool that needs an install, keyed by install id.
    /// A CLI counts as installed only when it is on PATH, because Desktop launches it by name. An app opened by a link
    /// counts as installed when Windows has an app for that link.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Func<bool>> Checks = new Dictionary<string, Func<bool>>(StringComparer.Ordinal)
    {
        [FeatureOpenInTools.Cursor] = () => IsOnPath("cursor.cmd", "cursor.exe") || ExistsUnderLocalAppData(@"Programs\cursor\Cursor.exe"),
        ["grokCli"] = () => IsCursorCliOnPath("grokCli", ProcessPath),
        ["cursorCli"] = () => IsCursorCliOnPath("cursorCli", ProcessPath),
        ["claudeApp"] = () => LinkSchemeHandler.IsRegistered("claude"),
        ["codexApp"] = () => LinkSchemeHandler.IsRegistered("codex"),
        [FeatureOpenInTools.ClaudeCli] = () => IsOnPath("claude.cmd", "claude.exe", "claude.ps1"),
        [FeatureOpenInTools.CodexCli] = () => IsOnPath("codex.cmd", "codex.exe", "codex.ps1"),
        [FeatureOpenInTools.VsCode] = () => IsOnPath("code.cmd", "code.exe") || ExistsUnderLocalAppData(@"Programs\Microsoft VS Code\Code.exe"),
        [FeatureOpenInTools.VisualStudio] = FindVisualStudio,
    };

    /// <summary>Install ids of the installed tools. Detected once per process.</summary>
    public static IReadOnlySet<string> Detect()
    {
        lock (Gate)
        {
            return _cached ??= DetectCore();
        }
    }

    private static HashSet<string> DetectCore()
    {
        var installed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (toolId, check) in Checks)
        {
            if (check())
                installed.Add(toolId);
        }

        return installed;
    }

    /// <summary>Whether Grok CLI (<c>grokCli</c>) or Cursor Agent (<c>cursorCli</c>) is in a folder of <paramref name="path"/>. Each counts only for itself.</summary>
    internal static bool IsCursorCliOnPath(string installId, string? path) => installId switch
    {
        "grokCli" => IsOnPath(path, ["grok.cmd", "grok.exe"]),
        "cursorCli" => IsOnPath(path, ["cursor-agent.cmd", "cursor-agent.exe"]),
        _ => throw new ArgumentOutOfRangeException(nameof(installId), installId, "Not a command line of Cursor."),
    };

    private static bool IsOnPath(params string[] fileNames) => IsOnPath(ProcessPath, fileNames);

    private static string? ProcessPath => Environment.GetEnvironmentVariable("PATH");

    private static bool IsOnPath(string? path, string[] fileNames)
    {
        try
        {
            foreach (var dir in (path ?? string.Empty).Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                foreach (var fileName in fileNames)
                {
                    if (File.Exists(Path.Combine(dir.Trim().Trim('"'), fileName)))
                        return true;
                }
            }
        }
        catch
        {
            // Best-effort detection only.
        }

        return false;
    }

    private static bool ExistsUnderLocalAppData(string relativePath)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return !string.IsNullOrEmpty(localAppData) && File.Exists(Path.Combine(localAppData, relativePath));
        }
        catch
        {
            return false;
        }
    }

    private static bool FindVisualStudio()
    {
        try
        {
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var vswhere = Path.Combine(programFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (File.Exists(vswhere))
                return true;

            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         programFilesX86
                     })
            {
                var vsRoot = Path.Combine(root, "Microsoft Visual Studio");
                if (Directory.Exists(vsRoot) &&
                    Directory.EnumerateFiles(vsRoot, "devenv.exe", SearchOption.AllDirectories).Any())
                {
                    return true;
                }
            }
        }
        catch
        {
            // Best-effort detection only.
        }

        return false;
    }
}
