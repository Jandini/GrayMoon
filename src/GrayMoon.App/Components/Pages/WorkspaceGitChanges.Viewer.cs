using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>The right side of the page: the map, or the viewer with the open file. And how the page is divided.</summary>
public sealed partial class WorkspaceGitChanges
{
    [Inject] private WorkingFileReader WorkingFiles { get; set; } = default!;

    private ChangesViewer? _viewer;

    /// <summary>One for each context. Another object would be another stop for the viewer.</summary>
    private WorkingViewerSource? _workingViewer;

    /// <summary>What the viewer has. It keeps both while it is not known where the page is.</summary>
    private (IFileViewerSource Source, ViewerFile? File)? _given;

    /// <summary>Goes up when the files of the context or its history can be others.</summary>
    private int _revision;

    /// <summary><see cref="ViewerDocument.ReadAt"/> of the open text, kept for a reload.</summary>
    private string? _readAt;

    /// <summary>The walk from file to file is on its way through the stops. The viewer waits for the one at which it ends.</summary>
    private object? _walk;

    /// <summary>The file to open when the page is at this commit, and whether the map still has to go there. The commit can be one of another repository than the file.</summary>
    private (int RepositoryId, string Sha, ViewerFile File, bool IsOwed)? _openAtCommit;

    private IFileViewerSource? SourceOfStop => !IsStopKnown ? null : _page.Stop.IsNow ? _workingViewer : _commitStop?.Viewer;

    private bool IsViewerSettled => _page is { IsFileShown: true, Stop.IsPlaying: false } && _walk is null && SourceOfStop is not null;

    /// <summary>
    /// Where the viewer reads, and what. It reads a file at once when it gets one, so it gets another one only together with the source to read it from.
    /// </summary>
    private (IFileViewerSource Source, ViewerFile? File) ForViewer()
    {
        var file = _page.File;
        if (SourceOfStop is { } source && _walk is null)
            _given = (source, file);
        else if (file is null || _given is null)
            _given = (_given?.Source ?? _workingViewer!, null);
        return _given.Value;
    }

    private void ForgetFile()
    {
        _walk = null;
        _openAtCommit = null;
        _given = null;
        _readAt = null;
        _workingViewer = _pageContext is { } context ? new WorkingViewerSource(context.WorkspaceId, context.ContextId, WorkingFiles) : null;
    }

    /// <summary>The viewer shows this file from now on. The open one again is the same file, and is read again only when the viewer has something to say about it.</summary>
    private void Open(ViewerFile file)
    {
        _walk = null;
        _openAtCommit = null;
        var isOpenOne = _page.File is { } open && (open.RepositoryId, open.Path, open.IsStagedSide) == (file.RepositoryId, file.Path, file.IsStagedSide);
        if (!isOpenOne)
            _readAt = null;
        _page = _page.ShowFile(false).Open(isOpenOne ? _page.File! with { Sha = file.Sha } : file);
        _ = WriteViewAsync();
    }

    private void Open(GitChangesTreeRow row, (int RepositoryId, string Path) file) =>
        Open(new ViewerFile(file.RepositoryId, file.Path, row.OriginalPath, _page.Stop.IsNow && row.IsStagedSection, _page.Stop.Moment?.Sha));

    /// <summary>The icon of a file in the list.</summary>
    private Task OpenRowAsync(GitChangesTreeRow row)
    {
        if (!IsShownRow(row) || FileOf(row) is not { } file)
            return Task.CompletedTask;

        if (_page.Stop.IsNow)
            ClearMultiSelection();
        SelectRow(row, file);
        Open(row, file);
        if (_page.Stop is { IsNow: false, IsPlaying: true } && CommitStop.Moment is { } moment)
        {
            // The playback waits at the commit of the list, which can be one that it has passed. Else the next commit would take the file away.
            Open(_page.File! with { Sha = moment.Commit.Sha });
            _openAtCommit = (moment.Commit.RepositoryId, moment.Commit.Sha, _page.File!, IsOwed: true);
            return Task.WhenAll(GoToOwedCommitAsync(), SelectOnMapAsync(file));
        }

        return SelectOnMapAsync(file);
    }

