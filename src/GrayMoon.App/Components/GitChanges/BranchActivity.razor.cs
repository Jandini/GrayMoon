using System.Globalization;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using GrayMoon.App.Data;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.GitChanges;

public sealed partial class BranchActivity
{
    [Parameter] public int WorkspaceId { get; set; }
    [Parameter] public WorkspaceFeatureContextId ContextId { get; set; }
    [Parameter] public WorkspaceGitChangesView? View { get; set; }
    [Parameter] public string? WorkspaceName { get; set; }
    [Parameter] public bool Visible { get; set; }
    [Parameter] public string Filter { get; set; } = "";
    [Parameter] public int RefreshVersion { get; set; }
    [Parameter] public EventCallback OnReviewOpened { get; set; }

    [Inject] private IDbContextFactory<AppDbContext> DbFactory { get; set; } = default!;
    [Inject] private IWorkspaceFeatureContextResolver ContextResolver { get; set; } = default!;
    [Inject] private IWorkspaceContextPathResolver Paths { get; set; } = default!;
    [Inject] private IWorkerBridge Worker { get; set; } = default!;
    [Inject] private BranchActivityHistoryStore HistoryStore { get; set; } = default!;
    [Inject] private WorkerConnectionTracker Connections { get; set; } = default!;
    [Inject] private IScopedServiceExecutor Scopes { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private MarkdownProseDiffService Markdown { get; set; } = default!;
    [Inject] private ILogger<BranchActivity> Logger { get; set; } = default!;

    private sealed record Target(string Id, string Name, string? Origin, string? Parent, string? Tip, bool Neutral, bool Missing, int Pending);
    private sealed record Response(bool Success, string? ErrorMessage, BranchActivityRepositoryHistory? History);
    private sealed record DiffResponse(bool Success, string? ErrorMessage, GitDiffDocument? Diff);
    private sealed record ReviewRow(BranchActivityRepositoryHistory Repository, string? BeforeRevision, string? Revision, BranchActivityChange Change);
    private sealed record HistorySet(int Version, BranchActivityRepositoryHistory[] Repositories, object[] Dependencies);

    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _load, _diffLoad;
    private readonly Dictionary<string, (Target Target, BranchActivityRepositoryHistory History)> _cache = new(StringComparer.Ordinal);
    private HistorySet? _latest, _displayed;
    private ElementReference _host;
    private IJSObjectReference? _module, _client;
    private DotNetObjectReference<BranchActivity>? _self;
    private string? _requestKey, _sentFilter, _sentPending, _error, _diffError, _reviewLabel;
    private int _generation, _versionCounter, _sentVersion, _lastRefresh = -1, _reviewLimit = 200;
    private bool _forceReload;
    private string? _workerUnavailable;
    private bool _loading, _disposed, _syncing, _reviewing, _diffLoading, _preview, _pushDiff, _sentVisible;
    private List<ReviewRow> _reviewRows = [];
    private ReviewRow? _selected;
    private GitDiffDocument? _diff;
    private GitDiffViewer? _diffViewer;
    private MarkdownDiffViewer? _markdownViewer;
    private MarkdownProsePreviewMode _previewMode;
    private bool IsMarkdown => _diff?.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) == true
        || _diff?.Path.EndsWith(".mdc", StringComparison.OrdinalIgnoreCase) == true;

    protected override void OnInitialized()
    {
        _workerUnavailable = Worker.GetUnavailableReason();
        Connections.OnStateChanged(OnWorkerStateChanged);
    }

    private void OnWorkerStateChanged(WorkerConnectionState state)
    {
        _ = InvokeAsync(async () =>
        {
            if (_disposed) return;
            var reason = Worker.GetUnavailableReason();
            if (_workerUnavailable == reason) return;
            _workerUnavailable = reason;
            _forceReload = true;
            _requestKey = null;
            await OnParametersSetAsync();
            if (!_disposed) StateHasChanged();
        });
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_disposed || !Visible || View is null || View.WorkspaceId != WorkspaceId)
            return;

        var key = JsonSerializer.Serialize(View.Repositories.OrderBy(r => r.WorkspaceRepositoryId)
            .Select(r => new { r.WorkspaceRepositoryId, r.HeadCommit, r.BranchName, r.IsUnbornBranch, r.IsDetachedHead, r.LastErrorCode }));
        if (_requestKey == key && _lastRefresh == RefreshVersion)
            return;

