using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>
/// The symbols of one file. What they prove is said with them: only an answer that was verified for the commit is shown as a fact about it.
/// Everything else is current code, and at an earlier moment it is shown only when the person asks for it. That CodeGraph has
/// nothing to say is a normal state and never an error; the client logs the reason.
/// </summary>
public sealed partial class BranchActivitySymbols(ICodeSymbolWorkerClient client, WorkerNoticeService workerNotice, TimeProvider time, ILogger<BranchActivitySymbols> logger) : IDisposable
{
    /// <summary>Somebody who steps through many commits asks for the last one only.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(400);

    [Parameter, EditorRequired] public WorkspaceFeatureContextId ContextId { get; set; }
    [Parameter, EditorRequired] public string RepositoryName { get; set; } = "";
    [Parameter, EditorRequired] public string Path { get; set; } = "";

    /// <summary>The commit the repository is at.</summary>
    [Parameter] public string? Sha { get; set; }

    /// <summary>The map shows now, and not an earlier moment.</summary>
    [Parameter] public bool IsLive { get; set; }

    /// <summary>The moment changes by itself. Nothing is asked then: the Worker answers one question at a time for all pages.</summary>
    [Parameter] public bool IsMoving { get; set; }

    private (WorkspaceFeatureContextId, string, string, string?)? _subject;
    private CancellationTokenSource? _question;
    private CodeSymbolResult? _result;
    private CodeSymbolResult? _callers;
    private CodeSymbolResult? _callees;
    private CodeSymbol? _chosen;
    private bool _isOpen;
    private int _notices; // changes of what is known about the Worker
    private bool _isBehind; // the symbols of this subject were not asked for yet
    private bool _showsCurrent;

    private ElementReference _status;
    private readonly Dictionary<int, ElementReference> _rows = [];

    private bool HasSymbols => _result is { Availability: CodeSymbolAvailability.Ok };

    private bool MayShow => _result?.Freshness is CodeSymbolFreshness.VerifiedForCommit || IsCurrentCode;

    /// <summary>Who uses what is known for the current code only.</summary>
    private bool IsCurrentCode => IsLive || _showsCurrent;

    /// <summary>What a person goes on with when a button went: the first symbol, when it can be clicked.</summary>
    private ElementReference Next() => HasSymbols && MayShow && IsCurrentCode && !IsMoving && _result!.Symbols.Count > 0 ? _rows[0] : _status;

    /// <summary>One short line for each state. It is announced, and the list below it is not.</summary>
    private string StatusText => _result switch
    {
        null when _isBehind => IsMoving ? "The symbols follow when the map stays at one moment." : "The symbols are not read now. They follow as soon as that is possible.",
        null => "Reading the symbols...",
        { Availability: not CodeSymbolAvailability.Ok } => Unavailable(_result.Availability),
        _ when !MayShow => "The code index does not have this file as it was in this commit.",
        { Symbols.Count: 0 } => BranchActivityText.Freshness(_result, Sha) + ", no symbols in this file",
        _ => $"{BranchActivityText.Freshness(_result, Sha)}, {BranchActivityText.Count(_result.Symbols.Count, "symbol", "symbols")}{(_result.IsTruncated ? ", there are more" : "")}",
    };

    protected override void OnInitialized() => workerNotice.Changed += OnWorkerNoticeChanged;

    protected override async Task OnParametersSetAsync()
    {
        var subject = (ContextId, RepositoryName, Path, Sha);
        if (_subject != subject)
        {
            _subject = subject;
            _showsCurrent = false;
            if (_isOpen)
                Forget();
        }

        await FollowAsync(SettleTime);
    }

    private void OnWorkerNoticeChanged() => _ = InvokeAsync(async () =>
    {
        _notices++;
        if (!_isBehind)
            return;
        await FollowAsync(TimeSpan.Zero);
        StateHasChanged();
    });

    /// <summary>What was read is about something else now.</summary>
    private void Forget()
    {
        Cancel();
        _result = _callers = _callees = null;
        _chosen = null;
        _isBehind = true;
    }

    /// <summary>Reads what is not read yet, once the moment rests and the Worker can be asked. Nobody clicked, so nothing is said about the Worker.</summary>
    private Task FollowAsync(TimeSpan wait) =>
        _isOpen && _isBehind && !IsMoving && workerNotice.UnavailableReason is null ? ReadAsync(wait) : Task.CompletedTask;