    /// <summary>Enter or a double click on a file of the map. The map does not know the side, so the open one stays.</summary>
    private Task OpenFromMapAsync(BranchActivityWorkingFile file)
    {
        if (_disposed || file is not { RepositoryId: { } repositoryId, Path: { Length: > 0 } path })
            return Task.CompletedTask;

        var isStaged = _page.Stop.IsNow
            && (_page.File is { IsStagedSide: true } open && (open.RepositoryId, open.Path) == (repositoryId, path)
                || _chosen is { IsStaged: true } chosen && (chosen.RepositoryId, chosen.Path) == (repositoryId, path));
        _chosen = (repositoryId, path, isStaged);
        Open(new ViewerFile(repositoryId, path, null, isStaged, _page.Stop.Moment?.Sha));
        StateHasChanged();
        return MarkAsync(isAsked: true);
    }

    /// <summary>The map, or the file that was open last.</summary>
    private async Task ShowFileAsync(bool isShown)
    {
        if (_page.IsFileShown == isShown)
            return;

        _walk = null;
        _page = isShown && _page.File is { } last ? _page.Open(last with { Sha = _page.Stop.Moment?.Sha }) : _page.ShowFile(isShown); // as this stop has it
        StateHasChanged();
        await WriteViewAsync();
        if (FileToMark is { } file && FileOf(_selectedRow) != (file.RepositoryId, file.Path))
            await MarkAsync(isAsked: true);
    }

    /// <summary>The viewer shows a file: the one that was asked for, as the stop has it, or one that a link in it led to.</summary>
    private async Task OnFileRead(ViewerDocument document)
    {
        // Another file, or another context, was chosen meanwhile.
        if (_disposed || _page.File is not { } before || !ReferenceEquals(_given?.File, before))
            return;

        var file = document.File;
        _page = _page.ShowFile(false).Open(file).ShowFile(_page.IsFileShown);
        _given = (_given!.Value.Source, file);
        _readAt = document.ReadAt;
        _ = WriteViewAsync();
        var isOther = (before.RepositoryId, before.Path) != (file.RepositoryId, file.Path);
        if (!isOther && before.IsStagedSide == file.IsStagedSide && _selectedRow is not null)
            return;

        _chosen = (file.RepositoryId, file.Path, file.IsStagedSide);
        await Task.WhenAll(MarkAsync(isAsked: isOther), isOther ? SelectOnMapAsync((file.RepositoryId, file.Path)) : Task.CompletedTask);
    }

    /// <summary>"Show the commit" that took the changes of the open file. A map that is not open yet goes there as soon as it is.</summary>
    private Task ShowCommitAsync(ViewerNews news)
    {
        if (_page.File is not { } file || news.Sha is not { Length: > 0 } sha)
            return Task.CompletedTask;

        // The commit can have the file under another name.
        _openAtCommit = (file.RepositoryId, sha, new ViewerFile(file.RepositoryId, news.Path ?? file.Path, null, IsStagedSide: false, sha), IsOwed: true);
        return GoToOwedCommitAsync();
    }

    private async Task GoToOwedCommitAsync()
    {
        if (_openAtCommit is not { IsOwed: true } wanted)
            return;
        if (_panelState.IsMapReady && _activityView is { } map)
        {
            _openAtCommit = wanted with { IsOwed = false };
            var isThere = await map.GoToAsync(wanted.RepositoryId, wanted.Sha);
            if (isThere == false && IsStillWanted())
            {
                // The page can hear of a commit before the map has loaded it.
                await map.ReadNewestAsync();
                if (IsStillWanted())
                    isThere = await map.GoToAsync(wanted.RepositoryId, wanted.Sha);
            }

            if (isThere == true || !IsStillWanted())
                return;
            _openAtCommit = null;
            ToastService.Show(isThere is null ? "The map did not answer. Try again." : "This commit is not on the timeline.");
        }
        else if (_timelineState.IsUnavailable)
        {
            _openAtCommit = null;
            ToastService.Show("There is no map, so the commit cannot be shown.");
        }

        // The person can have asked for something else meanwhile.
        bool IsStillWanted() => !_disposed && ReferenceEquals(_openAtCommit?.File, wanted.File);
    }

    /// <summary>
    /// The file was opened at another stop, and nobody chose one at this one: the map is shown. The walk from file to file goes through the stops with the viewer, and so
    /// does "Show the commit" until its commit is there. After a reload the file is of the stop that the map is on its way to.
    /// </summary>
    private void LeaveFileOfOtherStop()
    {
        var stop = _page.Stop;
        if (!_page.IsFileShown || _walk is not null || _openAtCommit is not null || _page.File is not { } file)
            return;
        var isKnown = stop.IsNow || stop.IsStart || stop.IsPlaying || stop.Moment is not null;
        var isOfStop = !stop.IsStart && (stop.IsNow || !stop.IsPlaying) && file.Sha == stop.Moment?.Sha;
        if (!isKnown || isOfStop)
            return;
        _page = _page.ShowFile(false);
        _ = WriteViewAsync();
    }

