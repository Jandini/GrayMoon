using GrayMoon.App.Services;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// Links of the markdown Preview that point at another markdown file of the same repository: the Preview
/// shows that file and keeps a way back. A linked file that is a change is selected like a click on its row;
/// any other file is shown as it is on disk.
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    /// <summary>A file the Preview has shown. The section is the one its change was shown from, or was looked up in first.</summary>
    private sealed record MarkdownPreviewLocation(int WorkspaceRepositoryId, string FilePath, bool IsStagedSection);

    /// <summary>A linked file that is not a change, shown as it is on disk.</summary>
    private sealed record LinkedMarkdownDocument(MarkdownPreviewLocation Location, string Content);

    /// <summary>The files the user came from, most recent on top. Cleared when a file is chosen in the tree.</summary>
    private readonly Stack<MarkdownPreviewLocation> _mdBackStack = new();

    private LinkedMarkdownDocument? _linkedDocument;

    /// <summary>Heading to scroll to when the diff that is loading for a followed link is shown.</summary>
    private string? _pendingMdHeading;

    private int _mdLinkRequestVersion;

    private bool CanGoBackInPreview => _mdBackStack.Count > 0;

    /// <summary>Repository-relative path of the file the Preview shows.</summary>
    private string? MarkdownPreviewFilePath => _linkedDocument?.Location.FilePath ?? _selectedRow?.FilePath;

    private MarkdownPreviewLocation? CurrentPreviewLocation =>
        _linkedDocument is { } linked
            ? linked.Location
            : _selectedRow is { Kind: GitChangesTreeRowKind.File, FilePath: { } path } row
                ? new MarkdownPreviewLocation(row.WorkspaceRepositoryId, path, row.IsStagedSection)
                : null;

    /// <summary>Drops the linked document and, unless a link is being followed, the way back.</summary>
    private void ResetMarkdownLinkState(bool keepHistory)
    {
        _linkedDocument = null;
        _pendingMdHeading = null;
        _mdLinkRequestVersion++;
        if (!keepHistory)
        {
            _mdBackStack.Clear();
        }
    }

    /// <summary>A link to a file was clicked in the Preview, in the document or in a diagram.</summary>
    private async Task OpenMarkdownLinkAsync(string href)
    {
        if (_disposed || CurrentPreviewLocation is not { } current)
        {
            return;
        }

        var target = MarkdownLinkResolver.Resolve(current.FilePath, href);
        switch (target.Kind)
        {
            case MarkdownLinkKind.Markdown:
                break;
            case MarkdownLinkKind.Heading:
                if (target.Fragment is { } heading && _markdownViewerRef != null)
                {
                    await _markdownViewerRef.ScrollToHeadingAsync(heading);
                }

                return;
            case MarkdownLinkKind.NotMarkdown:
                ToastService.Show($"{target.FilePath} is not a markdown file, so it does not open in the Preview.");
                return;
            case MarkdownLinkKind.OutsideRepository:
                ToastService.Show("The link points outside the repository.");
                return;
            default:
                return;
        }

        var path = target.FilePath!;
        if (string.Equals(path, current.FilePath, StringComparison.Ordinal))
        {
            // A link to the file that is already shown only moves to its heading.
            if (target.Fragment is { } heading && _markdownViewerRef != null)
            {
                await _markdownViewerRef.ScrollToHeadingAsync(heading);
            }

            return;
        }

        try
        {
            await ShowPreviewLocationAsync(
                current with { FilePath = path }, target.Fragment, requireOnDisk: true, cameFrom: current);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to open the linked markdown file {Path}", path);
            ToastService.ShowError(ex is GrayMoon.Application.Features.RepositoryNotInFeatureException ? ex.Message : $"Could not open {path}.");
        }
    }

    /// <summary>The Back button of the preview header: shows the file the user came from.</summary>
    private async Task GoBackInPreviewAsync()
    {
        if (_disposed || !_mdBackStack.TryPop(out var previous))
        {
            return;
        }

        try
        {
            // The file the user came from was shown as a change even when it is not on disk (a deleted file).
            await ShowPreviewLocationAsync(previous, heading: null, requireOnDisk: false, cameFrom: null);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to go back to the markdown file {Path}", previous.FilePath);
            ToastService.ShowError(ex is GrayMoon.Application.Features.RepositoryNotInFeatureException ? ex.Message : $"Could not open {previous.FilePath}.");
        }

        StateHasChanged();
    }

    /// <summary>
    /// Shows a file in the Preview. Nothing changes when it cannot be shown; the reason is reported.
    /// </summary>
    /// <param name="location">The file, and the section its change is looked up in first.</param>
    /// <param name="heading">Heading to scroll to; null for the top.</param>
    /// <param name="requireOnDisk">A followed link opens only a file that exists on disk, also when it is a change.</param>
    /// <param name="cameFrom">The file to go back to; null when going back.</param>
    private async Task ShowPreviewLocationAsync(
        MarkdownPreviewLocation location, string? heading, bool requireOnDisk, MarkdownPreviewLocation? cameFrom)
    {
        var diffVersion = _diffRequestVersion;
        var linkVersion = ++_mdLinkRequestVersion;
        var contextId = RequireSelectedContextId();
        // A file chosen in the tree, a newer link, or another context wins over this one.
        bool Superseded() => _disposed || !IsTreeOfShownContext || diffVersion != _diffRequestVersion || linkVersion != _mdLinkRequestVersion;

        var changeSection = await FindChangeSectionAsync(location);
        if (Superseded())
        {
            return;
        }

        string? content = null;
        if (changeSection is null || requireOnDisk)
        {
            var resolved = await ResolveRepositoryAsync(contextId, location.WorkspaceRepositoryId);
            if (Superseded())
            {
                return;
            }

            if (resolved is not { } repo)
            {
                ToastService.ShowError("Repository not found or workspace root is not configured.");
                return;
            }

            GitChangesFileTextResult file;
            using (TerminalSinkContext.Suppress())
            {
                // File content, not a command log (see LoadDiffAsync).
                file = await WorkerClient.GetFileTextAsync(
                    repo.Root, repo.WorkspaceName, repo.RepositoryName, repo.WorkspaceRepositoryName,
                    location.FilePath, CancellationToken.None);
            }

            if (Superseded())
            {
                return;
            }

            if (!file.Success)
            {
                ToastService.Show(file.ErrorMessage ?? $"Could not read {location.FilePath}.");
                return;
            }

            content = file.Content ?? string.Empty;
        }

        if (changeSection is { } isStagedSection)
        {
            var row = await FindOrBuildChangeRowAsync(location with { IsStagedSection = isStagedSection });
            if (Superseded())
            {
                return;
            }

            if (row is null)
            {
                ToastService.ShowError($"Could not open the change of {location.FilePath}.");
                return;
            }

            if (cameFrom != null)
            {
                _mdBackStack.Push(cameFrom);
            }

            _multiSelectedKeys.Clear();
            _multiSelectAnchorKey = row.Key;
            _selectedRow = row;
            RememberSelection(row);
            _scrollSelectionIntoViewPending = true;
            _scrollSelectionAttempts = 0;
            await LoadDiffAsync(row, DiffLanding.Default, followedLink: true, heading);
            return;
        }

        if (cameFrom != null)
        {
            _mdBackStack.Push(cameFrom);
        }

        _linkedDocument = new LinkedMarkdownDocument(location, content!);
        await PushLinkedDocumentAsync(heading);
    }

    /// <summary>
    /// The section the file is a change in: the section of <paramref name="location"/> when it is a change there,
    /// otherwise the other one. Null when the file is not a change.
    /// </summary>
    private async Task<bool?> FindChangeSectionAsync(MarkdownPreviewLocation location)
    {
        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == location.WorkspaceRepositoryId);
        if (repo is null)
        {
            return null;
        }

        if (_hydrationMode == GitChangesHydrationMode.Full)
        {
            var entry = repo.Changes.FirstOrDefault(c => c.Path == location.FilePath);
            if (entry is null)
            {
                return null;
            }

            if (location.IsStagedSection ? entry.IsStaged : entry.IsChanged)
            {
                return location.IsStagedSection;
            }

            return (location.IsStagedSection ? entry.IsChanged : entry.IsStaged) ? !location.IsStagedSection : null;
        }

        if (_treeContextId is not { } contextId)
        {
            return null;
        }

        // Large inventories are not held in the circuit: one indexed lookup per section.
        foreach (var isStagedSection in new[] { location.IsStagedSection, !location.IsStagedSection })
        {
            if ((isStagedSection ? repo.StagedCount : repo.ChangedCount) <= 0)
            {
                continue;
            }

            if (await ReadService.EntryExistsAsync(
                    WorkspaceId, contextId, location.WorkspaceRepositoryId, isStagedSection, location.FilePath, CancellationToken.None))
            {
                return isStagedSection;
            }
        }

        return null;
    }

    /// <summary>
    /// The tree row of a change, with its ancestors opened. A change the active filter hides has no row in the
    /// tree; it gets a row of its own so its diff is shown all the same.
    /// </summary>
    private async Task<GitChangesTreeRow?> FindOrBuildChangeRowAsync(MarkdownPreviewLocation location)
    {
        await EnsureAncestorsExpandedAsync(location.FilePath, location.WorkspaceRepositoryId, location.IsStagedSection);
        if (FindFileRow(location.WorkspaceRepositoryId, location.FilePath, location.IsStagedSection) is { } rendered)
        {
            return rendered;
        }

        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == location.WorkspaceRepositoryId);
        if (repo is null)
        {
            return null;
        }

        var entry = repo.Changes.FirstOrDefault(c => c.Path == location.FilePath);
        if (entry is null && _hydrationMode == GitChangesHydrationMode.Summary)
        {
            await HydrateAncestorsForSelectionAsync(location.FilePath, location.WorkspaceRepositoryId, location.IsStagedSection);
            var prefix = MarkdownLinkResolver.DirectoryOf(location.FilePath);
            entry = _treeNodeCache.TryGet(location.WorkspaceRepositoryId, location.IsStagedSection, prefix)?.Children
                .FirstOrDefault(c => !c.IsFolder && c.Entry is not null && c.Entry.Path == location.FilePath)?.Entry;
        }

        if (entry is null)
        {
            return null;
        }

        return new GitChangesTreeRow
        {
            Key = $"linked/{SectionKeyOf(location.IsStagedSection)}/{location.WorkspaceRepositoryId}/{entry.Path}",
            Kind = GitChangesTreeRowKind.File,
            Depth = 0,
            Label = Path.GetFileName(entry.Path),
            IsStagedSection = location.IsStagedSection,
            WorkspaceRepositoryId = location.WorkspaceRepositoryId,
            RepositoryId = repo.RepositoryId,
            RepositoryName = repo.RepositoryName,
            FilePath = entry.Path,
            OriginalPath = entry.OriginalPath,
            IndexChange = entry.IndexChange,
            WorktreeChange = entry.WorktreeChange,
            IsConflicted = entry.IsConflicted,
            HasChildren = false,
        };
    }

    /// <summary>Renders the linked document as it is on disk.</summary>
    private async Task PushLinkedDocumentAsync(string? heading)
    {
        if (_linkedDocument is not { } document)
        {
            return;
        }

        var version = ++_previewVersion;
        var contextId = _selectedContextId;
        _markdownPreviewError = null;
        _isMarkdownPreviewLoading = true;
        StateHasChanged();

        try
        {
            if (_markdownViewerRef != null)
            {
                await _markdownViewerRef.ClearAsync();
            }

            var result = MarkdownProseDiffService.Render(null, document.Content, MarkdownProsePreviewMode.After);
            if (!result.Success)
            {
                _markdownPreviewError = result.TooLarge
                    ? "This markdown file is too large for rendered preview."
                    : result.ErrorMessage ?? "Failed to render markdown preview.";
                return;
            }

            var html = await EmbedPreviewImagesAsync(
                contextId, result.Html ?? string.Empty, document.Location.WorkspaceRepositoryId, document.Location.FilePath);

            if (_markdownViewerRef != null && version == _previewVersion && ReferenceEquals(_linkedDocument, document))
            {
                await _markdownViewerRef.SetHtmlAsync(html, heading, isolateDiagrams: false);
            }
        }
        finally
        {
            if (version == _previewVersion)
                _isMarkdownPreviewLoading = false;
            StateHasChanged();
        }
    }
}
