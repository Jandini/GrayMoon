using System.Text.Json;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// Shows the open file as the stop has it. What is on screen stays until the next text is complete, and a read that ends after another one began
/// changes nothing. It follows the stop with the file that is open, asks nothing while the playback runs, and never closes by itself.
/// </summary>
public sealed partial class ChangesViewer : ComponentBase, IDisposable
{
    private const string PreferenceKey = "graymoon.git-changes.md-view";
    private static readonly MarkdownProsePreviewMode[] Modes = [MarkdownProsePreviewMode.Changes, MarkdownProsePreviewMode.After, MarkdownProsePreviewMode.Before];

    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private IToastService Toasts { get; set; } = default!;
    [Inject] private WorkerNoticeService WorkerNotice { get; set; } = default!;
    [Inject] private ILogger<ChangesViewer> Logger { get; set; } = default!;

    /// <summary>What the stop has. Another instance is another stop, so the page keeps one for as long as the stop, the comparison and the context stay.</summary>
    [Parameter, EditorRequired] public IFileViewerSource Source { get; set; } = default!;

    /// <summary>
    /// The open file; null closes the viewer at once. Another instance is a file that the person opens: it is read also while the playback runs. The page
    /// keeps the instance, and takes over the one of <see cref="OnShown"/>. The same file again is read again only when there is news or a failure.
    /// </summary>
    [Parameter] public ViewerFile? File { get; set; }

    /// <summary>Another number says that the files or the commits of the context can be others now.</summary>
    [Parameter] public int Revision { get; set; }

    /// <summary>False while the playback, a replay, the first story or a catch-up runs. The viewer follows when it is true again.</summary>
    [Parameter] public bool IsSettled { get; set; } = true;

    /// <summary>The timeline goes past stops that the viewer does not follow, and the line above the text says so. Not for a single step.</summary>
    [Parameter] public bool IsPlaying { get; set; }

    /// <summary>For the first file after the page was loaded again: <see cref="ViewerDocument.ReadAt"/> of the text that was on screen before.</summary>
    [Parameter] public string? ReadAt { get; set; }

    /// <summary>A document is on screen. Its file can be another one than the one that was asked for: renamed, on its other side, or reached by a link.</summary>
    [Parameter] public EventCallback<ViewerDocument> OnShown { get; set; }

    /// <summary>The walk from change to change left the file, with +1 after its last change and -1 before its first one. The next file is entered at that end.</summary>
    [Parameter] public EventCallback<int> OnPastLastChange { get; set; }
    [Parameter] public EventCallback<ViewerNews> OnShowCommit { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }

    private enum Way
    {
        /// <summary>The person opens a file.</summary>
        Asked,

        /// <summary>The person goes back to a file that a link led away from.</summary>
        Back,

        /// <summary>The open file at another stop. The place in it stays.</summary>
        OtherStop,

        /// <summary>A newer text of the open file. The place stays, and a selection holds it up.</summary>
        Newer,
    }

    /// <summary>What the person sees. It is replaced as a whole, when everything of the next one is there.</summary>
    /// <param name="Key">Names the file for the place in it, also after it was renamed.</param>
    /// <param name="Html">The preview. Null when the source is shown.</param>
    /// <param name="PreviewNote">Why the source is shown in the place of a preview.</param>
    /// <param name="At">The stop that the text is from, and what it was compared with there.</param>
    private sealed record Screen(ViewerDocument Document, string Key, MarkdownProsePreviewMode Mode, string? Html, string? PreviewNote, (string Name, string? Comparison) At)
    {
        public string ShownAt => $"shown as at {Document.StopName ?? At.Name}";
    }

    private static (string Name, string? Comparison) PlaceOf(IFileViewerSource source) => (source.Name, source.Comparison);

    /// <summary>What is different about the stop that the text is from. Null when it is this one.</summary>
    private static string? ShownAs(Screen screen, IFileViewerSource source) => screen.At == PlaceOf(source) ? null
        : screen.At.Name != source.Name ? screen.ShownAt
        : $"shown as in {screen.At.Comparison}";

