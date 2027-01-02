using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    /// <summary>The copy button of a tree row: File rows copy their own full path, Folder/Repository/Section
    /// rows copy every contained file's full path as multiline text. Always computed from the full
    /// underlying <see cref="_view"/>, so a collapsed folder never changes what gets copied. While there is a text
    /// in the search, only the paths that it found are copied - like the other buttons of the row.</summary>
    private async Task CopyPathAsync(GitChangesTreeRow row)
    {
        if (_workspace == null || _treeContextId is not { } contextId)
        {
            return;
        }

        List<(string RepositoryName, string Path)>? foundEntries = null;
        if (IsSearched && row.Kind != GitChangesTreeRowKind.File && !row.IsDirectoryEntry)
        {
            // Those of the click: what follows waits. The button is off while this is not known, but a click can be on its way.
            if (FoundFiles is not { } found)
                return;
            foundEntries = EntriesBelow(row, found);
        }

        // A path is copied only for a repository the context has: any other one has no folder there.
        HashSet<string> memberNames;
        try
        {
            await using var db = await DbContextFactory.CreateDbContextAsync();
            if (row.Kind != GitChangesTreeRowKind.Section
                && await FeatureMembership.RefusalByLinkAsync(db, contextId, row.WorkspaceRepositoryId, CancellationToken.None) is { } refusal)
            {
                ToastService.ShowError(refusal.Message);
                return;
            }

            memberNames = await FeatureMembership.MemberNamesAsync(db, contextId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to read which repositories context {ContextId} has", contextId.Value);
            ToastService.ShowError("Could not read the paths to copy.");
            return;
        }

        string root;
        string folderName;
        string? workspaceRepositoryName;
        try
        {
            var workerArgs = await PathResolver.GetWorkerArgsAsync(contextId);
            root = workerArgs.WorkspaceRoot;
            folderName = workerArgs.WorkspaceFolderName;
            workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        }
        catch (Exception)
        {
            ToastService.ShowError("Workspace root is not configured.");
            return;
        }

        if (string.IsNullOrWhiteSpace(root))
        {
            ToastService.ShowError("Workspace root is not configured.");
            return;
        }

        if (row.Kind == GitChangesTreeRowKind.File)
        {
            var path = BuildAbsoluteFilePath(root, folderName, row.RepositoryName!, workspaceRepositoryName, row.FilePath!);
            await CopyToClipboardAsync(path, "Path copied to the clipboard");
            return;
        }

        List<(string RepositoryName, string Path)> entries;
        try
        {
            entries = (foundEntries ?? await GetContainedFileEntriesAsync(row, contextId)).Where(e => memberNames.Contains(e.RepositoryName)).ToList();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to gather Git Changes paths to copy for workspace {WorkspaceId}", WorkspaceId);
            ToastService.ShowError("Could not read the paths to copy.");
            return;
        }

        if (entries.Count == 0)
        {
            ToastService.Show("No files to copy.");
            return;
        }

        var text = string.Join('\n', entries.Select(e => BuildAbsoluteFilePath(root, folderName, e.RepositoryName, workspaceRepositoryName, e.Path)));
        await CopyToClipboardAsync(text, $"{entries.Count} path{(entries.Count == 1 ? string.Empty : "s")} copied to the clipboard");
    }

    /// <summary>The copy button in the list of a commit: paths in the repository.</summary>
    private Task CopyPathAsync(CommitListSource files, GitChangesTreeRow row) => files.PathsOf(row) is { Count: > 0 } paths
        ? CopyToClipboardAsync(string.Join('\n', paths), paths.Count == 1 ? "Path copied to the clipboard" : $"{paths.Count} paths copied to the clipboard")
        : Task.CompletedTask;

    private async Task CopyToClipboardAsync(string text, string successMessage)
    {
        try
        {
            await Js.InvokeVoidAsync("navigator.clipboard.writeText", text);
            ToastService.Show(successMessage);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Clipboard copy failed for Git Changes path(s)");
            ToastService.ShowError("Could not copy to clipboard.");
        }
    }

    /// <summary>
    /// Full-mode: reads the in-circuit view. Summary mode: the circuit holds no entries, so the paths come from
    /// Layer B (SQLite) for the row's section/repository/folder prefix and are discarded after copying.
    /// </summary>
    private async Task<List<(string RepositoryName, string Path)>> GetContainedFileEntriesAsync(GitChangesTreeRow row, WorkspaceFeatureContextId contextId)
    {
        if (_hydrationMode != GitChangesHydrationMode.Summary
            || _view == null
            || _treeContextId != contextId)
        {
            return GetContainedFileEntries(row);
        }

        var result = new List<(string RepositoryName, string Path)>();
        IEnumerable<WorkspaceGitChangesRepositoryView> repos = row.Kind switch
        {
            GitChangesTreeRowKind.Section => _view.Repositories.OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase),
            _ => _view.Repositories.Where(r => r.WorkspaceRepositoryId == row.WorkspaceRepositoryId),
        };
        var prefix = row.Kind == GitChangesTreeRowKind.Folder
            ? GitChangesTreeBuilder.FolderRelativePathOf(row)
            : string.Empty;

        foreach (var repo in repos)
        {
            if ((row.IsStagedSection ? repo.StagedCount : repo.ChangedCount) <= 0)
                continue;

            var paths = await ReadService.GetEntryPathsAsync(
                WorkspaceId, contextId, repo.WorkspaceRepositoryId, row.IsStagedSection, prefix, CancellationToken.None);
            foreach (var path in paths)
                result.Add((repo.RepositoryName, path));
        }

        return result;
    }

    /// <summary>Gathers every File change contained under a Folder/Repository/Section row from the full
    /// underlying view (not the rendered/collapsed rows), so collapsed subtrees never affect what gets copied.</summary>
    private List<(string RepositoryName, string Path)> GetContainedFileEntries(GitChangesTreeRow row)
    {
        var result = new List<(string RepositoryName, string Path)>();
        if (_view == null)
        {
            return result;
        }

        switch (row.Kind)
        {
            case GitChangesTreeRowKind.Section:
                foreach (var repo in _view.Repositories.OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase))
                {
                    AppendRepoEntries(result, repo, row.IsStagedSection);
                }

                break;

            case GitChangesTreeRowKind.Repository:
            {
                var repo = _view.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == row.WorkspaceRepositoryId);
                if (repo != null)
                {
                    AppendRepoEntries(result, repo, row.IsStagedSection);
                }

                break;
            }

            case GitChangesTreeRowKind.Folder:
            {
                var repo = _view.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == row.WorkspaceRepositoryId);
                if (repo == null)
                {
                    break;
                }

                var prefix = GitChangesTreeBuilder.FolderRelativePathOf(row) + "/";
                var entries = repo.Changes
                    .Where(c => row.IsStagedSection ? c.IsStaged : c.IsChanged)
                    .Where(c => c.Path.StartsWith(prefix, StringComparison.Ordinal))
                    .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries)
                {
                    result.Add((repo.RepositoryName, entry.Path));
                }

                break;
            }
        }

        return result;
    }

    private static void AppendRepoEntries(List<(string RepositoryName, string Path)> result, WorkspaceGitChangesRepositoryView repo, bool isStagedSection)
    {
        var entries = repo.Changes
            .Where(c => isStagedSection ? c.IsStaged : c.IsChanged)
            .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            result.Add((repo.RepositoryName, entry.Path));
        }
    }

    /// <summary>Builds an absolute path with backslashes always, regardless of the App container's OS -
    /// GrayMoon workspaces only ever exist on Windows machines (the Worker's host), and the App itself
    /// never touches the local filesystem so <see cref="Path.Combine"/> (which would use the container's
    /// separator) must not be used here. A Workspace-role repository's working tree is the workspace
    /// folder itself, so its name is not a child directory.</summary>
    internal static string BuildAbsoluteFilePath(
        string root,
        string workspaceName,
        string repositoryName,
        string? workspaceRepositoryName,
        string relativePath)
    {
        var normalizedRoot = root.TrimEnd('\\', '/');
        var normalizedRelative = relativePath.Replace('/', '\\');
        var workspacePath = $"{normalizedRoot}\\{workspaceName}";
        if (IsWorkspaceRepository(repositoryName, workspaceRepositoryName))
            return $"{workspacePath}\\{normalizedRelative}";

        return $"{workspacePath}\\{repositoryName}\\{normalizedRelative}";
    }

    private static bool IsWorkspaceRepository(string repositoryName, string? workspaceRepositoryName)
        => !string.IsNullOrWhiteSpace(workspaceRepositoryName)
           && string.Equals(repositoryName, workspaceRepositoryName, StringComparison.OrdinalIgnoreCase);
}
