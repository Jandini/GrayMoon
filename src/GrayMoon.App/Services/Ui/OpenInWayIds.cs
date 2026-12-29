namespace GrayMoon.App.Services.Ui;

/// <summary>
/// The ways an Open-in button can open an AI agent, as Settings stores them under
/// <see cref="Repositories.AppSettingRepository.OpenAgentInAppKey"/>.
/// </summary>
public static class OpenInWayIds
{
    /// <summary>The command line. For Cursor this is Grok CLI.</summary>
    public const string Cli = "cli";

    /// <summary>Cursor Agent, the second command line of Cursor.</summary>
    public const string CursorAgent = "cursorAgent";

    /// <summary>The Windows app.</summary>
    public const string App = "app";

    /// <summary>
    /// The way a stored value names, or null when there is no saved choice. The key held a boolean before it held a way:
    /// <c>true</c> is the Windows app, and <c>false</c> was also written for a choice nobody made, so it is none.
    /// </summary>
    public static string? FromStored(string? value) => value switch
    {
        Cli or CursorAgent or App => value,
        "true" => App,
        _ => null,
    };
}
