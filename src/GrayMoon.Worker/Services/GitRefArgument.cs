namespace GrayMoon.Worker.Services;

/// <summary>
/// Decides whether a branch, tag or remote-tracking name may be put into a git command line. A name that is not
/// safe could be read by git as an option (<c>--force</c>), as a refspec (<c>:main</c> deletes, <c>+main</c> forces)
/// or as a revision expression, so every <see cref="GitService"/> method refuses it before git is started.
/// Stricter than <c>git check-ref-format</c> on purpose; a name git itself would reject is refused here too.
/// </summary>
public static class GitRefArgument
{
    public static bool IsSafe(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 255)
            return false;
        if (name[0] is '-' or '+' or '/' or '.' || name[^1] is '/' or '.')
            return false;
        if (name.Contains("..", StringComparison.Ordinal) || name.Contains("//", StringComparison.Ordinal)
            || name.Contains("@{", StringComparison.Ordinal) || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var c in name)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c)
                || c is ':' or '~' or '^' or '?' or '*' or '[' or '\\' or '"' or '\'' or '`')
                return false;
        }

        return true;
    }

    /// <summary>A full SHA-1 or SHA-256 commit id: no name, abbreviation, option or empty text that git could read as something else.</summary>
    public static bool IsFullCommitId(string? value) => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    public static string NotValidMessage(string? value) => $"'{value}' is not a valid branch name.";
}
