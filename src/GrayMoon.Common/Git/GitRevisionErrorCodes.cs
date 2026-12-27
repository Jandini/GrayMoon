namespace GrayMoon.Common.Git;

/// <summary>What the App has to tell apart when a read of a commit fails. Every other failure has only its message.</summary>
public static class GitRevisionErrorCodes
{
    /// <summary>The repository has no commit with the id: it never had it, or the commit was cleaned up after a rewrite.</summary>
    public const string CommitMissing = "CommitMissing";
}