        var force = _forceReload || _lastRefresh != RefreshVersion;
        _forceReload = false;
        var started = DateTime.UtcNow.Ticks;
        _lastRefresh = RefreshVersion;
        _requestKey = key;
        var generation = ++_generation;
        _load?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _load = cts;
        _loading = true;
        _error = null;
        try
        {
            var ct = cts.Token;
            var info = await ContextResolver.GetRequiredAsync(ContextId, WorkspaceId, cancellationToken: ct);
            var args = await Paths.GetWorkerArgsAsync(ContextId, ct);
            Target[] targets;
            await using (var db = await DbFactory.CreateDbContextAsync(ct))
            {
                var links = await db.WorkspaceRepositories.AsNoTracking().Where(r => r.WorkspaceId == WorkspaceId)
                    .Select(r => new { r.WorkspaceRepositoryId, Name = r.Repository!.RepositoryName, r.DefaultBranchName })
                    .ToListAsync(ct);
                var feature = await db.WorkspaceFeatureRepositories.AsNoTracking()
                    .Where(r => r.WorkspaceFeatureContextId == ContextId.Value)
                    .ToDictionaryAsync(r => r.WorkspaceRepositoryId, ct);
                var status = View.Repositories.ToDictionary(r => r.WorkspaceRepositoryId);
                targets = links.OrderBy(r => r.WorkspaceRepositoryId).Select(r =>
                {
                    status.TryGetValue(r.WorkspaceRepositoryId, out var s);
                    feature.TryGetValue(r.WorkspaceRepositoryId, out var f);
                    var parent = info.IsSpecialWorkspace ? r.DefaultBranchName : f?.ParentBranchName;
                    var neutral = info.IsSpecialWorkspace
                        ? s?.IsLocked == true || s?.IsDetachedHead == true || (parent is not null && s?.BranchName == parent)
                        : f?.IsDetached == true;
                    return new Target(r.WorkspaceRepositoryId.ToString(CultureInfo.InvariantCulture), r.Name,
                        info.IsSpecialWorkspace ? null : f?.BaseCommitSha, parent, s?.HeadCommit, neutral,
                        (!info.IsSpecialWorkspace && f is null) || s?.LastErrorCode == "RepositoryNotFound",
                        (s?.ChangedCount ?? 0) + (s?.StagedCount ?? 0));
                }).ToArray();
            }
            var histories = new BranchActivityRepositoryHistory[targets.Length];
            var cache = new Dictionary<string, (Target Target, BranchActivityRepositoryHistory History)>(_cache, StringComparer.Ordinal);
            if (_latest is null)
            {
                try
                {
                    var persisted = await HistoryStore.ReadAsync(WorkspaceId, ContextId, ct);
                    foreach (var target in targets.Where(t => !t.Missing))
                        if (persisted.TryGetValue(target.Id, out var cached) && cached.Name == target.Name)
                            cache[target.Id] = (target, cached with { Coverage = "partial", Error = "Cached history - verifying current refs.", Pending = target.Pending });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Logger.LogWarning(ex, "Branch Activity cache read failed"); }
                if (_disposed || generation != _generation || ct.IsCancellationRequested) return;
                _latest = new HistorySet(++_versionCounter, targets.Select(t => cache.TryGetValue(t.Id, out var old)
                    ? old.History : Unavailable(t, "History has not been collected.")).ToArray(), []);
                StateHasChanged();
            }
            await Parallel.ForEachAsync(Enumerable.Range(0, targets.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = 4, CancellationToken = ct
            }, async (index, token) =>
            {
                var target = targets[index];
                if (target.Missing)
                {
                    histories[index] = Unavailable(target, "Repository unavailable in this context.");
                    return;
                }
                if (!force && cache.TryGetValue(target.Id, out var known)
                    && known.History.Coverage == "complete" && (known.Target with { Pending = target.Pending }) == target)
                {
                    histories[index] = known.History with { Pending = target.Pending };
                    return;
                }
                if (Worker.GetUnavailableReason() is { } unavailable)
                {
                    histories[index] = StaleOrUnavailable(cache, target, unavailable);
                    return;
                }
                try
                {
                    var response = await Worker.SendCommandAsync("GetBranchActivity", new
                    {
                        workspaceRoot = args.WorkspaceRoot, workspaceName = args.WorkspaceFolderName,
                        workspaceRepositoryName = args.WorkspaceRepositoryName, repositoryName = target.Name,
                        id = target.Id, origin = target.Origin, parentBranch = target.Parent,
                        expectedTip = target.Tip, neutral = target.Neutral
                    }, token);
                    var data = WorkerResponseJson.DeserializeWorkerResponse<Response>(response.Data);
                    histories[index] = data is { Success: true, History: { } h } && h.Id == target.Id
                        ? h with { Pending = target.Pending }
                        : StaleOrUnavailable(cache, target, data?.ErrorMessage ?? response.Error ?? "History unavailable.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Branch Activity read failed for repository {Repository}", target.Id);
                    histories[index] = StaleOrUnavailable(cache, target, "History could not be read.");
                }
            });
            var dependencies = Array.Empty<object>();
            try
            {
                var graph = await Scopes.ExecuteAsync<WorkspaceProjectRepository, GrayMoon.App.Models.RepositoryDependencyGraph>(
                    service => service.GetRepositoryDependencyGraphAsync(WorkspaceId, ContextId, ct), ct);
                var ids = View.Repositories.GroupBy(r => r.RepositoryId).ToDictionary(g => g.Key, g => g.First().WorkspaceRepositoryId.ToString(CultureInfo.InvariantCulture));
                dependencies = graph.Edges.Where(e => ids.ContainsKey(e.DependentRepositoryId) && ids.ContainsKey(e.ReferencedRepositoryId))
                    .Select(e => (object)new { from = ids[e.DependentRepositoryId], to = ids[e.ReferencedRepositoryId] }).ToArray();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Logger.LogWarning(ex, "Branch Activity dependency context unavailable"); }
            if (_disposed || generation != _generation || ct.IsCancellationRequested) return;
            _cache.Clear();
            for (var i = 0; i < targets.Length; i++)
                _cache[targets[i].Id] = (targets[i], histories[i]);
            _latest = new HistorySet(++_versionCounter, histories, dependencies);
            StateHasChanged();
            try { await HistoryStore.SaveAsync(WorkspaceId, ContextId, histories, started, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Logger.LogWarning(ex, "Branch Activity cache write failed"); }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed && generation == _generation)
            {
                Logger.LogWarning(ex, "Branch Activity context read failed");
                _error = "Branch history is unavailable. Refresh Changes to retry.";
            }
        }
        finally
        {
            if (ReferenceEquals(_load, cts)) _load = null;
            if (!_disposed && generation == _generation) _loading = false;
        }
    }

    private static BranchActivityRepositoryHistory Unavailable(Target t, string reason)
        => new(t.Id, t.Name, null, t.Tip, "unavailable", [], []) { Error = reason, Pending = t.Pending };

    private static BranchActivityRepositoryHistory StaleOrUnavailable(
        Dictionary<string, (Target Target, BranchActivityRepositoryHistory History)> cache, Target t, string reason)
        => cache.TryGetValue(t.Id, out var previous) && previous.History.Coverage != "unavailable"
            ? previous.History with { Coverage = "partial", Error = reason, Pending = t.Pending, Tip = t.Tip }
            : Unavailable(t, reason);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_disposed || _syncing || (!Visible && _client is null)) return;
        _syncing = true;
        var attemptedVersion = _latest?.Version ?? 0;
        try
        {
            if (_client is null && _latest is not null)
            {
                _self = DotNetObjectReference.Create(this);
                _module = await Js.InvokeAsync<IJSObjectReference>("import", "./Components/GitChanges/BranchActivity.razor.js");
                if (_disposed) return;
                _client = await _module.InvokeAsync<IJSObjectReference>("attach", _host, _self,
                    $"graymoon.branch-activity.v1.{WorkspaceId}.{ContextId.Value}", WorkspaceName ?? "Workspace");
                if (_disposed) { await ReleaseAsync(); return; }
            }
            if (_client is not null)
            {
                if (_latest is { } latest && latest.Version != _sentVersion)
                {
                    var accepted = await _client.InvokeAsync<bool>("setHistory", latest.Version, latest.Repositories, latest.Dependencies);
                    if (accepted) _displayed = latest;
                    _sentVersion = latest.Version;
                }
                if (_sentFilter != Filter)
                {
                    _sentFilter = Filter;
                    await _client.InvokeVoidAsync("search", Filter);
                }
                var pendingCounts = View?.Repositories.ToDictionary(r => r.WorkspaceRepositoryId.ToString(CultureInfo.InvariantCulture), r => r.StagedCount + r.ChangedCount) ?? new Dictionary<string, int>();
                var pendingKey = JsonSerializer.Serialize(pendingCounts);
                if (_sentPending != pendingKey)
                {
                    await _client.InvokeVoidAsync("setPending", pendingCounts);
                    _sentPending = pendingKey;
                }
                var show = Visible && !_reviewing;
                if (_sentVisible != show)
                {
                    _sentVisible = show;
                    await _client.InvokeVoidAsync("setVisible", show);
                }
            }
            if (_pushDiff && _diff is { } diff)
            {
                _pushDiff = false;
                if (_preview && IsMarkdown && _markdownViewer is not null)
                {
                    var result = Markdown.Render(diff.OriginalContent, diff.ModifiedContent, _previewMode);
                    if (result.Success)
                    {
                        // No working-tree or remote fallback: block external and relative image/link loads
                        // until the immutable historical link resolver is available.
                        var document = new HtmlParser().ParseDocument(result.Html ?? "");
                        foreach (var element in document.QuerySelectorAll("img, picture, source, video, audio, iframe"))
                            element.Remove();
                        foreach (var element in document.QuerySelectorAll("a[href]"))
                            element.RemoveAttribute("href");
                        await _markdownViewer.SetHtmlAsync(document.Body?.InnerHtml ?? "");
                    }
                    else { _diffError = result.ErrorMessage; StateHasChanged(); }
                }
                else if (_diffViewer is not null)
                    await _diffViewer.SetDiffAsync(diff);
            }
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                Logger.LogWarning(ex, "Branch Activity browser integration failed");
                if (_error != "Branch Activity could not be displayed. Refresh Changes to retry.")
                {
                    _error = "Branch Activity could not be displayed. Refresh Changes to retry.";
                    StateHasChanged();
                }
            }
        }
        finally
        {
            _syncing = false;
            if (!_disposed && (_latest?.Version ?? 0) != attemptedVersion) StateHasChanged();
        }
    }

    public async Task NavigateMatchAsync(string filter, int direction)
    {
        if (_disposed || _reviewing || _client is null) return;
        try
        {
            if (_sentFilter != filter) { await _client.InvokeVoidAsync("search", filter); _sentFilter = filter; }
            await _client.InvokeVoidAsync("nextMatch", direction);
        }
        catch (JSDisconnectedException) { }
    }

    [JSInvokable]
    public Task AdoptHistory(int version) => InvokeAsync(() =>
    {
        if (!_disposed && _latest?.Version == version) _displayed = _latest;
    });

    [JSInvokable]
    public Task OpenReview(int version, string? repositoryId, string? commit, Dictionary<string, string?> vector, bool cumulative, string? path)
        => InvokeAsync(async () =>
        {
            if (_disposed || !Visible) return;
            var history = _displayed?.Version == version ? _displayed : _latest?.Version == version ? _latest : null;
            if (history is null) return;
            var rows = new List<ReviewRow>();
            if (cumulative)
            {
                foreach (var repo in history.Repositories)
                {
                    if (!vector.TryGetValue(repo.Id, out var revision) || repo.Coverage == "unavailable") continue;
                    if (revision != repo.Base && !repo.Commits.Any(c => c.Sha == revision)) continue;
                    var baseline = repo.Baseline.ToDictionary(p => p.Path, p => new BranchActivityObject(p.Oid, p.Mode), StringComparer.Ordinal);
                    var tree = new Dictionary<string, BranchActivityObject>(baseline, StringComparer.Ordinal);
                    if (revision != repo.Base)
                    {
                        foreach (var c in repo.Commits)
                        {
                            foreach (var ch in c.Changes)
                                if (ch.Status is "D" or "R" or "M" or "T") tree.Remove(ch.OldPath ?? ch.Path);
                            foreach (var ch in c.Changes)
                                if (ch.After is { } after) tree[ch.Path] = after;
                            if (c.Sha == revision) break;
                        }
                    }
                    foreach (var p in baseline.Keys.Concat(tree.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    {
                        baseline.TryGetValue(p, out var before);
                        tree.TryGetValue(p, out var after);
                        if (before == after) continue;
                        rows.Add(new ReviewRow(repo, repo.Base, revision, new BranchActivityChange(
                            before is null ? "A" : after is null ? "D" : "M", p, null, before, after)));
                    }
                }
            }
            else
            {
                var repo = history.Repositories.FirstOrDefault(r => r.Id == repositoryId);
                var selected = repo?.Commits.FirstOrDefault(c => c.Sha == commit);
                if (repo is not null && selected is not null)
                    rows.AddRange(selected.Changes.OrderBy(ch => ch.Path, StringComparer.Ordinal).Select(ch => new ReviewRow(repo, selected.Parent, selected.Sha, ch)));
            }
            _diffLoad?.Cancel();
            _reviewRows = rows;
            _reviewLimit = 200;
            _reviewLabel = cumulative ? "Branch base to selected moment" : ShortSha(commit);
            _reviewing = true;
            await OnReviewOpened.InvokeAsync();
            if (_disposed) return;
            _diff = null;
            _diffError = null;
            _selected = null;
            _preview = false;
            StateHasChanged();
            if (path is not null && rows.FirstOrDefault(r => r.Repository.Id == repositoryId && r.Change.Path == path) is { } file)
                await SelectFileAsync(file);
        });

    private bool MatchesReviewFilter(ReviewRow row) => string.IsNullOrWhiteSpace(Filter)
        || row.Change.Path.Contains(Filter, StringComparison.OrdinalIgnoreCase)
        || row.Repository.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase);

    private async Task SelectFileAsync(ReviewRow row)
    {
        _diffLoad?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _diffLoad = cts;
        _selected = row;
        _diff = null;
        _diffError = null;
        _diffLoading = true;
        _preview = false;
        try
        {
            var args = await Paths.GetWorkerArgsAsync(ContextId, cts.Token);
            var change = row.Change;
            var response = await Worker.SendCommandAsync("GetBranchActivityDiff", new
            {
                workspaceRoot = args.WorkspaceRoot, workspaceName = args.WorkspaceFolderName,
                workspaceRepositoryName = args.WorkspaceRepositoryName, repositoryName = row.Repository.Name,
                beforeOid = change.Before?.Oid, beforeMode = change.Before?.Mode,
                afterOid = change.After?.Oid, afterMode = change.After?.Mode
            }, cts.Token);
            if (_disposed || cts.IsCancellationRequested || !_reviewing || _selected != row) return;
            var result = WorkerResponseJson.DeserializeWorkerResponse<DiffResponse>(response.Data);
            if (result is { Success: true, Diff: { } d } && d.State is GitDiffContentState.Normal or GitDiffContentState.NewFile or GitDiffContentState.DeletedFile)
            {
                _diff = d with { Path = change.Path, OriginalPath = change.OldPath, LanguageId = MonacoLanguageMapper.GetLanguageId(change.Path) };
                _pushDiff = true;
            }
            else _diffError = result?.ErrorMessage ?? result?.Diff?.ErrorMessage ?? response.Error ?? "Historical file cannot be displayed.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed && !cts.IsCancellationRequested)
            {
                Logger.LogWarning(ex, "Historical file read failed");
                _diffError = "Historical file could not be read.";
            }
        }
        finally
        {
            if (ReferenceEquals(_diffLoad, cts)) { _diffLoad = null; _diffLoading = false; }
            if (!_disposed) StateHasChanged();
        }
    }

    private void CloseReview()
    {
        _diffLoad?.Cancel();
        _reviewing = false;
        _reviewRows = [];
        _selected = null;
        _diff = null;
        _diffError = null;
        _diffLoading = false;
    }

    private void ShowPreview(bool value) { _preview = value; _previewMode = MarkdownProsePreviewMode.Changes; _pushDiff = true; _diffError = null; }
    private void SetPreviewMode(MarkdownProsePreviewMode mode) { _previewMode = mode; _pushDiff = true; }
    private static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "Branch base" : sha[..Math.Min(8, sha.Length)];

    private async ValueTask ReleaseAsync()
    {
        var client = _client; _client = null;
        var module = _module; _module = null;
        try
        {
            if (client is not null) { await client.InvokeVoidAsync("dispose"); await client.DisposeAsync(); }
            if (module is not null) await module.DisposeAsync();
        }
        catch (JSDisconnectedException) { }
        catch (InvalidOperationException) { }
        catch (TaskCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Connections.RemoveStateChanged(OnWorkerStateChanged);
        _lifetime.Cancel();
        await ReleaseAsync();
        _self?.Dispose();
        _lifetime.Dispose();
    }
}
