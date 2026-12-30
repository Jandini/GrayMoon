namespace GrayMoon.Common.Git;

/// <summary>
/// The one rule for a repository name that is used as a folder below a Workspace. The Worker refuses every other name
/// before it builds a path, and the App before it writes the name of a definition into .gitignore or codegraph.json.
/// </summary>
public static class RepositoryFolderName
{
    // The Windows set on every OS, so a name is judged the same on every computer.
    private static readonly char[] InvalidChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// Null when <paramref name="repositoryName"/> is one safe folder name; otherwise why it is refused. Refused:
    /// empty, "." and "..", a separator or drive colon, a rooted path, control and wildcard characters, a leading
    /// space, and a trailing dot or space (Windows drops those, so the folder used would not be the one named).
    /// </summary>
    public static string? GetRejection(string? repositoryName)
    {
        if (string.IsNullOrWhiteSpace(repositoryName))
            return "Repository name is empty.";
        if (repositoryName is "." or ".."
            || repositoryName.IndexOfAny(InvalidChars) >= 0
            || repositoryName.Any(char.IsControl)
            || Path.IsPathRooted(repositoryName)
            || repositoryName[0] == ' '
            || repositoryName[^1] is '.' or ' ')
        {
            return "Repository name is not a valid folder name.";
        }

        return null;
    }
}
