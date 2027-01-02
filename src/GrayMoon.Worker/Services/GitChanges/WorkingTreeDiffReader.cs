using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using LibGit2Sharp;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Compares the last commit with a file in the folder (<see cref="GitDiffComparison.WorkingTree"/>). A read only: the index is neither
/// read nor refreshed. The read is under a read-only lease that a removal of the folder can take back; a repository inside this one has its own.
/// </summary>
internal static class WorkingTreeDiffReader
{
    private const string UnreadableFile = "The file could not be read now. Another program may be using it.";

    public static GitDiffDocument Read(IRepositoryAccess access, string repoPath, GitDiffRequest request, CancellationToken cancellationToken)
    {
        // Git names a repository inside this one with a slash at the end.
        var path = (request.Path ?? string.Empty).TrimEnd('/');
        try
        {
            GitRevisionReader.RequirePath(repoPath, path);
            if (request.OriginalPath is not null)
                GitRevisionReader.RequirePath(repoPath, request.OriginalPath);
            return RevisionRepository.Read(access, repoPath, cancellationToken, (repository, ct) => Compare(access, repository, repoPath, path, request.OriginalPath, ct));
        }
        catch (GitRevisionReadException ex)
        {
            return new GitDiffDocument { Path = path, Comparison = GitDiffComparison.WorkingTree, State = GitDiffContentState.Error, ErrorMessage = ex.Message, ErrorCode = ex.ErrorCode };
        }
    }

    private static GitDiffDocument Compare(IRepositoryAccess access, Repository repository, string repoPath, string path, string? originalPath, CancellationToken cancellationToken)
    {
        var before = repository.Head.Tip is { } last ? GitRevisionReader.FindFile(last, originalPath ?? path) : null;
        var blob = GitRevisionReader.BlobOf(repository, before);
        var after = Look(access, repoPath, path, before, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (before is null && after is null)
            throw new GitRevisionReadException("The file is neither in the last commit nor in the folder.", errorCode: GitRevisionErrorCodes.FileMissing);

        var document = new GitDiffDocument
        {
            Path = path,
            OriginalPath = originalPath,
            Comparison = GitDiffComparison.WorkingTree,
            State = before is null ? GitDiffContentState.NewFile : after is null ? GitDiffContentState.DeletedFile : GitDiffContentState.Normal,
            OriginalSizeBytes = blob?.Size,
            ModifiedSizeBytes = after?.Size,
            LanguageId = MonacoLanguageMapper.GetLanguageId(path),
            Note = NoteFor(before, after),
        };
        if (blob?.Size > GitRevisionReader.SoftSizeLimitBytes || after?.Size > GitRevisionReader.SoftSizeLimitBytes)
            return document with { State = GitDiffContentState.TooLarge };

        var original = GitRevisionReader.ReadSide(before, blob);
        var content = after is { Kind: GitTreeEntryKind.File } ? ReadFile(after.FullPath, cancellationToken) : null;
        // It can have grown since it was looked at.
        if (after is { Kind: GitTreeEntryKind.File } && content is null)
            return document with { State = GitDiffContentState.TooLarge };
        var modified = content is null ? (State: GitDiffContentState.Normal, Text: after?.Text ?? string.Empty) : GitRevisionReader.TextOf(content);

        if (original.State == GitDiffContentState.Binary || modified.State == GitDiffContentState.Binary)
            return document with { State = GitDiffContentState.Binary };
        if (original.State == GitDiffContentState.UnsupportedEncoding || modified.State == GitDiffContentState.UnsupportedEncoding)
            return document with { State = GitDiffContentState.UnsupportedEncoding };
        if (GitRevisionReader.JsonSizeOf(original.Text) + GitRevisionReader.JsonSizeOf(modified.Text) > GitRevisionReader.MaxDiffJsonBytes)
            return document with { State = GitDiffContentState.TooLarge };

        return document with
        {
            OriginalContent = original.Text,
            ModifiedContent = modified.Text,
            Note = original.Text.StartsWith(GitRevisionReader.LfsPointerPrefix, StringComparison.Ordinal)
                ? "Stored with Git LFS. The last commit has only a pointer to the content."
                : document.Note ?? (before is not null && content is not null && Lines(original.Text) == Lines(modified.Text)
                    ? GitDiffDocument.SameTextNote
                    : null),
        };
    }

    /// <summary>
    /// What is at the path in the folder; null when nothing is. A link that is there now is not followed. Nothing guarantees it for one
    /// that a program with access to the folder puts there between this look and the read of the file.
    /// </summary>
    private static WorkingFile? Look(IRepositoryAccess access, string repoPath, string path, TreeEntry? before, CancellationToken cancellationToken)
    {
        var fullPath = GitRepositoryPathValidator.Validate(repoPath, path).FullPath!;
        // The file itself can be a link: then its text is where it leads, as Git has it, and only the folders above it matter.
        if (new RepositoryPathContainment(repoPath).GetFolderEscapeReason(fullPath) is { } escape)
            throw new GitRevisionReadException(escape);

        var info = new FileInfo(fullPath);
        try
        {
            var attributes = info.Attributes;
            if (attributes == (FileAttributes)(-1))
                return null;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is { } target)
                return new WorkingFile(GitTreeEntryKind.Symlink, fullPath, Text: target.Replace('\\', '/'));
            if (!attributes.HasFlag(FileAttributes.Directory))
                return new WorkingFile(GitTreeEntryKind.File, fullPath, info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitRevisionReadException(UnreadableFile);
        }

        // A file that became a folder is gone; the files in the folder have entries of their own.
        if (before is { TargetType: TreeEntryTargetType.Blob })
            return null;
        try
        {
            // It can be removed on its own, and the lease of the folder around it does not hold that back.
            return RevisionRepository.Read(access, fullPath, cancellationToken, (inner, _) =>
                new WorkingFile(GitTreeEntryKind.Submodule, fullPath, Text: inner.Head.Tip is { } commit ? $"Subproject commit {commit.Sha}\n" : "No commit yet\n"));
        }
        catch (GitRevisionReadException ex) when (ex.IsUnavailable)
        {
            // Git lists the files of a folder one by one, so there was a repository when it was listed, or a file when it was looked at before.
            throw before is null
                ? new GitRevisionReadException("This is a folder, and there is no repository in it.", errorCode: GitRevisionErrorCodes.FileMissing)
                : new GitRevisionReadException("The submodule is not checked out.");
        }
    }

    /// <summary>Null when it is too large. An editor or a build that has the file open does not mind.</summary>
    private static byte[]? ReadFile(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new MemoryStream();
            var part = new byte[81920];
            for (int count; (count = file.Read(part)) > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                content.Write(part, 0, count);
                if (content.Length > GitRevisionReader.SoftSizeLimitBytes)
                    return null;
            }

            return content.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitRevisionReadException(UnreadableFile);
        }
    }

    private static string? NoteFor(TreeEntry? before, WorkingFile? after)
    {
        var kinds = new[] { before is null ? (GitTreeEntryKind?)null : GitRevisionReader.KindOf(before), after?.Kind };
        if (kinds.Contains(GitTreeEntryKind.Submodule))
            return "A repository of its own. Only the commit it is at is part of this one, and not its uncommitted files.";
        return kinds.Contains(GitTreeEntryKind.Symlink) ? "A symbolic link. The text is the path it points to." : null;
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <param name="Text">Of a link or a submodule. A file is read later.</param>
    private sealed record WorkingFile(GitTreeEntryKind Kind, string FullPath, long? Size = null, string? Text = null);
}