    /// <summary>The text on screen is the last one of this file: the page went to another stop with it, or the person opens the file again there.</summary>
    private bool HasTextOf(ViewerFile file, Way way) => _screen is { Document.File: var shown }
        && (way == Way.OtherStop || way == Way.Asked && (shown.RepositoryId, shown.Path) == (file.RepositoryId, file.Path));

    /// <param name="Retry">Does the same again.</param>
    /// <param name="Href">The link that could not be followed, when it was one.</param>
    private sealed record Failure(string Text, bool IsWorkerAway, Func<Task> Retry, string? Href = null);

    private ViewerFile? _file;
    private IFileViewerSource? _source;
    private int _revision;

    /// <summary>The file from before a reload of the page, with the commit that its text was read at, until it is on screen again.</summary>
    private (ViewerFile File, string ReadAt)? _reloaded;
    private bool _isStarted;

    private Screen? _screen;

    /// <summary>The file that is being read, or that could not be read. What is on screen can be another one.</summary>
    private (ViewerFile File, Way Way)? _wanted;
    private bool _isReading;

    /// <summary>What is read is where this link leads. The open file stays until that is known.</summary>
    private string? _linkRead;

    /// <summary>The file on screen is about to be another one.</summary>
    private bool IsFileRead => _isReading && _linkRead is null && _wanted is { Way: not Way.Newer };

    /// <summary>The text on screen is not from this stop, and this says so.</summary>
    private string? _stale;
    private ViewerNews? _news;

    /// <summary>The commit that the changes on screen were read at. It stays while there is news, which is about that text.</summary>
    private string? _readAt;
    private Failure? _failure;

    /// <summary>Why there is no text: the file that the person opened is not there.</summary>
    private string? _missing;

    private readonly Stack<ViewerFile> _back = new();

    /// <summary>The walk goes on in the next file: +1 from its first change, -1 from its last one.</summary>
    private int _walk;

    private GitDiffViewer? _editor;
    private MarkdownDiffViewer? _page;
    private (string Key, GitDiffDocument Diff)? _inEditor;
    private (string Key, string Html, bool IsIsolated)? _inPage;

    /// <summary>How the next text goes to its viewer. Kept until it does: another text can take its place before.</summary>
    private (bool IsNew, bool IsOtherVersion, bool Restores, string? Heading, int Walk) _entry;
    private bool _isShowOwed;
    private int _entering;

    private bool _prefersPreview = true;
    private MarkdownProsePreviewMode _preferredMode;
    private Task? _preference;

    /// <summary>Replaced when another read begins, so that an answer that comes late finds itself cancelled.</summary>
    private CancellationTokenSource _read = new();
    private bool _isDisposed;

    private bool HasText => _screen is not null && IsText(_screen.Document);
    private bool IsMarkdown => _screen is not null && IsMarkdownFile(_screen.Document);
    private bool IsPreview => _screen?.Html is not null;
    private bool ShowsPreview => File is not null && HasText && IsPreview;
    private bool ShowsSource => File is not null && HasText && !IsPreview;
    private string? ShownPath => _screen?.Document.File.Path ?? _wanted?.File.Path;

    private string? PreviewPath => _screen is not { Document.File: var file } ? null
        : _screen.Mode == MarkdownProsePreviewMode.Before ? file.OriginalPath ?? file.Path : file.Path;

    /// <summary>What the line above the text says: what became of the file, or how it is at this stop, and what to know about its content.</summary>
    private string? Said => _screen is null && _news is null ? null
        : string.Join(". ", SaidOfStop.Append(_screen?.PreviewNote).Append(_screen?.Document.Note).Where(t => !string.IsNullOrEmpty(t)).Select(t => t!.TrimEnd('.')));

    /// <summary>What became of the changes is about the text, so it stays while the timeline plays.</summary>
    private string?[] SaidOfStop => IsPlaying && _screen is { } screen ? [_news?.Text, $"{UpperFirst(screen.ShownAt)} while playing"]
        : [_news is not null ? _news.Text : _stale ?? UpperFirst(_screen?.Document.Label)];

    protected override void OnInitialized() => WorkerNotice.Changed += OnWorkerChanged;

