namespace GrayMoon.App.Models;

/// <summary>Display model for a repository's aggregated CI action status for a branch (from GitHub Actions).</summary>
public sealed class ActionStatusInfo
{
    /// <summary>Aggregate status: "none", "success", "running", "failed", "aborted" (cancelled on GitHub).</summary>
    public string Status { get; set; } = "none";

    public string? HtmlUrl { get; set; }

    /// <summary>
    /// When the run last changed: for a finished run when it ended (its start plus its length from GitHub's timing),
    /// for a run still going GitHub's <c>updated_at</c>. Null when GitHub reports no length for a finished run.
    /// </summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>When the latest run attempt started (<c>run_started_at</c>). Wall-clock duration is this to <see cref="UpdatedAt"/>, or to now while the run is still going.</summary>
    public DateTimeOffset? RunStartedAt { get; set; }

    /// <summary>What started the run (<c>push</c>, <c>pull_request</c>, <c>workflow_dispatch</c>, ...); null without a run.</summary>
    public string? Event { get; set; }

    /// <summary>The branch this status was fetched for.</summary>
    public string? BranchName { get; set; }

    /// <summary>Run ID of the most relevant workflow run (used for re-run on failure).</summary>
    public long? RunId { get; set; }

    /// <summary>Workflow ID of the most relevant run (used for workflow_dispatch).</summary>
    public long? WorkflowId { get; set; }

    /// <summary>Display name of the most relevant workflow.</summary>
    public string? WorkflowName { get; set; }

    /// <summary>Browser URL for this workflow (Actions tab for the definition), not a specific run.</summary>
    public string? WorkflowHtmlUrl { get; set; }

    /// <summary>Repo-relative workflow file path (e.g. <c>.github/workflows/build-app.yml</c>) for building the Actions workflow tab URL.</summary>
    public string? WorkflowPath { get; set; }

    /// <summary>True when the workflow file declares a <c>workflow_dispatch</c> trigger (manual run is allowed).</summary>
    public bool SupportsWorkflowDispatch { get; set; }
}