    /// <summary>A click on a file in the details. The icon changes between the map and the file, as in the list; the name selects it, and with the viewer shown opens it.</summary>
    private Task OnFileOfDetailsAsync(BranchActivityFileClick click)
    {
        if (_disposed || _page.Stop.IsNow)
            return Task.CompletedTask;
        var file = (click.RepositoryId, click.Path);
        if (!click.IsIcon && !_page.IsFileShown)
            return RunOnMapAsync("select", click.RepositoryId, click.Path);
        if (click.IsIcon && _page is { IsFileShown: true, File: { } open } && (open.RepositoryId, open.Path) == file)
        {
            _fileToShow = new(click.RepositoryId, click.Path, IsUncommitted: false);
            return ShowFileAsync(false);
        }

        return Task.WhenAll(OpenFromMapAsync(new(click.RepositoryId, click.Path)), SelectOnMapAsync(file));
    }

    /// <summary>At the commit of "Show the commit" its file is opened. At another one the person went on, but not where the playback only passes.</summary>
    private void OpenAtCommit()
    {
        if (_openAtCommit is not { } wanted || _page.Stop is not { IsPlaying: false, Moment: { } at })
            return;
        if (at.Sha == wanted.Sha && _page.IsFileShown)
            Open(wanted.File);
        _openAtCommit = null;
    }

    /// <summary>A restarted Worker connects before its old connection closes, so the state is the same all the time.</summary>
    private void OnWorkerReplaced() => _ = InvokeAsync(() => _disposed ? Task.CompletedTask : _viewer?.FollowNewWorkerAsync() ?? Task.CompletedTask);

    // ---- next and previous

    /// <summary>In the viewer the next change, on the map the next file, and without a map the next file of the list.</summary>
    private Task StepAsync(int way) =>
        _page.IsFileShown ? _viewer?.StepChangeAsync(way) ?? Task.CompletedTask
        : _panelState.IsMapReady ? _activityView?.StepFileAsync(way) ?? Task.CompletedTask
        : SelectNextAsync(way);

    private bool CanStep(int way) =>
        _page.IsFileShown || (_panelState.IsMapReady ? way > 0 ? _activityFileSteps.CanNext : _activityFileSteps.CanPrevious : Files?.State.Rows.Any(r => r.Kind == GitChangesTreeRowKind.File) == true);

    private async Task SelectNextAsync(int way)
    {
        if (Files is not { } files)
            return;
        var rows = await files.FilesInOrderAsync(CancellationToken.None);
        if (_disposed || !ReferenceEquals(files, Files) || NextOf(rows, way) is not { } next || FileOf(next) is not { } file)
            return;

        ClearMultiSelection();
        _chosen = (file.RepositoryId, file.Path, _page.Stop.IsNow ? next.IsStagedSection : null);
        await Task.WhenAll(MarkAsync(isAsked: true), SelectOnMapAsync(file));
    }

    /// <summary>The file after the marked one, or before it. A file that the search hides, or that this stop does not have, has a place in the order too. Without a marked one it is the first or the last.</summary>
    private GitChangesTreeRow? NextOf(IReadOnlyList<GitChangesTreeRow> rows, int way)
    {
        if (FileToMark is not { } file)
            return way > 0 ? rows.FirstOrDefault() : rows.LastOrDefault();

        for (var i = 0; i < rows.Count; i++)
        {
            if (FileOf(rows[i]) == (file.RepositoryId, file.Path) && (!_page.Stop.IsNow || file.IsStaged is null || rows[i].IsStagedSection == file.IsStaged))
                return i + way >= 0 && i + way < rows.Count ? rows[i + way] : null;
        }

        List<int> repositories = _page.Stop.IsNow
            ? [.. (_view?.Repositories ?? []).OrderBy(r => r.RepositoryName, StringComparer.OrdinalIgnoreCase).Select(r => r.RepositoryId)]
            : [.. (CommitStop.Reader?.Ranges ?? []).Select(r => r.RepositoryId)];
        return way > 0 ? rows.FirstOrDefault(r => IsAfter(r)) : rows.LastOrDefault(r => !IsAfter(r));

        bool IsAfter(GitChangesTreeRow row) =>
            _page.Stop.IsNow && row.IsStagedSection != (file.IsStaged ?? false) ? !row.IsStagedSection
            : row.RepositoryId != file.RepositoryId ? repositories.IndexOf(row.RepositoryId) > repositories.IndexOf(file.RepositoryId)
            : GitChangesTreeBuilder.CompareFiles(row.FilePath!, file.Path) > 0;
    }

