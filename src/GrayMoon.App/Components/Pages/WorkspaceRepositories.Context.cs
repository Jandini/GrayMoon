using GrayMoon.App.Components.Features;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// Which context an action or a load is for. The page's own fields say what it shows now, and a person can choose another
/// context while something is read. So a method takes <see cref="ShownContext"/> once, before its first await, reads with
/// it, and asks <see cref="IsShown"/> (a load) or <see cref="IsStillShown"/> (an action) before it goes on with the page.
/// What was confirmed and needs nothing more from the page goes on for the context it was confirmed in.
/// </summary>
public sealed partial class WorkspaceRepositories
{
    private const string ContextLeftMessage = "Nothing was started: this Feature or Workspace was left before it was ready.";

    /// <summary>For an action that ran a job before it asks something.</summary>
    private const string ContextLeftAfterReadMessage = "Nothing was changed: this Feature or Workspace was left before the question could be asked. Start it again there.";

    /// <summary>Counts the choices of a context: with the selector, with the address, or when the page opens. The newest one wins.</summary>
    private int _contextAsked;

    /// <summary>The generation comes first: a view taken on another thread while the context changes is then an old one, and dropped.</summary>
    private readonly record struct ContextView(int Generation, WorkspaceFeatureContextId? Id, bool IsFeature);

    private ContextView ShownContext => new(Volatile.Read(ref _contextGeneration), _selectedContextId, _isFeatureContext);

    private bool IsShown(ContextView context) => PageStateApplyGuard.ShouldApply(_disposed, context.Generation, _contextGeneration);

    /// <summary>For an action that waited: false, and said once, when the context it was clicked in was left.</summary>
    private bool IsStillShown(ContextView clicked, string message = ContextLeftMessage)
    {
        if (IsShown(clicked))
            return true;

        ToastService.ShowWarning(message);
        return false;
    }

    /// <summary>
    /// For the answer of a dialog that names its context. A click can be on its way while the page takes another context, so a
    /// dialog that has just closed can still answer.
    /// </summary>
    private bool IsAnswerForShown(WorkspaceFeatureContextId? answered)
    {
        if (!_disposed && answered == _selectedContextId)
            return true;

        ToastService.ShowWarning(ContextLeftMessage);
        return false;
    }

    private bool IsNewestChoice(int asked) => !_disposed && asked == _contextAsked;

    /// <summary>An action over the repositories of one level.</summary>
    private async Task ForLevelAsync(int? levelKey, Func<IReadOnlyList<int>, Task> act)
    {
        var clicked = ShownContext;
        var repositoryIds = await GetRepositoryIdsAtLevelAsync(clicked, levelKey);
        if (IsStillShown(clicked))
            await act(repositoryIds);
    }

    private void ApplySelectedContext(WorkspaceFeatureContextInfo info) =>
        ApplySelectedContext(
            info.ContextId,
            isFeature: !info.IsSpecialWorkspace,
            FeatureSelectorPresentation.IsReadOnlyContext(info),
            info.IsSpecialWorkspace ? null : info.FeatureName);

    private void ApplySelectedContext(WorkspaceFeatureContextId contextId, bool isFeature, bool isReadOnly, string? featureName)
    {
        var isOther = _selectedContextId != contextId;
        _selectedContextId = contextId;
        _isFeatureContext = isFeature;
        _isReadOnlyContext = isReadOnly;
        _selectedFeatureName = featureName;
        if (!isOther)
            return;

        Interlocked.Increment(ref _contextGeneration);
        CloseContextDialogs();
    }

    /// <summary>
    /// The dialogs that ask about the repositories of one context. Open over another one they would act on it with rows,
    /// branches and answers of the context that was left. Work that a dialog started goes on.
    /// </summary>
    private void CloseContextDialogs()
    {
        _confirmModal = new();
        _defaultBranchWarningModal = new();
        _returnToDefaultOptionsModal = new();
        _switchBranchModal = new();
        _updateBranchModal = new();
        _branchModal = _branchModal with { IsVisible = false, WorkspaceUnifiedCurrentBranch = null };
        _updateModal = _updateModal with { IsVisible = false };
        _updateAndPushModal = _updateAndPushModal with { IsVisible = false };
        _levelOnlyUpdateAndPushModal = _levelOnlyUpdateAndPushModal with { IsVisible = false };
        _reviewedDefaultBranchRepoIds = null;
        _updateSingleRepoModal = new();
        _customDependenciesModal = new();
        _versionFilesCommitModal = new();
        _pushWithDependenciesModal = new();
        _undoPushModal = new();
        _prepareWorkspaceModal = _prepareWorkspaceModal with { IsVisible = false };
        _newPrModal = new();
        _mergePrModal = new();
        _bulkMergeModal = new();
    }
}
