using System.Runtime.InteropServices;

namespace GrayMoon.App.Services.Ui;

/// <summary>
/// Whether an app on this machine opens links of a scheme (claude://, codex://). Windows is asked instead of reading
/// HKCU\Software\Classes: a Store app registers no command there. A classic app can
/// leave its key behind when it is removed, so its executable must also exist.
/// GrayMoon.Desktop has the same check (its LinkSchemeHandler), duplicated by design.
/// </summary>
internal static class LinkSchemeHandler
{
    private const uint IgnoreUnknown = 0x400; // ASSOCF_INIT_IGNOREUNKNOWN
    private const uint IsProtocol = 0x1000; // ASSOCF_IS_PROTOCOL
    private const int Executable = 2; // ASSOCSTR_EXECUTABLE: a classic desktop app
    private const int AppId = 21; // ASSOCSTR_APPID: a packaged (Store) app

    public static bool IsRegistered(string scheme) =>
        OperatingSystem.IsWindows() && (Query(scheme, AppId) is not null || File.Exists(Query(scheme, Executable)));

    private static string? Query(string scheme, int kind)
    {
        // With no buffer the call answers with the needed length, including the terminating null, or an error.
        uint length = 0;
        if (AssocQueryString(IgnoreUnknown | IsProtocol, kind, scheme, null, null, ref length) < 0 || length <= 1)
            return null;

        var value = new char[length];
        return AssocQueryString(IgnoreUnknown | IsProtocol, kind, scheme, null, value, ref length) == 0
            ? new string(value).TrimEnd('\0')
            : null;
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryString(uint flags, int kind, string association, string? extra, [Out] char[]? output, ref uint length);
}
