using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.BranchActivity;

public sealed partial class BranchActivitySearchResults(ICodeSymbolWorkerClient client, WorkerNoticeService workerNotice, ILogger<BranchActivitySearchResults> logger) : IDisposable
{
    private const string ShowResult = "showResult";

    [Parameter, EditorRequired] public BranchActivitySearch Search { get; set; } = null!;

    /// <summary>Said after the number of results, where it is not clear what they are of.</summary>
    [Parameter] public string? Where { get; set; }
    [Parameter, EditorRequired] public BranchActivityScript Script { get; set; } = null!;
    [Parameter, EditorRequired] public WorkspaceFeatureContextId ContextId { get; set; }

    private string? _text;
    private CancellationTokenSource? _question;
    private CodeSymbolResult? _symbols;
    private CodeSymbol? _notOnMap;
    private bool _isAsking;
    private ElementReference _status;
    private readonly Dictionary<int, ElementReference> _rows = [];

    private bool HasSymbols => _symbols is { Availability: CodeSymbolAvailability.Ok };

    private string StatusText => !HasSymbols
        ? Unavailable(_symbols!.Availability)
        : $"Current code: {BranchActivityText.Count(_symbols!.Symbols.Count, "symbol", "symbols")}{(_symbols.IsTruncated ? ", there are more" : "")}";

    /// <summary>What a person goes on with after the answer.</summary>
    private ElementReference Next() => HasSymbols && _symbols!.Symbols.Count > 0 ? _rows[0] : _status;

    protected override void OnParametersSet()
    {
        if (_text == Search.Text)
            return;
        _text = Search.Text;
        Cancel();
        _symbols = null;
        _notOnMap = null;
        _isAsking = false;
    }

    private async Task FindSymbolsAsync()
    {
        if (workerNotice.RefuseIfUnavailable())
            return;
        Cancel();
        _question = new CancellationTokenSource();
        var token = _question.Token;
        _isAsking = true;
        CodeSymbolResult result;
        try
        {
            result = await client.SearchAsync(ContextId, Search.Text, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return; // Another text is searched now.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Branch Activity could not search the symbols");
            result = new CodeSymbolResult(CodeSymbolAvailability.Failed);
        }

        if (token.IsCancellationRequested)
            return;
        _isAsking = false;
        if (result.Availability is CodeSymbolAvailability.WorkerUnavailable)
            workerNotice.RefuseIfUnavailable(); // it left in the middle: the button stays, and the Worker card says why
        else
            _symbols = result;
    }

    private async Task ShowSymbolAsync(CodeSymbol symbol)
    {
        _notOnMap = null;
        if (!await Script.SelectFileAsync(symbol.Path))
            _notOnMap = symbol;
    }

    private void Cancel()
    {
        _question?.Cancel();
        _question?.Dispose();
        _question = null;
    }

    public void Dispose() => Cancel();

    private static bool CanAskAgain(CodeSymbolAvailability availability) =>
        availability is CodeSymbolAvailability.Busy or CodeSymbolAvailability.Indexing or CodeSymbolAvailability.Failed;

    private static string Unavailable(CodeSymbolAvailability availability) => availability switch
    {
        CodeSymbolAvailability.Busy => "CodeGraph is answering other questions.",
        CodeSymbolAvailability.Indexing => "The code index is being built.",
        CodeSymbolAvailability.NotInstalled or CodeSymbolAvailability.Disabled or CodeSymbolAvailability.NotIndexed => "There is no code index here.",
        CodeSymbolAvailability.UnsupportedVersion => "This version of CodeGraph is not supported.",
        CodeSymbolAvailability.InvalidQuery => "The code index cannot be asked for this text.",
        _ => "The code index cannot be read now.",
    };

    private static string Icon(string kind) => kind switch
    {
        "repository" or "folder" => "bi-folder",
        "commit" => "bi-circle",
        "author" => "bi-person",
        _ => "bi-file-earmark",
    };

    private static string Detail(BranchActivitySearchItem item) => item.Kind switch
    {
        "repository" => "Repository",
        "author" => "Git author, last commit " + BranchActivityText.Sha(item.Sha),
        "commit" => $"{item.Repository} {BranchActivityText.Sha(item.Sha)}",
        _ => item.Repository,
    };
}
