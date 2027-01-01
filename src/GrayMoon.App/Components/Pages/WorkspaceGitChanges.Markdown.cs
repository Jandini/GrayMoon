using System.Text.Json;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    private const string MdViewStorageKey = "graymoon.git-changes.md-view";

    private MarkdownDiffViewer? _markdownViewerRef => _fileViewer?.DocumentViewer;

    private MdSurface _mdSurface = MdSurface.Preview;
    private MarkdownProsePreviewMode _mdPreviewMode = MarkdownProsePreviewMode.Changes;
    private bool _mdPreferenceLoaded;
    private string? _markdownPreviewError;
    private bool _isMarkdownPreviewLoading;

    private bool IsMarkdownFile =>
        _selectedRow is { Kind: GitChangesTreeRowKind.File, FilePath: { } path } && IsMarkdownPath(path);

    private bool ShowMarkdownPreview =>
        IsMarkdownFile
        && _mdSurface == MdSurface.Preview
        && _selectedDiff != null
        && RendersInMonaco(_selectedDiff.State);

    private bool ShowMonacoDiff =>
        _selectedDiff != null
        && RendersInMonaco(_selectedDiff.State)
        && (!IsMarkdownFile || _mdSurface == MdSurface.Source);

    private bool CanNavigateDiffChanges =>
        _selectedDiff != null
        && RendersInMonaco(_selectedDiff.State)
        && (!IsMarkdownFile
            || _mdSurface == MdSurface.Source
            || EffectiveMdPreviewMode == MarkdownProsePreviewMode.Changes);

    /// <summary>
    /// Status letter A: staged add or untracked. The tree shows both as "A", and neither has a previous version.
    /// </summary>
    private bool IsAddedStatus
    {
        get
        {
            if (_selectedRow is not { Kind: GitChangesTreeRowKind.File } row)
            {
                return false;
            }

            var kind = row.IsStagedSection ? row.IndexChange : row.WorktreeChange;
            return kind is GitChangeKind.Added or GitChangeKind.Untracked;
        }
    }

    private bool IsMdChangesDisabled => IsAddedStatus;

    private bool IsMdBeforeDisabled =>
        IsAddedStatus
        || _selectedDiff?.State is GitDiffContentState.NewFile
        || string.IsNullOrEmpty(_selectedDiff?.OriginalContent);

    private bool IsMdAfterDisabled =>
        !IsAddedStatus
        && (_selectedDiff?.State is GitDiffContentState.DeletedFile
            || string.IsNullOrEmpty(_selectedDiff?.ModifiedContent));

    /// <summary>
    /// Preview mode actually rendered. Added files always show After without overwriting the saved preference.
    /// </summary>
    private MarkdownProsePreviewMode EffectiveMdPreviewMode
    {
        get
        {
            if (IsAddedStatus)
            {
                return MarkdownProsePreviewMode.After;
            }

            if (_mdPreviewMode == MarkdownProsePreviewMode.Before && IsMdBeforeDisabled)
            {
                return MarkdownProsePreviewMode.Changes;
            }

            if (_mdPreviewMode == MarkdownProsePreviewMode.After && IsMdAfterDisabled)
            {
                return MarkdownProsePreviewMode.Changes;
            }

            return _mdPreviewMode;
        }
    }

    private string MarkdownSideLabel =>
        _linkedDocument != null
            ? "(Working Tree)"
            : _selectedRow == null
            ? string.Empty
            : _selectedRow.IsStagedSection
                ? (EffectiveMdPreviewMode == MarkdownProsePreviewMode.Before ? "(HEAD)" : "(Index)")
                : (EffectiveMdPreviewMode == MarkdownProsePreviewMode.Before ? "(Index)" : "(Working Tree)");

    private static bool IsMarkdownPath(string path) => MarkdownLinkResolver.IsMarkdownPath(path);

    private async Task EnsureMdPreferenceLoadedAsync()
    {
        if (_mdPreferenceLoaded || _disposed)
        {
            return;
        }

        _mdPreferenceLoaded = true;

        try
        {
            var raw = await Js.InvokeAsync<string?>("graymoonStorageGet", MdViewStorageKey);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("surface", out var surface)
                && surface.GetString() is { } surfaceText
                && Enum.TryParse<MdSurface>(surfaceText, ignoreCase: true, out var parsedSurface))
            {
                _mdSurface = parsedSurface;
            }

            if (doc.RootElement.TryGetProperty("previewMode", out var mode)
                && mode.GetString() is { } modeText
                && Enum.TryParse<MarkdownProsePreviewMode>(modeText, ignoreCase: true, out var parsedMode))
            {
                _mdPreviewMode = parsedMode;
            }
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to load markdown preview preference");
        }
    }

    private async Task PersistMdPreferenceAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(new
            {
                surface = _mdSurface.ToString().ToLowerInvariant(),
                previewMode = _mdPreviewMode.ToString().ToLowerInvariant(),
            });
            await Js.InvokeVoidAsync("graymoonStorageSet", MdViewStorageKey, json);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to persist markdown preview preference");
        }
    }

    private void CoerceMdPreviewModeForDocument()
    {
        // Added files render After via EffectiveMdPreviewMode and keep the saved mode for the next file.
        if (IsAddedStatus)
        {
            return;
        }

        if (_mdPreviewMode == MarkdownProsePreviewMode.Before && IsMdBeforeDisabled)
        {
            _mdPreviewMode = MarkdownProsePreviewMode.Changes;
        }
        else if (_mdPreviewMode == MarkdownProsePreviewMode.After && IsMdAfterDisabled)
        {
            _mdPreviewMode = MarkdownProsePreviewMode.Changes;
        }
    }

    private async Task SetMdSurfaceAsync(MdSurface surface)
    {
        if (_mdSurface == surface)
        {
            return;
        }

        _mdSurface = surface;
        await PersistMdPreferenceAsync();

        if (surface == MdSurface.Preview)
        {
            await PushMarkdownPreviewAsync();
        }
        else if (_selectedDiff != null && RendersInMonaco(_selectedDiff.State) && _diffViewerRef != null)
        {
            // Monaco models are already warm; force layout by re-applying if needed.
            await _diffViewerRef.SetDiffAsync(_selectedDiff);
        }

        StateHasChanged();
    }

    private async Task SetMdPreviewModeAsync(MarkdownProsePreviewMode mode)
    {
        if (mode == MarkdownProsePreviewMode.Changes && IsMdChangesDisabled)
        {
            return;
        }

        if (mode == MarkdownProsePreviewMode.Before && IsMdBeforeDisabled)
        {
            return;
        }

        if (mode == MarkdownProsePreviewMode.After && IsMdAfterDisabled)
        {
            return;
        }

        if (_mdPreviewMode == mode)
        {
            return;
        }

        _mdPreviewMode = mode;
        await PersistMdPreferenceAsync();
        await PushMarkdownPreviewAsync();
        StateHasChanged();
    }

    /// <summary>Counts what the preview was asked to show. One that waited for its pictures shows nothing once another was asked for.</summary>
    private int _previewVersion;

    private async Task PushMarkdownPreviewAsync()
    {
        var version = ++_previewVersion;
        var contextId = _selectedContextId;
        _markdownPreviewError = null;

        if (!IsMarkdownFile || _selectedDiff == null || !RendersInMonaco(_selectedDiff.State))
        {
            _isMarkdownPreviewLoading = false;
            return;
        }

        _isMarkdownPreviewLoading = true;
        StateHasChanged();

        try
        {
            CoerceMdPreviewModeForDocument();

            var result = MarkdownProseDiffService.Render(
                _selectedDiff.OriginalContent,
                _selectedDiff.ModifiedContent,
                EffectiveMdPreviewMode);

            if (result.TooLarge)
            {
                _mdSurface = MdSurface.Source;
                _markdownPreviewError = result.ErrorMessage;
                ToastService.Show(result.ErrorMessage ?? "Markdown preview unavailable for this file.");
                await PersistMdPreferenceAsync();
                return;
            }

            if (!result.Success)
            {
                _markdownPreviewError = result.ErrorMessage ?? "Failed to render markdown preview.";
                if (_markdownViewerRef != null)
                {
                    await _markdownViewerRef.ClearAsync();
                }

                return;
            }

            var html = result.Html ?? string.Empty;
            if (_selectedRow is { FilePath: { } mdPath, WorkspaceRepositoryId: var wrId })
            {
                html = await EmbedPreviewImagesAsync(contextId, html, wrId, mdPath);
            }
            else if (!string.IsNullOrEmpty(html))
            {
                html = MarkdownImageEmbedder.RewriteUnembeddedRemoteImages(html);
            }

            if (version != _previewVersion)
                return;

            // A followed link names the heading once; a later mode switch shows the document from its top.
            var heading = _pendingMdHeading;
            _pendingMdHeading = null;

            if (_markdownViewerRef != null)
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

    /// <summary>Embeds the images of a rendered markdown file of the repository (relative to that file).</summary>
    private async Task<string> EmbedPreviewImagesAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId? context, string html, int workspaceRepositoryId, string markdownPath)
    {
        if (string.IsNullOrEmpty(html))
        {
            return html;
        }

        if (context is not { } contextId
            || await ResolveRepositoryAsync(contextId, workspaceRepositoryId) is not { } repo)
        {
            return MarkdownImageEmbedder.RewriteUnembeddedRemoteImages(html);
        }

        var githubToken = await TryGetRepositoryGitHubTokenAsync(workspaceRepositoryId);
        return await MarkdownImageEmbedder.EmbedAsync(
            html,
            repo.Root,
            repo.WorkspaceName,
            repo.RepositoryName,
            repo.WorkspaceRepositoryName,
            markdownPath,
            githubToken);
    }

    private async Task<string?> TryGetRepositoryGitHubTokenAsync(int workspaceRepositoryId)
    {
        try
        {
            await using var db = await DbContextFactory.CreateDbContextAsync();
            var link = await db.WorkspaceRepositories
                .AsNoTracking()
                .Include(l => l.Repository!)
                .ThenInclude(r => r.Connector)
                .FirstOrDefaultAsync(l => l.WorkspaceRepositoryId == workspaceRepositoryId);

            var connector = link?.Repository?.Connector;
            if (connector is null || connector.ConnectorType != ConnectorType.GitHub)
            {
                return null;
            }

            return ConnectorHelpers.UnprotectToken(connector.UserToken);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to resolve GitHub token for markdown image embed");
            return null;
        }
    }

    private async Task ClearMarkdownViewerAsync()
    {
        _previewVersion++;
        _markdownPreviewError = null;
        _isMarkdownPreviewLoading = IsMarkdownFile;
        if (_markdownViewerRef != null)
        {
            await _markdownViewerRef.ClearAsync();
        }
    }
}
