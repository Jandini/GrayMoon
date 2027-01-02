namespace GrayMoon.Common.Git;

/// <summary>What the App has to tell apart when a read of a file or of a commit fails. Every other failure has only its message.</summary>
public static class GitRevisionErrorCodes
{
    /// <summary>The repository has no commit with the id: it never had it, or the commit was cleaned up after a rewrite.</summary>
    public const string CommitMissing = "CommitMissing";

    /// <summary>The commit is there, or the folder, and it has no file at the path. A read that failed never says this.</summary>
    public const string FileMissing = "FileMissing";
}