    private Task ToggleAsync()
    {
        if (_isOpen)
        {
            _isOpen = false;
            Forget();
            return Task.CompletedTask;
        }

        if (workerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;
        _isOpen = true;
        return ReadAgainAsync();
    }

    private Task ReadAgainAsync()
    {
        if (workerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;
        Forget();
        return FollowAsync(TimeSpan.Zero);
    }

    private async Task ReadAsync(TimeSpan wait)
    {
        var token = Begin();
        _isBehind = false;
        var (context, repository, path, sha) = (ContextId, RepositoryName, Path, Sha);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, time, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (token.IsCancellationRequested)
                return;
            if (IsMoving || workerNotice.UnavailableReason is not null)
            {
                _isBehind = true; // it plays on, or nobody can answer now
                return;
            }
        }

        var notices = _notices;
        var result = await AskAsync(() => client.GetFileSymbolsAsync(context, repository, path, sha, token), token);
        if (token.IsCancellationRequested)
            return;
        if (result.Availability is not CodeSymbolAvailability.WorkerUnavailable)
        {
            _result = result;
            return;
        }

        // The Worker left in the middle: this is no answer. It can be back already, and then nobody says so any more.
        _isBehind = true;
        if (_notices != notices)
            await FollowAsync(TimeSpan.Zero);
    }

    private async Task ShowUsesAsync(CodeSymbol symbol)
    {
        if (_chosen != symbol && workerNotice.RefuseIfUnavailable())
            return;
        var token = Begin();
        _callers = _callees = null;
        if (_chosen == symbol)
        {
            _chosen = null;
            return;
        }

        _chosen = symbol;
        var (context, repository, path) = (ContextId, RepositoryName, Path);
        // One question at a time: the Worker answers one at a time for all pages.
        var callers = await AskAsync(() => client.GetCallersAsync(context, repository, path, symbol.Name, token), token);
        if (token.IsCancellationRequested)
            return;
        if (TakeBack(callers))
            return;
        _callers = callers;
        StateHasChanged();
        var callees = await AskAsync(() => client.GetCalleesAsync(context, repository, path, symbol.Name, token), token);
        if (!token.IsCancellationRequested && !TakeBack(callees))
            _callees = callees;
    }

    /// <summary>The Worker left in the middle of a click: the symbol can be clicked again, and the Worker card says why.</summary>
    private bool TakeBack(CodeSymbolResult result)
    {
        if (result.Availability is not CodeSymbolAvailability.WorkerUnavailable)
            return false;
        _chosen = null;
        _callers = _callees = null;
        workerNotice.RefuseIfUnavailable();
        return true;
    }

    private async Task<CodeSymbolResult> AskAsync(Func<Task<CodeSymbolResult>> ask, CancellationToken token)
    {
        try
        {
            return await ask();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Branch Activity could not read the symbols of {Path}", Path);
        }
        catch (OperationCanceledException)
        {
            // Another question took its place, and nobody waits for this answer.
        }

        return new CodeSymbolResult(CodeSymbolAvailability.Failed);
    }

    private CancellationToken Begin()
    {
        Cancel();
        _question = new CancellationTokenSource();
        return _question.Token;
    }

    private void Cancel()
    {
        _question?.Cancel();
        _question?.Dispose();
        _question = null;
    }

    public void Dispose()
    {
        workerNotice.Changed -= OnWorkerNoticeChanged;
        _isBehind = false;
        Cancel();
    }

    /// <summary>The same question can have another answer in a moment.</summary>
    internal static bool CanAskAgain(CodeSymbolAvailability availability) =>
        availability is CodeSymbolAvailability.Busy or CodeSymbolAvailability.Indexing or CodeSymbolAvailability.Failed;

    internal static string Unavailable(CodeSymbolAvailability availability) => availability switch
    {
        CodeSymbolAvailability.Busy => "CodeGraph is answering other questions.",
        CodeSymbolAvailability.Indexing => "The code index is being built.",
        CodeSymbolAvailability.NotInstalled or CodeSymbolAvailability.Disabled or CodeSymbolAvailability.NotIndexed => "There is no code index here.",
        CodeSymbolAvailability.UnsupportedVersion => "This version of CodeGraph is not supported.",
        CodeSymbolAvailability.NotInIndex => "The code index does not have this file.",
        CodeSymbolAvailability.InvalidQuery => "The code index cannot be asked for this text.",
        _ => "The code index cannot be read now.",
    };
}
