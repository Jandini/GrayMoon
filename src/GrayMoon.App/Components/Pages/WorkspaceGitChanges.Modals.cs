using GrayMoon.App.Models;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    private DefaultBranchWarningModalState _defaultBranchWarningModal = new();

    private void ShowDefaultBranchWarning(PageMutation mutation, string message, IReadOnlyList<DefaultBranchWarningItem> repoItems, Func<Task> onProceed)
    {
        _defaultBranchWarningModal = _defaultBranchWarningModal with
        {
            IsVisible = true,
            Message = message,
            RepoItems = repoItems,
            Mutation = mutation,
            PendingAction = onProceed,
        };
        StateHasChanged();
    }

    private void CloseDefaultBranchWarningModal()
    {
        _defaultBranchWarningModal = _defaultBranchWarningModal with
        {
            IsVisible = false,
            Mutation = null,
            PendingAction = null,
        };
        StateHasChanged();
    }

    private async Task OnDefaultBranchWarningProceedAsync()
    {
        var action = MayConfirm(_defaultBranchWarningModal.Mutation) ? _defaultBranchWarningModal.PendingAction : null;
        CloseDefaultBranchWarningModal();
        if (action != null)
            await action();
    }

    /// <summary>Asked before the dialog closes: what waited for its end can change the view then.</summary>
    private bool MayConfirm(PageMutation? mutation) => mutation is not null && _mode.MayConfirm(mutation.Start);

    private bool IsQuestionOpen => _confirmModal.IsVisible || _defaultBranchWarningModal.IsVisible;

    private sealed record DefaultBranchWarningModalState
    {
        public bool IsVisible { get; init; }
        public string Message { get; init; } = "";
        public IReadOnlyList<DefaultBranchWarningItem> RepoItems { get; init; } = Array.Empty<DefaultBranchWarningItem>();
        public PageMutation? Mutation { get; init; }
        public Func<Task>? PendingAction { get; init; }
    }
}