    /// <summary>For the case that the browser does not answer. Until the walk ends, the keys of the viewer wait for it.</summary>
    private static readonly TimeSpan MostTimeForStop = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After the last change of the open file: the next file, and after the last one of this stop the first one of the next stop that has any. At Now there is
    /// no next stop, so the first file is next again, and a file that is alone is its own next one.
    /// </summary>
    private async Task WalkOnAsync(int way)
    {
        if (_disposed || _walk is not null || _page.File is null)
            return;

        var walk = new object();
        var isCrossing = false;
        try
        {
            while (Files is { } files)
            {
                var opened = _page.File;
                var rows = await files.FilesInOrderAsync(CancellationToken.None);
                // Another stop, or another file that the person opened, wins.
                if (_disposed || !ReferenceEquals(files, Files) || !ReferenceEquals(_page.File, opened) || !ReferenceEquals(_walk, isCrossing ? walk : null))
                    return;
                var next = isCrossing ? FirstOf(rows) : NextOf(rows, way) ?? (_page.Stop.IsNow && !CanCross(way) ? FirstOf(rows) : null);
                if (next is not null && FileOf(next) is { } file)
                {
                    if (!isCrossing && (opened.RepositoryId, opened.Path, opened.IsStagedSide) == (file.RepositoryId, file.Path, _page.Stop.IsNow && next.IsStagedSection))
                    {
                        await (_viewer?.GoRoundAsync(way) ?? Task.CompletedTask);
                        return;
                    }

                    _chosen = (file.RepositoryId, file.Path, _page.Stop.IsNow ? next.IsStagedSection : null);
                    Open(next, file); // ends the walk
                    StateHasChanged();
                    await Task.WhenAll(MarkAsync(isAsked: true), SelectOnMapAsync(file));
                    return;
                }

                if (!CanCross(way))
                    return;
                (_walk, isCrossing) = (walk, true);
                if (!await GoToNextStopAsync(way, walk))
                    return;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The next file could not be found. WorkspaceId={WorkspaceId}", WorkspaceId);
            if (!_disposed)
                ToastService.ShowError("The next file could not be found. See logs for details.");
        }
        finally
        {
            if (ReferenceEquals(_walk, walk))
            {
                _walk = null;
                LeaveFileOfOtherStop(); // it got no file at the stop where it ended
            }

            if (!_disposed)
                StateHasChanged();
        }

        GitChangesTreeRow? FirstOf(IReadOnlyList<GitChangesTreeRow> rows) => way > 0 ? rows.FirstOrDefault() : rows.LastOrDefault();
    }

    /// <summary>There is a stop with files in this direction. The start of the branch, before the first commit, has none.</summary>
    private bool CanCross(int way) => _panelState.IsMapReady && (way > 0 ? !_page.Stop.IsNow : _page.Stop.IsNow ? _panelState.HasCommits : _page.Stop.Moment is { StepIndex: > 0 });

    /// <returns>False when the person went on, or the map did not.</returns>
    private async Task<bool> GoToNextStopAsync(int way, object walk)
    {
        var before = _page.Stop;
        var isThere = new TaskCompletionSource();
        IChangeListSource? heard = null;
        StopArrived += Look;
        try
        {
            await RunOnMapAsync(way > 0 ? "next" : "previous");
            Look();
            await isThere.Task.WaitAsync(MostTimeForStop);
            return !_disposed && ReferenceEquals(_walk, walk);
        }
        catch (TimeoutException)
        {
            Logger.LogWarning("The next stop and its files were not there in time. WorkspaceId={WorkspaceId}", WorkspaceId);
            if (!_disposed && ReferenceEquals(_walk, walk))
                ToastService.ShowWarning(_page.Stop == before ? "The map did not go on. Try again." : "The files of this commit are still being read. Go on when they are listed.");
            return false;
        }
        finally
        {
            StopArrived -= Look;
            Hear(null);
        }

        void Look()
        {
            var files = _page.Stop == before || _page.Stop.IsPlaying ? null : Files;
            Hear(files);
            if (_disposed || !ReferenceEquals(_walk, walk) || files is { State.Phase: not ChangeListPhase.Reading })
                isThere.TrySetResult();
        }

        void Hear(IChangeListSource? files)
        {
            if (ReferenceEquals(files, heard))
                return;
            if (heard is not null)
                heard.Changed -= Look;
            heard = files;
            if (heard is not null)
                heard.Changed += Look;
        }
    }

    // ---- what the browser keeps of the right side and of the panel

    private const string PanelStorageKey = "graymoon.git-changes.diff-review-expanded"; // "1" hides the panel: the name is from before, and the choice of the person stays
    private bool _isPanelChoiceRead;

    private static string ViewStorageKey(int workspaceId, WorkspaceFeatureContextId contextId) => $"graymoon.gitChanges.view.{workspaceId}.{contextId.Value}";

    private async Task<ChangesStoredView> ReadViewAsync(int workspaceId, WorkspaceFeatureContextId contextId) =>
        ChangesStoredView.Parse(await ReadStoredAsync(ViewStorageKey(workspaceId, contextId)));

    private void TakeView(ChangesStoredView view)
    {
        // What the person opened meanwhile counts more.
        if (_page.File is not null || view.File is not { } file)
            return;
        _page = _page.Open(file).ShowFile(view.IsFileShown);
        _readAt = view.ReadAt;
    }

    private Task WriteViewAsync() =>
        _pageContext is { } context && _page.File is not null
            ? WriteStoredAsync(ViewStorageKey(context.WorkspaceId, context.ContextId), new ChangesStoredView(_page.File, _readAt, _page.IsFileShown).Serialize())
            : Task.CompletedTask;

    private async Task ReadPanelChoiceAsync()
    {
        if (_isPanelChoiceRead)
            return;
        _isPanelChoiceRead = true;
        if (await ReadStoredAsync(PanelStorageKey) is "1" or "true")
        {
            _page = _page with { IsPanelShown = false };
            StateHasChanged();
        }
    }

    private Task ShowPanelAsync(bool isShown)
    {
        _page = _page with { IsPanelShown = isShown };
        return WriteStoredAsync(PanelStorageKey, isShown ? "0" : "1");
    }

    /// <summary>Best effort: without an answer the page opens as for the first time.</summary>
    private async Task<string?> ReadStoredAsync(string key)
    {
        try
        {
            return await Js.InvokeAsync<string?>("graymoonStorageGet", key);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The browser did not give {Key}", key);
            return null;
        }
    }

    private async Task WriteStoredAsync(string key, string value)
    {
        if (_disposed)
            return;
        try
        {
            await Js.InvokeVoidAsync("graymoonStorageSet", key, value);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The browser did not keep {Key}", key);
        }
    }

    // ---- Escape

    private DotNetObjectReference<WorkspaceGitChanges>? _escapeReceiver;
    private bool _isEscapeBound;

    /// <summary>The page takes the key only while it has a step for it: else it belongs to the map.</summary>
    private async Task FollowEscapeAsync()
    {
        if (_disposed || _isEscapeBound == _page.HasEscape)
            return;

        _isEscapeBound = _page.HasEscape;
        try
        {
            if (_isEscapeBound)
                await Js.InvokeVoidAsync("graymoonGitChangesBindReviewEscape", _escapeReceiver ??= DotNetObjectReference.Create(this));
            else
                await Js.InvokeVoidAsync("graymoonGitChangesUnbindReviewEscape");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The browser did not change who hears Escape");
        }
    }

    /// <summary>Called by the script when Escape is pressed and nothing over the page took the key.</summary>
    [JSInvokable]
    public Task BackFromEscapeAsync() => InvokeAsync(async () =>
    {
        if (_disposed)
            return;
        if (_page.IsFileShown)
        {
            await ShowFileAsync(false);
            return;
        }

        _page = _page.Escape();
        StateHasChanged();
    });

    private async Task ReleaseEscapeAsync()
    {
        try
        {
            if (_isEscapeBound)
                await Js.InvokeVoidAsync("graymoonGitChangesUnbindReviewEscape");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The browser went away before the page");
        }

        _escapeReceiver?.Dispose();
        _escapeReceiver = null;
    }
}
