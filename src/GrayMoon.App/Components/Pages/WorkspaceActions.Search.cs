using GrayMoon.Common.Search;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceActions
{
    /// <summary>
    /// Takes over a <c>?q=</c> once. An address without one says nothing about the filter: the page drops it from its address
    /// when another context is chosen, and the filter stays.
    /// </summary>
    private void ApplyIncomingSearchQuery()
    {
        if (SearchQuery is not { Length: > 0 } incoming || string.Equals(incoming, _appliedSearchQuery, StringComparison.Ordinal))
            return;

        _appliedSearchQuery = incoming;
        searchTerm = incoming;
    }

    internal void OnSearchChanged(ChangeEventArgs e)
    {
        searchTerm = e.Value?.ToString() ?? string.Empty;
        StateHasChanged();
    }

    internal void ClearSearchFilter()
    {
        searchTerm = string.Empty;
        StateHasChanged();
    }

    internal void OnSearchKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Escape")
        {
            searchTerm = string.Empty;
            StateHasChanged();
        }
    }

    internal void ToggleShowErrors()
    {
        _showErrors = !_showErrors;
        StateHasChanged();
    }

    internal void ToggleShowFailed()
    {
        _showFailed = !_showFailed;
        StateHasChanged();
    }

    internal void ToggleShowAborted()
    {
        _showAborted = !_showAborted;
        StateHasChanged();
    }

    internal void ToggleShowRunning()
    {
        _showRunning = !_showRunning;
        StateHasChanged();
    }

    internal void ToggleShowSuccess()
    {
        (_showSuccess, _successFilterMode) = ToggleSuccessFilter(_showSuccess, RunningCount > 0);
        StateHasChanged();
    }

    /// <summary>
    /// Hides success rows while any workflow is running, and shows them again once none are, unless the user
    /// clicked the success chip. A grid refresh that is still running does not turn success back on until it
    /// finishes, so a row that completes early cannot flash the successful rows in before the rest of the grid is known.
    /// </summary>
    private void SyncSuccessFilterWithRunning()
    {
        (_showSuccess, _successFilterMode) = ApplyRunningSuccessFilter(
            _showSuccess, _successFilterMode, RunningCount > 0, deferRestore: isRefreshing);
    }

    /// <summary>A click on the success chip. While something is running, turning it on is kept until those runs finish; turning it off returns to <see cref="SuccessFilterMode.Automatic"/>.</summary>
    internal static (bool ShowSuccess, SuccessFilterMode Mode) ToggleSuccessFilter(bool showSuccess, bool anyRunning)
    {
        var show = !showSuccess;
        if (anyRunning)
            return (show, show ? SuccessFilterMode.ShownByUser : SuccessFilterMode.Automatic);

        return (show, show ? SuccessFilterMode.Automatic : SuccessFilterMode.HiddenByUser);
    }

    /// <summary>
    /// The success chip follows whether anything is running. <paramref name="deferRestore"/> keeps a hide in
    /// place until the in-progress grid refresh finishes.
    /// </summary>
    internal static (bool ShowSuccess, SuccessFilterMode Mode) ApplyRunningSuccessFilter(
        bool showSuccess, SuccessFilterMode mode, bool anyRunning, bool deferRestore)
    {
        if (mode == SuccessFilterMode.HiddenByUser)
            return (showSuccess, mode);

        if (mode == SuccessFilterMode.ShownByUser)
        {
            if (!anyRunning && !deferRestore)
                return (true, SuccessFilterMode.Automatic);

            return (showSuccess, mode);
        }

        if (anyRunning)
            return (false, SuccessFilterMode.Automatic);

        if (deferRestore)
            return (showSuccess, mode);

        return (true, SuccessFilterMode.Automatic);
    }

    internal void ToggleShowNone()
    {
        _showNone = !_showNone;
        StateHasChanged();
    }

    internal async Task ToggleExcludeAiWorkflowsAsync()
    {
        if (workspace == null || _isTogglingAiFilter)
            return;

        var exclude = !workspace.ExcludeAiWorkflows;

        try
        {
            _isTogglingAiFilter = true;
            StateHasChanged();

            await WorkspaceRepository.UpdateExcludeAiWorkflowsAsync(WorkspaceId, exclude);
            workspace.ExcludeAiWorkflows = exclude;
            SyncSuccessFilterWithRunning();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Storing the filter for AI workflows failed for workspace {WorkspaceId}", WorkspaceId);
            ToastService.ShowError("Could not store the filter for AI workflows.");
        }
        finally
        {
            _isTogglingAiFilter = false;
            StateHasChanged();
        }
    }

    internal static IEnumerable<WorkflowActionLine> LinesForDisplay(WorkspaceActionRow row)
    {
        if (row.WorkflowLines.Count > 0)
            return row.WorkflowLines;
        return [new WorkflowActionLine()];
    }

    /// <summary>Workflow lines to render after applying the AI include toggle and status filter toggles (repo errors: all remaining lines or a placeholder).</summary>
    internal IEnumerable<WorkflowActionLine> LinesForGrid(WorkspaceActionRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.ErrorMessage))
        {
            if (!_showErrors)
                yield break;
            var any = false;
            foreach (var line in LinesForDisplay(row))
            {
                if (!IsLineIncludedWhenAiFiltered(line))
                    continue;
                any = true;
                yield return line;
            }

            if (!any)
                yield return new WorkflowActionLine();
            yield break;
        }

        foreach (var line in LinesForDisplay(row))
        {
            if (IsLineIncludedWhenAiFiltered(line) && IsBucketVisible(GetLineFilterBucket(row, line)))
                yield return line;
        }
    }

    /// <summary>Lines to render after status toggles and repository/workflow text search.</summary>
    internal IEnumerable<WorkflowActionLine> LinesForTable(WorkspaceActionRow row)
    {
        foreach (var line in LinesForGrid(row))
        {
            if (LineMatchesSearch(row, line))
                yield return line;
        }
    }

    private bool LineMatchesSearch(WorkspaceActionRow row, WorkflowActionLine line) =>
        MatchesSearch(row, line, searchTerm);

    internal static bool MatchesSearch(WorkspaceActionRow row, WorkflowActionLine line, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        return FilterSearchMatcher.Matches(query, term => MatchesActionLineTerm(row, line, term));
    }

    private static bool MatchesActionLineTerm(WorkspaceActionRow row, WorkflowActionLine line, FilterSearchTerm term)
    {
        if (!string.IsNullOrEmpty(term.Field))
        {
            return term.Field switch
            {
                "repo" => (row.Repo.RepositoryName ?? string.Empty)
                    .Contains(term.Value, StringComparison.OrdinalIgnoreCase),
                "workflow" => (line.Action?.WorkflowName ?? string.Empty)
                    .Contains(term.Value, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }

        var repo = row.Repo.RepositoryName ?? string.Empty;
        var workflow = line.Action?.WorkflowName ?? string.Empty;
        var haystack = $"{repo} {workflow}";
        return haystack.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsBucketVisible(ActionLineFilterBucket bucket) =>
        bucket switch
        {
            ActionLineFilterBucket.Failed => _showFailed,
            ActionLineFilterBucket.Running => _showRunning,
            ActionLineFilterBucket.Aborted => _showAborted,
            ActionLineFilterBucket.Success => _showSuccess,
            ActionLineFilterBucket.None => _showNone,
            _ => true
        };

    /// <summary>Matches <see cref="ActionBadge"/> status order: failed, running, aborted, success, else none.</summary>
    private static ActionLineFilterBucket GetLineFilterBucket(WorkspaceActionRow row, WorkflowActionLine line)
    {
        if (IsLineFailedForBranch(row, line))
            return ActionLineFilterBucket.Failed;
        if (IsLineRunningForBranch(row, line))
            return ActionLineFilterBucket.Running;
        if (IsLineAbortedForBranch(row, line))
            return ActionLineFilterBucket.Aborted;
        if (IsLineSuccessForBranch(row, line))
            return ActionLineFilterBucket.Success;
        return ActionLineFilterBucket.None;
    }
}