    protected override Task OnParametersSetAsync()
    {
        if (_isDisposed)
            return Task.CompletedTask;

        var isOtherInstance = !ReferenceEquals(File, _file);
        _file = File;
        if (File is not { } file)
            return CloseAsync();

        // The instance of the text on screen comes back from OnShown. While another file is read it is a way back to this one.
        if (isOtherInstance && (!ReferenceEquals(file, _screen?.Document.File) || _wanted is { Way: Way.Asked or Way.Back }))
        {
            var isSame = _wanted is { } wanted ? file == wanted.File : file == _screen?.Document.File;
            if (!isSame || _news is not null || _failure is not null)
            {
                _back.Clear();
                if (!isSame)
                    ForgetFileBefore();
                if (!_isStarted)
                    (_isStarted, _reloaded) = (true, ReadAt is null ? null : (file, ReadAt));
                return AskAsync(file, Way.Asked);
            }
        }

        return FollowAsync();
    }

    /// <summary>The person opens another file: what was said about the one before is over.</summary>
    private void ForgetFileBefore() => (_failure, _missing, _reloaded) = (null, null, null);

    /// <summary>Brings the open file to where the page is.</summary>
    private Task FollowAsync()
    {
        if (!IsSettled || File is not { } file)
            return Task.CompletedTask;

        var open = _screen?.Document.File ?? file;
        if (!ReferenceEquals(Source, _source))
            return _wanted is { Way: Way.Asked or Way.Back } wanted ? OpenAsync(wanted.File, wanted.Way) : OpenAsync(open, _screen is null ? Way.Asked : Way.OtherStop);
        // A read that runs is not ended for a newer text: with many saves nothing would ever be shown.
        if (Revision == _revision || _isReading)
            return Task.CompletedTask;
        if (Source.IsFixed)
        {
            // What a commit has does not change. What could not be read waits for somebody who asks again, here or in the list.
            _revision = Revision;
            return Task.CompletedTask;
        }

        return _wanted is { } failed ? OpenAsync(failed.File, failed.Way) : OpenAsync(open, _screen is null ? Way.Asked : Way.Newer);
    }

    /// <summary>Somebody asked again for a repository that could not be read, and it could: the file that waits for it is read.</summary>
    private void OnRenewed(int repositoryId) => _ = InvokeAsync(() =>
        !_isDisposed && !_isReading && ReferenceEquals(Source, _source) && _failure is { Href: null } && _wanted is { } wanted && wanted.File.RepositoryId == repositoryId
            ? OpenAsync(wanted.File, wanted.Way)
            : Task.CompletedTask);

    /// <summary>
    /// Another Worker took the place of the one that was asked, and nobody was told that there was none: what it was still asked gets no answer, and what
    /// failed can work now. A text that is on screen is not read again.
    /// </summary>
    public Task FollowNewWorkerAsync() => _isDisposed ? Task.CompletedTask
        : !_isReading ? _failure?.Retry() ?? Task.CompletedTask
        : _linkRead is { } href ? OpenLinkAsync(href)
        : _wanted is { } wanted ? OpenAsync(wanted.File, wanted.Way, isRetry: _failure is not null)
        : Task.CompletedTask;

    /// <summary>The stop that the viewer is at. Only that one is heard.</summary>
    private void Hear(IFileViewerSource source)
    {
        if (_isDisposed || ReferenceEquals(source, _source))
            return;
        if (_source is not null)
            _source.Renewed -= OnRenewed;
        source.Renewed += OnRenewed;
        _source = source;
    }

    /// <summary>The person opens a file or goes back to one. Without a Worker its card comes back for that, and not for each stop that the timeline goes to.</summary>
    private async Task AskAsync(ViewerFile file, Way way)
    {
        await OpenAsync(file, way);
        if (!_isDisposed && _failure is { IsWorkerAway: true })
            WorkerNotice.RefuseIfUnavailable();
    }

