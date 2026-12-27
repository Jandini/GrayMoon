using GrayMoon.App.Services;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// What a person confirmed in a dialog runs on when the page shows another context, and when the page is left. What does not
/// work is then said in the message corner, which every page shows; what works says nothing there.
/// </summary>
public sealed partial class WorkspaceRepositories
{
    /// <summary>Named as it was at the click: afterwards the page can show, or be, something else.</summary>
    private sealed record ConfirmedWork(string Key, string Title, string About, WorkspaceFeatureContextId ContextId, IReadOnlyDictionary<int, string> Repositories)
    {
        public string NameOf(int repositoryId) => Repositories.GetValueOrDefault(repositoryId, "Repository");
    }

    /// <summary>The shown context as a message names it on another page.</summary>
    private string ShownContextName => _isFeatureContext ? $"Feature {_selectedFeatureName}" : $"Workspace {workspace?.Name}";

    /// <param name="place">The context of the click, taken before the first await.</param>
    /// <param name="failure">The title when it did not work, for example "Branch was not created".</param>
    private ConfirmedWork ConfirmedIn((WorkspaceFeatureContextId Id, string Name) place, string action, string failure, string? branch, IEnumerable<(int Id, string? Name)> repositories)
    {
        var names = repositories.Where(r => !string.IsNullOrWhiteSpace(r.Name)).DistinctBy(r => r.Id).ToDictionary(r => r.Id, r => r.Name!);
        var one = names.Count == 1 ? names.Keys.Single() : 0;
        return new($"{action}:{WorkspaceId}:{place.Id.Value}:{one}:{branch}", failure, CornerResult.AboutBranch(branch, place.Name), place.Id, names);
    }

    private ConfirmedWork Confirmed(string action, string failure, string? branch, int repositoryId, string? repositoryName = null)
    {
        var contextId = RequireSelectedContextId();
        return ConfirmedIn((contextId, ShownContextName), action, failure, branch, [(repositoryId, repositoryName ?? TryGetLink(repositoryId)?.Repository?.RepositoryName)]);
    }

    private bool IsShowing(WorkspaceFeatureContextId contextId) => !_disposed && _selectedContextId == contextId;

    /// <summary>Runs on the dispatcher also when the page was left, for what the message corner still needs.</summary>
    private void ApplyAlso(Action callback) => _ = InvokeAsync(() =>
    {
        callback();
        if (!_disposed)
            StateHasChanged();
    });

    /// <summary>Puts the errors at their rows, and into the message corner when nobody sees those rows now.</summary>
    private void SayFailed(ConfirmedWork work, IReadOnlyDictionary<int, string> errors) => ApplyAlso(() =>
    {
        ApplyRepositoryErrors(work.ContextId, errors);
        PostUnlessShown(work, errors.Select(error => new CornerLine(work.NameOf(error.Key), error.Value)));
    });

    private void SayFailed(ConfirmedWork work, int repositoryId, string message) =>
        SayFailed(work, new Dictionary<int, string> { [repositoryId] = message });

    /// <summary>For what is about no single repository.</summary>
    private void SayFailed(ConfirmedWork work, string message) => ApplyAlso(() =>
    {
        SetPageError(work.ContextId, message);
        PostUnlessShown(work, [new CornerLine(message)]);
    });

    private void PostUnlessShown(ConfirmedWork work, IEnumerable<CornerLine> lines)
    {
        if (!IsShowing(work.ContextId))
            PostToCorner(work, lines.ToList());
    }

    /// <summary>
    /// For what worked, but not with everything beside it: a toast where the person still sees the context, otherwise a card in
    /// the message corner. A failure of the same work has a card of its own.
    /// </summary>
    /// <param name="summary">One text for the toast instead of one toast for each warning.</param>
    /// <param name="repositoryId">The repository they are about, when their text does not name it.</param>
    private void SayWarnings(ConfirmedWork work, string title, IEnumerable<string?> warnings, string? summary = null, int? repositoryId = null)
    {
        var said = warnings.Where(warning => !string.IsNullOrWhiteSpace(warning)).Select(warning => warning!).ToList();
        if (said.Count == 0)
            return;

        ApplyAlso(() =>
        {
            if (IsShowing(work.ContextId))
            {
                foreach (var warning in summary is null ? said : [summary])
                    ToastService.ShowWarning(warning);
                return;
            }

            PostToCorner(work with { Key = work.Key + ":warnings", Title = title },
                said.Select(warning => repositoryId is { } id ? new CornerLine(work.NameOf(id), warning) : CornerLine.Parse(warning)).ToList(), MessageSeverity.Warning);
        });
    }

    private void PostToCorner(ConfirmedWork work, IReadOnlyList<CornerLine> lines, MessageSeverity severity = MessageSeverity.Error)
    {
        if (lines.Count > 0)
            Corner.Post(new CornerResult(work.Key, severity, work.Title, work.About, lines, DateTime.UtcNow));
    }
}
