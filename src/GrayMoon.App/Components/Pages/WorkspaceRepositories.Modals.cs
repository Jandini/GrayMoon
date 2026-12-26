using GrayMoon.Application.Features;
using GrayMoon.App.Models;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private ConfirmModalState _confirmModal = new();
    private DefaultBranchWarningModalState _defaultBranchWarningModal = new();
    private ReturnToDefaultOptionsModalState _returnToDefaultOptionsModal = new();
    private OperationErrorModalState _operationErrorModal = new();

    private void CloseConfirmModal()
    {
        _confirmModal = _confirmModal with
        {
            IsVisible = false,
            ButtonText = "Yes",
            PendingAction = null,
        };
        StateHasChanged();
    }

    private async Task OnConfirmModalYesAsync()
    {
        var action = _confirmModal.PendingAction;
        CloseConfirmModal();
        if (action != null)
            await action();
    }

    private void ShowConfirm(string message, Func<Task> onConfirm, string confirmButtonText = "Yes")
    {
        _confirmModal = _confirmModal with
        {
            IsVisible = true,
            Message = message,
            ButtonText = confirmButtonText,
            PendingAction = onConfirm,
        };
        StateHasChanged();
    }

    /// <summary>
    /// A question out of a running job. The page can show another context by then, so it names the one it is about, which is
    /// also the one <paramref name="onConfirm"/> goes on in.
    /// </summary>
    private async Task ShowConfirmForAsync(WorkspaceFeatureContextId contextId, string message, Func<Task> onConfirm, string confirmButtonText)
    {
        var info = await ScopedExecutor.ExecuteAsync<IWorkspaceFeatureContextResolver, WorkspaceFeatureContextInfo>(
            svc => svc.GetRequiredAsync(contextId, WorkspaceId));
        var about = info.IsSpecialWorkspace ? "Workspace" : $"Feature {info.FeatureName}";
        SafeInvoke(() => ShowConfirm($"{about}: {message}", onConfirm, confirmButtonText));
    }

    private void ShowDefaultBranchWarning(string message, IReadOnlyList<DefaultBranchWarningItem> repoItems, Func<Task> onProceed)
    {
        _defaultBranchWarningModal = _defaultBranchWarningModal with
        {
            IsVisible = true,
            Message = message,
            RepoItems = repoItems,
            PendingAction = onProceed,
        };
        StateHasChanged();
    }

    private void CloseDefaultBranchWarningModal()
    {
        _defaultBranchWarningModal = _defaultBranchWarningModal with
        {
            IsVisible = false,
            PendingAction = null,
        };
        StateHasChanged();
    }

    private async Task OnDefaultBranchWarningProceedAsync()
    {
        var action = _defaultBranchWarningModal.PendingAction;
        CloseDefaultBranchWarningModal();
        if (action != null)
            await action();
    }

    private void ShowReturnToDefaultOptions(string message, IReadOnlyList<ReturnToDefaultRepoItem> repoItems, Func<bool, bool, Task> onProceed, bool defaultDeleteRemote = true)
    {
        _returnToDefaultOptionsModal = _returnToDefaultOptionsModal with
        {
            IsVisible = true,
            Message = message,
            RepoItems = repoItems,
            DeleteRemoteBranches = defaultDeleteRemote,
            AllowForceDeleteLocalBranch = true,
            PendingAction = onProceed
        };
        StateHasChanged();
    }

    private void CloseReturnToDefaultOptionsModal()
    {
        _returnToDefaultOptionsModal = _returnToDefaultOptionsModal with { IsVisible = false, PendingAction = null };
        StateHasChanged();
    }

    private async Task OnReturnToDefaultOptionsProceedAsync()
    {
        var action = _returnToDefaultOptionsModal.PendingAction;
        var deleteRemote = _returnToDefaultOptionsModal.DeleteRemoteBranches;
        var allowForce = _returnToDefaultOptionsModal.AllowForceDeleteLocalBranch;
        CloseReturnToDefaultOptionsModal();
        if (action != null)
            await action(deleteRemote, allowForce);
    }

    private void CloseOperationErrorModal()
    {
        _operationErrorModal = _operationErrorModal with { IsVisible = false };
        StateHasChanged();
    }

    private sealed record ConfirmModalState
    {
        public bool IsVisible { get; init; }
        public string Message { get; init; } = "";
        public string ButtonText { get; init; } = "Yes";
        public Func<Task>? PendingAction { get; init; }
    }

    private sealed record DefaultBranchWarningModalState
    {
        public bool IsVisible { get; init; }
        public string Message { get; init; } = "";
        public IReadOnlyList<DefaultBranchWarningItem> RepoItems { get; init; } = Array.Empty<DefaultBranchWarningItem>();
        public Func<Task>? PendingAction { get; init; }
    }

    private sealed record ReturnToDefaultOptionsModalState
    {
        public bool IsVisible { get; init; }
        public string Message { get; init; } = "";
        public IReadOnlyList<ReturnToDefaultRepoItem> RepoItems { get; init; } = Array.Empty<ReturnToDefaultRepoItem>();
        public bool DeleteRemoteBranches { get; init; } = true;
        public bool AllowForceDeleteLocalBranch { get; init; } = true;
        public Func<bool, bool, Task>? PendingAction { get; init; }
    }

    private sealed record OperationErrorModalState
    {
        public bool IsVisible { get; init; }
        public string Title { get; init; } = "Operation Failed";
        public string Message { get; init; } = "";
    }
}