    private async Task OpenAsync(ViewerFile file, Way way, bool isRetry = false)
    {
        var cancellation = Restart();
        var (source, revision) = (Source, Revision);
        Hear(source);
        (_wanted, _isReading, _linkRead) = ((file, way), true, null);
        // Back at the stop that the text is from: it is what this stop has until the read says something else.
        if (HasTextOf(file, way) && ShownAs(_screen!, source) is null)
            _stale = null;
        var readAt = way == Way.Newer ? _readAt : _reloaded?.ReadAt;

        ViewerNews? news = null;
        ViewerAnswer<ViewerDocument>? answer = null;
        Screen? next = null;
        try
        {
            await (_preference ??= LoadPreferenceAsync());
            if (readAt is not null && !cancellation.IsCancellationRequested)
                news = await FindNewsAsync(readAt);
            if (way != Way.Newer || news is null or { Kind: ViewerNewsKind.NotKnownYet })
            {
                answer = cancellation.IsCancellationRequested ? null : await source.OpenAsync(file, isRetry, cancellation);
                // The text can be of a newer scan than the answer about its changes.
                if (news is null && readAt is not null && answer?.Value is { } read && read.ReadAt != readAt && !cancellation.IsCancellationRequested)
                {
                    news = await FindNewsAsync(readAt);
                    if (way == Way.Newer && news is not null and not { Kind: ViewerNewsKind.NotKnownYet })
                        answer = null;
                }

                // That the changes are gone stays said until the file has changes again.
                if (way == Way.Newer && news is { IsKnown: false } && _news is { Kind: ViewerNewsKind.NoChanges }
                    && (answer?.Value is { ReadAt: null } || answer?.Outcome == HistoricalOutcome.FileMissing))
                    (news, answer) = (_news, null);

                if (answer?.Value is { } document && !cancellation.IsCancellationRequested)
                    next = await PrepareAsync(document, way is Way.OtherStop or Way.Newer ? _screen!.Key : document.PlaceKey, PlaceOf(source), cancellation);
            }
        }
        catch (MomentEndedException) when (!cancellation.IsCancellationRequested)
        {
            // The page is on its way to another stop, and the file is read there.
            _isReading = false;
            StateHasChanged();
            return;
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested)
                return;
            Logger.LogError(ex, "A file could not be read for the viewer. RepositoryId={RepositoryId}", file.RepositoryId);
            answer = new(HistoricalOutcome.Failed, Error: "The file could not be read. See the log for details.");
        }

        if (cancellation.IsCancellationRequested)
            return;
        (_revision, _isReading) = (revision, false);
        var toSay = news is { Kind: ViewerNewsKind.NotKnownYet } ? null : news;
        if (next is not null)
        {
            _reloaded = null;
            // The open file again, for what is new in it, keeps its place.
            if (way == Way.Back || (way == Way.Asked && next.Key != _screen?.Key) || (way != Way.Newer && _walk != 0))
                (_entry, _walk) = ((IsNew: true, IsOtherVersion: true, Restores: way == Way.Back, Heading: null, Walk: _walk), 0);
            // Another side is another text, and the labels above it change with it.
            else if (way != Way.Newer || next.Document.File.IsStagedSide != _screen!.Document.File.IsStagedSide || next.Document.AfterLabel != _screen.Document.AfterLabel || next.Document.Label != _screen.Document.Label)
                _entry.IsOtherVersion = true;
            (_screen, _wanted, _failure, _missing, _stale) = (next, null, null, null, null);
            if (news is not null)
                next.Document.ReadAt = readAt;
            (_news, _readAt) = (toSay, next.Document.ReadAt);
            await ShowAndTellAsync();
        }
        else if (answer is null)
        {
            // The changes are not there any more, so there is nothing newer to read of them. What the person reads stays.
            (_news, _wanted, _failure) = (toSay, null, null);
        }
        else if (way is Way.Asked or Way.Back && !(answer.Outcome == HistoricalOutcome.FileMissing && HasTextOf(file, way)))
        {
            var isMissing = answer.Outcome == HistoricalOutcome.FileMissing;
            (_screen, _stale, _walk) = (null, null, 0);
            (_news, _readAt) = (toSay, readAt);
            _missing = isMissing ? answer.Error + "." : null;
            _failure = isMissing ? null : FailureOf(answer.Outcome, answer.Error, () => OpenAsync(file, way, isRetry: true));
        }
        else if (answer.Outcome == HistoricalOutcome.FileMissing)
        {
            (_news, _wanted, _failure, _walk) = (null, null, null, 0);
            _stale = ShownAs(_screen!, source) is { } shown ? $"{answer.Error} - {shown}" : $"{answer.Error} any more";
        }
        else if (way == Way.Newer && answer.Outcome == HistoricalOutcome.WorkerUnavailable)
        {
            // The Worker card says it. With the Worker back there is a new scan, and with it another revision.
            _wanted = null;
        }
        else
        {
            if (way == Way.OtherStop)
                (_news, _stale) = (null, UpperFirst(ShownAs(_screen!, source)));
            _failure = FailureOf(answer.Outcome, answer.Error, () => OpenAsync(file, way, isRetry: true));
        }

