using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Abstractions;

/// <summary>A read of Git history that could not be answered, with the reason a person can read.</summary>
/// <param name="isUnavailable">Trying again does not help: the repository is not there, or Git on this computer is too old.</param>
/// <param name="errorCode">One of <see cref="GitRevisionErrorCodes"/>; null when the message is all there is to say.</param>
public sealed class GitRevisionReadException(string message, bool isUnavailable = false, string? errorCode = null) : Exception(message)
{
    public bool IsUnavailable { get; } = isUnavailable;
    public string? ErrorCode { get; } = errorCode;
}

/// <summary>
/// Reads commits, trees and file contents by commit id. It never fetches, checks out, or reads the working tree or the
/// index, so an answer about a commit is the same whatever happens in the checkout. Every id is a full commit id; a ref
/// name is refused.
/// </summary>
public interface IGitRevisionReader
{
    /// <summary>One page of the commits that belong to the checkout. See <see cref="GitBranchHistory"/>.</summary>
    Task<GitBranchHistory> GetBranchHistoryAsync(string repoPath, GitBranchHistoryRequest request, CancellationToken cancellationToken);

    /// <param name="fromSha">Null compares with the empty tree.</param>
    Task<GitRevisionComparison> CompareAsync(string repoPath, string? fromSha, string toSha, int offset, CancellationToken cancellationToken);

    /// <param name="fromSha">Null means the file has no old side.</param>
    /// <param name="originalPath">Path on the old side when it differs (a rename or a copy).</param>
    Task<GitRevisionFileDiff> GetFileDiffAsync(string repoPath, string? fromSha, string toSha, string path, string? originalPath, CancellationToken cancellationToken);

    /// <param name="folderPath">Null or empty for the root.</param>
    Task<GitRevisionTreePage> GetTreeAsync(string repoPath, string sha, string? folderPath, int offset, CancellationToken cancellationToken);

    /// <summary>The bytes of one file in the tree of a commit.</summary>
    Task<byte[]> GetFileBytesAsync(string repoPath, string sha, string path, long maxBytes, CancellationToken cancellationToken);
}