        if (_isDisposed)
            return;
        StateHasChanged();
        // What changed while it was read.
        if (!_isReading)
            await FollowAsync();

        async Task<ViewerNews?> FindNewsAsync(string from)
        {
            var found = await source.FindNewsAsync(file, from, cancellation);
            // A commit that took the changes stays said until something else is known.
            return way == Way.Newer && found is { IsKnown: false } && _news is { Kind: ViewerNewsKind.Committed } ? _news
                : found is { HasNewText: true } ? null
                : found;
        }
    }

    /// <summary>A reason that sounds like an absent Worker would not be shown by the callout, because the Worker card says that. The repository failed then, and not the Worker.</summary>
    private static Failure FailureOf(HistoricalOutcome outcome, string? error, Func<Task> retry) =>
        new(MessageText.IsWorkerUnavailable(error) ? "The Worker did not answer." : error ?? "The file could not be read.", outcome == HistoricalOutcome.WorkerUnavailable, retry);

    private Task RetryAsync() => WorkerNotice.RefuseIfUnavailable() || _failure is not { } failure ? Task.CompletedTask : failure.Retry();

    /// <summary>
    /// Renders the document when its preview is wanted, before anything of it is shown. When that fails the source is shown and says why; the button
    /// Preview tries it again.
    /// </summary>
    /// <returns>Null when nobody waits for it any more.</returns>
    private async Task<Screen?> PrepareAsync(ViewerDocument document, string key, (string Name, string? Comparison) at, CancellationToken cancellationToken)
    {
        while (true)
        {
            var (prefersPreview, mode) = (_prefersPreview, ModeOf(document));
            if (!prefersPreview || !IsMarkdownFile(document) || !IsText(document))
                return new(document, key, mode, null, null, at);

            string? html = null, note = null;
            try
            {
                var answer = await document.RenderAsync(mode, cancellationToken);
                (html, note) = (answer.Value?.Html, answer.Value is { } rendering ? rendering.TooLarge : answer.Error ?? "The preview could not be rendered.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.LogError(ex, "A document could not be rendered. RepositoryId={RepositoryId}", document.File.RepositoryId);
                note = "The preview could not be rendered. See the log for details.";
            }

            if (cancellationToken.IsCancellationRequested || _isDisposed)
                return null;
            // The person chose another way to see it meanwhile.
            if (prefersPreview == _prefersPreview && mode == ModeOf(document))
                return new(document, key, mode, html, html is null ? note : null, at);
        }
    }

    private static bool IsText(ViewerDocument document) => document.Diff.State is GitDiffContentState.Normal or GitDiffContentState.NewFile or GitDiffContentState.DeletedFile;

    private async Task ShowAndTellAsync()
    {
        StateHasChanged();
        var showing = ShowAsync();
        // A diagram can take long to draw, and the page does not wait for it.
        await OnShown.InvokeAsync(_screen!.Document);
        await showing;
    }

    protected override Task OnAfterRenderAsync(bool firstRender) => _isShowOwed ? ShowAsync() : Task.CompletedTask;

    /// <summary>Gives the viewer that is shown what belongs on the screen, when it has something else.</summary>
    private async Task ShowAsync()
    {
        _isShowOwed = _editor is null || _page is null;
        if (_isDisposed || _isShowOwed || _screen is not { } screen || !HasText)
            return;

        try
        {
            await (screen.Html is { } html ? ShowPageAsync(_page!, screen, html) : ShowSourceAsync(_editor!, screen));
        }
        catch (Exception ex)
        {
            if (_isDisposed || _screen != screen)
                return;
            Logger.LogError(ex, "A file could not be given to its viewer. RepositoryId={RepositoryId}", screen.Document.File.RepositoryId);
            (_inEditor, _inPage) = (null, null);
            _failure = new("The file could not be shown. See the log for details.", IsWorkerAway: false, () =>
            {
                _failure = null;
                return ShowAsync();
            });
            StateHasChanged();
        }
    }

    private async Task ShowSourceAsync(GitDiffViewer editor, Screen screen)
    {
        var (entry, was, diff) = (Enter(), _inEditor, screen.Document.Diff);
        var isSameFile = was?.Key == screen.Key;
        if (isSameFile && !entry.IsNew && HasSameText(was!.Value.Diff, diff))
            return;

        var now = (screen.Key, diff);
        _inEditor = now;
        if (!isSameFile || entry.IsNew)
            await EnterAsync(() => editor.SetDiffAsync(diff, revealLast: entry.Walk < 0));
        else if (entry.IsOtherVersion)
            await editor.SetDiffAsync(diff, keepPlace: true);
        else if (!await editor.UpdateDiffAsync(diff) && _inEditor == now)
            _inEditor = was;
    }

    private async Task ShowPageAsync(MarkdownDiffViewer page, Screen screen, string html)
    {
        var (entry, was, isolate) = (Enter(), _inPage, screen.Document.IsIsolated);
        var isSameFile = was?.Key == screen.Key;
        var now = (screen.Key, html, isolate);
        if (was == now && !entry.IsNew)
            return;

        _inPage = now;
        if (!isSameFile || entry.IsNew)
        {
            await EnterAsync(async () =>
            {
                await page.SetHtmlAsync(html, entry.Heading, screen.Key, entry.Restores, isolate);
                if (entry.Walk != 0 && _screen == screen && screen is { Mode: MarkdownProsePreviewMode.Changes, Document.Label: null })
                    await (entry.Walk > 0 ? page.GoToNextChangeAsync() : page.GoToPreviousChangeAsync());
            });
        }
        else if (!await page.UpdateHtmlAsync(html, screen.Key, isolate, entry.IsOtherVersion) && _inPage == now)
        {
            if (entry.IsOtherVersion)
                await page.SetHtmlAsync(html, headingId: null, screen.Key, restorePosition: false, isolate);
            else
                _inPage = was;
        }
    }

    private (bool IsNew, bool IsOtherVersion, bool Restores, string? Heading, int Walk) Enter()
    {
        var entry = _entry;
        _entry = default;
        return entry;
    }

    /// <summary>Until the viewer has the file nobody is taken past it.</summary>
    private async Task EnterAsync(Func<Task> enter)
    {
        _entering++;
        try
        {
            await enter();
        }
        finally
        {
            _entering--;
        }
    }

    private static bool HasSameText(GitDiffDocument one, GitDiffDocument other) =>
        (one.OriginalContent, one.ModifiedContent, one.LanguageId) == (other.OriginalContent, other.ModifiedContent, other.LanguageId);

    private async Task CloseAsync()
    {
        Hear(Source);
        _revision = Revision;
        if (_screen is null && _wanted is null && _inEditor is null && _inPage is null)
            return;

        _ = Restart();
        _back.Clear();
        (_screen, _wanted, _isReading, _linkRead, _stale, _news, _readAt, _walk, _entry) = (null, null, false, null, null, null, null, 0, default);
        ForgetFileBefore();
        var (editor, page) = (_inEditor is null ? null : _editor, _inPage is null ? null : _page);
        (_inEditor, _inPage) = (null, null);
        // Nothing of the file stays in the page.
        await Task.WhenAll(editor?.ClearAsync() ?? Task.CompletedTask, page?.ClearAsync() ?? Task.CompletedTask);
    }

    // ---- links

    private async Task OpenLinkAsync(string href)
    {
        // The text that the link is in is about to go.
        if (_screen is not { } screen || IsFileRead)
            return;

        var cancellation = Restart();
        (_isReading, _linkRead) = (true, href);
        ViewerAnswer<ViewerLink> answer;
        Screen? next = null;
        try
        {
            answer = await screen.Document.FollowLinkAsync(href, screen.Mode, cancellation);
            if (answer.Value?.Document is { } document && !cancellation.IsCancellationRequested)
                next = await PrepareAsync(document, document.PlaceKey, screen.At, cancellation);
        }
        catch (MomentEndedException) when (!cancellation.IsCancellationRequested)
        {
            (_isReading, _linkRead) = (false, null);
            return;
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested)
                return;
            Logger.LogError(ex, "A linked file could not be read. RepositoryId={RepositoryId}", screen.Document.File.RepositoryId);
            answer = new(HistoricalOutcome.Failed, Error: "The linked file could not be read. See the log for details.");
        }

        if (cancellation.IsCancellationRequested)
            return;
        (_isReading, _linkRead) = (false, null);
        // This link had failed before, and now it did not. What else failed stays said.
        if (_failure?.Href == href)
            _failure = null;
        if (next is not null)
        {
            (_wanted, _failure) = (null, null);
            _back.Push(screen.Document.File);
            _entry = (IsNew: true, IsOtherVersion: true, Restores: false, answer.Value!.Heading, Walk: 0);
            (_screen, _news, _readAt) = (next, null, next.Document.ReadAt);
            _stale = UpperFirst(ShownAs(next, _source!));
            await ShowAndTellAsync();
        }
        else if (answer.Value is not { } link)
        {
            _failure = FailureOf(answer.Outcome, answer.Error, () => OpenLinkAsync(href)) with { Href = href };
            if (_failure.IsWorkerAway)
                WorkerNotice.RefuseIfUnavailable();
        }
        else if (link.Message is not null)
        {
            Toasts.Show(link.Message);
        }
        else if (link.Heading is { } heading && _page is not null)
        {
            await _page.ScrollToHeadingAsync(heading);
        }

        if (_isDisposed)
            return;
        StateHasChanged();
        if (!_isReading)
            await FollowAsync();
    }

    private Task GoBackAsync()
    {
        if (!_back.TryPop(out var file))
            return Task.CompletedTask;
        ForgetFileBefore();
        return AskAsync(file, Way.Back);
    }

    // ---- next and previous change

    /// <summary>The page looks for the next file, which can take a while.</summary>
    private bool _isPassing;

    /// <summary>To the next change (+1) or the previous one (-1) of the open file. After the last one the page is told with <see cref="OnPastLastChange"/>.</summary>
    /// <returns>False when the walk left the file, and when none is open.</returns>
    public async Task<bool> StepChangeAsync(int way)
    {
        // Whether the next file has a change is not known while it is read.
        if (_isDisposed || File is null)
            return false;
        if (IsFileRead || _isPassing || _entering > 0)
            return true;

        if (_screen is { Document.Label: null } screen && HasText)
        {
            var isMoved = await MoveAsync(screen, way, wrap: false);
            // Another file can have come while the viewer answered for this one.
            if (isMoved || _isDisposed || _screen != screen || IsFileRead || _isPassing)
                return true;
        }

        _walk = Math.Sign(way);
        _isPassing = true;
        try
        {
            await OnPastLastChange.InvokeAsync(_walk);
        }
        finally
        {
            _isPassing = false;
        }

        // There was no other file: what the person opens next has nothing to do with the walk.
        if (_wanted is null && IsSettled && ReferenceEquals(Source, _source))
            _walk = 0;
        return false;
    }

    /// <summary>The page has no other file to go to: from the last change to the first one of the open file, or back.</summary>
    public async Task GoRoundAsync(int way)
    {
        if (!_isDisposed && !IsFileRead && _screen is { Document.Label: null } screen && HasText)
            await MoveAsync(screen, way, wrap: true);
    }

    /// <returns>False when there is no change in this direction.</returns>
    private async Task<bool> MoveAsync(Screen screen, int way, bool wrap) => screen switch
    {
        { Html: null } when _editor is { } editor => await (way > 0 ? editor.GoToNextChangeAsync(wrap) : editor.GoToPreviousChangeAsync(wrap)),
        { Html: not null, Mode: MarkdownProsePreviewMode.Changes } when _page is { } page => await (way > 0 ? page.GoToNextChangeAsync(wrap) : page.GoToPreviousChangeAsync(wrap)),
        _ => false,
    };

    // ---- source and preview

    private static bool IsMarkdownFile(ViewerDocument document) => MarkdownLinkResolver.IsMarkdownPath(document.File.Path);

    /// <summary>The mode that the person prefers, or the nearest one for a file that has only one side.</summary>
    private MarkdownProsePreviewMode ModeOf(ViewerDocument document) => document.Label is not null ? MarkdownProsePreviewMode.After
        : IsAvailable(document, _preferredMode) ? _preferredMode
        : document.Diff.State == GitDiffContentState.NewFile ? MarkdownProsePreviewMode.After
        : MarkdownProsePreviewMode.Changes;

    private static bool IsAvailable(ViewerDocument document, MarkdownProsePreviewMode mode) =>
        document.Diff.State != (mode == MarkdownProsePreviewMode.After ? GitDiffContentState.DeletedFile : GitDiffContentState.NewFile);

    private Task SetPreviewAsync(bool isPreview)
    {
        _prefersPreview = isPreview;
        return ApplyPreferenceAsync();
    }

    private Task SetModeAsync(MarkdownProsePreviewMode mode)
    {
        _preferredMode = mode;
        return ApplyPreferenceAsync();
    }

    private async Task ApplyPreferenceAsync()
    {
        // A file that is being read comes in the new way by itself.
        while (_screen is { } screen)
        {
            var next = await PrepareAsync(screen.Document, screen.Key, screen.At, CancellationToken.None);
            if (next is null)
                return;
            if (!ReferenceEquals(_screen, screen))
                continue;
            // The document in another mode is another text, in which the place by line says nothing.
            _entry.IsNew |= next.Mode != screen.Mode;
            _entry.IsOtherVersion = true;
            _screen = next;
            StateHasChanged();
            await ShowAsync();
            break;
        }

        try
        {
            await Js.InvokeVoidAsync("graymoonStorageSet", PreferenceKey, JsonSerializer.Serialize(new
            {
                surface = _prefersPreview ? "preview" : "source",
                previewMode = _preferredMode.ToString().ToLowerInvariant(),
            }));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The preview preference was not saved");
        }
    }

    private async Task LoadPreferenceAsync()
    {
        try
        {
            if (await Js.InvokeAsync<string?>("graymoonStorageGet", PreferenceKey) is not { Length: > 0 } saved)
                return;
            using var preference = JsonDocument.Parse(saved);
            if (preference.RootElement.TryGetProperty("surface", out var surface))
                _prefersPreview = surface.GetString() != "source";
            if (preference.RootElement.TryGetProperty("previewMode", out var mode) && Enum.TryParse<MarkdownProsePreviewMode>(mode.GetString(), ignoreCase: true, out var parsed))
                _preferredMode = parsed;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The preview preference was not read");
        }
    }

    private Task ZoomAsync(string action) => _page?.ZoomAsync(action) ?? Task.CompletedTask;

    // ---- helpers

    private void OnWorkerChanged()
    {
        if (WorkerNotice.UnavailableReason is null)
            _ = InvokeAsync(() => !_isDisposed && _failure is { IsWorkerAway: true } failure ? failure.Retry() : Task.CompletedTask);
    }

    private CancellationToken Restart()
    {
        if (_isDisposed)
            return new CancellationToken(canceled: true);
        _read.Cancel();
        _read.Dispose();
        _read = new CancellationTokenSource();
        return _read.Token;
    }

    private static string AriaPressed(bool isPressed) => isPressed ? "true" : "false";
    private static string Pressed(bool isPressed) => isPressed ? "btn-secondary" : "btn-outline-secondary";
    private static string? FileNameOf(string? path) => path is null ? null : Path.GetFileName(path);
    private static string? UpperFirst(string? text) => string.IsNullOrEmpty(text) ? null : char.ToUpperInvariant(text[0]) + text[1..];

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        WorkerNotice.Changed -= OnWorkerChanged;
        if (_source is not null)
            _source.Renewed -= OnRenewed;
        _read.Cancel();
        _read.Dispose();
    }
}
