using System.Text.Json.Serialization;

namespace GrayMoon.App.Models;

public class GitHubOrganizationDto
{
    [JsonPropertyName("login")]
    public string Login { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

public class GitHubRepositoryOwnerDto
{
    [JsonPropertyName("login")]
    public string Login { get; set; } = string.Empty;
}

public class GitHubRepositoryDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("node_id")]
    public string NodeId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("full_name")]
    public string FullName { get; set; } = string.Empty;

    [JsonPropertyName("private")]
    public bool Private { get; set; }

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }

    [JsonPropertyName("clone_url")]
    public string CloneUrl { get; set; } = string.Empty;

    [JsonPropertyName("owner")]
    public GitHubRepositoryOwnerDto Owner { get; set; } = new();

    [JsonPropertyName("topics")]
    public List<string> Topics { get; set; } = new();

    [JsonPropertyName("fork")]
    public bool Fork { get; set; }

    [JsonPropertyName("parent")]
    public GitHubRepositoryParentDto? Parent { get; set; }
}

public class GitHubRepositoryParentDto
{
    [JsonPropertyName("full_name")]
    public string FullName { get; set; } = string.Empty;

    [JsonPropertyName("clone_url")]
    public string CloneUrl { get; set; } = string.Empty;
}

public class GitHubWorkflowDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;
}

public class GitHubWorkflowsResponse
{
    [JsonPropertyName("workflows")]
    public List<GitHubWorkflowDto> Workflows { get; set; } = new();
}

public class GitHubWorkflowRunDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("workflow_id")]
    public long WorkflowId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("event")]
    public string Event { get; set; } = string.Empty;

    [JsonPropertyName("head_branch")]
    public string? HeadBranch { get; set; }

    /// <summary>Commit SHA the run was started for. Used only to correlate a run with a known push commit.</summary>
    [JsonPropertyName("head_sha")]
    public string? HeadSha { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }

    /// <summary>
    /// Last change GitHub made to the run. Not a recency signal and not the end time: GitHub rewrites it on runs
    /// months old (issue 560). Pick the newest run with <see cref="GitHubWorkflowRunRecency.NewestFirst"/> and take
    /// a finished run's length from <c>GitHubService.GetWorkflowRunDurationAsync</c>.
    /// </summary>
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>When the run was created. Never changes, also not on a re-run; GitHub lists runs newest first by it.</summary>
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>When this attempt started running. Null while the run is still queued. Resets on re-run.</summary>
    [JsonPropertyName("run_started_at")]
    public DateTimeOffset? RunStartedAt { get; set; }

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = string.Empty;

    /// <summary>Attempt number, 1 for the first run and one more for each re-run.</summary>
    [JsonPropertyName("run_attempt")]
    public int RunAttempt { get; set; }

    /// <summary>Counts the runs of one workflow; a re-run keeps it. A higher number is a newer run.</summary>
    [JsonPropertyName("run_number")]
    public long RunNumber { get; set; }

    /// <summary>The check suite that holds the check runs (jobs) of this run.</summary>
    [JsonPropertyName("check_suite_id")]
    public long? CheckSuiteId { get; set; }

    /// <summary>The repository the run belongs to.</summary>
    [JsonPropertyName("repository")]
    public GitHubWorkflowRunRepositoryDto? Repository { get; set; }

    /// <summary>The repository the run's branch is in. For a pull request from a fork it is the fork, not <see cref="Repository"/>.</summary>
    [JsonPropertyName("head_repository")]
    public GitHubWorkflowRunRepositoryDto? HeadRepository { get; set; }
}

public class GitHubWorkflowRunRepositoryDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }
}

/// <summary>GET /repos/{owner}/{repo}/actions/runs/{run_id}/timing</summary>
public sealed class GitHubWorkflowRunTimingDto
{
    /// <summary>Wall-clock length of the run's latest attempt.</summary>
    [JsonPropertyName("run_duration_ms")]
    public long? RunDurationMs { get; set; }
}

public class GitHubWorkflowRunsResponse
{
    [JsonPropertyName("total_count")]
    public int TotalCount { get; set; }

    [JsonPropertyName("workflow_runs")]
    public List<GitHubWorkflowRunDto> WorkflowRuns { get; set; } = new();
}

/// <summary>GET /repos/{owner}/{repo}/actions/runs/{run_id}/jobs</summary>
public sealed class GitHubWorkflowJobsResponse
{
    [JsonPropertyName("total_count")]
    public int TotalCount { get; set; }

    [JsonPropertyName("jobs")]
    public List<GitHubWorkflowJobDto> Jobs { get; set; } = new();
}

public sealed class GitHubWorkflowJobDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; set; }

    [JsonPropertyName("steps")]
    public List<GitHubWorkflowJobStepDto> Steps { get; set; } = new();
}

public sealed class GitHubWorkflowJobStepDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }

    [JsonPropertyName("number")]
    public long Number { get; set; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; set; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>Single file from GET /repos/{owner}/{repo}/contents/{path}.</summary>
public sealed class GitHubContentResponse
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("encoding")]
    public string? Encoding { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }
}

public sealed class GitHubUserDto
{
    [JsonPropertyName("login")]
    public string? Login { get; set; }

    /// <summary>"User" for human accounts, "Bot" for GitHub Apps and automation accounts.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }
}

/// <summary>Pull request list item from GET /repos/{owner}/{repo}/pulls.</summary>
public class GitHubPullRequestDto
{
    [JsonPropertyName("number")]
    public int Number { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("merged_at")]
    public DateTimeOffset? MergedAt { get; set; }

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("head")]
    public GitHubPullRequestHeadDto? Head { get; set; }

    [JsonPropertyName("mergeable")]
    public bool? Mergeable { get; set; }

    [JsonPropertyName("mergeable_state")]
    public string? MergeableState { get; set; }

    [JsonPropertyName("changed_files")]
    public int? ChangedFiles { get; set; }

    [JsonPropertyName("user")]
    public GitHubUserDto? User { get; set; }

    [JsonPropertyName("base")]
    public GitHubPullRequestHeadDto? Base { get; set; }

    [JsonPropertyName("requested_reviewers")]
    public List<GitHubUserDto>? RequestedReviewers { get; set; }

    [JsonPropertyName("requested_teams")]
    public List<GitHubTeamDto>? RequestedTeams { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }
}

public class GitHubPullRequestHeadDto
{
    [JsonPropertyName("ref")]
    public string Ref { get; set; } = string.Empty;

    [JsonPropertyName("sha")]
    public string? Sha { get; set; }
}

/// <summary>Body for POST /repos/{owner}/{repo}/pulls.</summary>
public sealed class GitHubCreatePullRequestRequestDto
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("head")]
    public string Head { get; set; } = string.Empty;

    [JsonPropertyName("base")]
    public string Base { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Body { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }
}

/// <summary>Body for PATCH /repos/{owner}/{repo}/pulls/{pull_number} when only the title is changing.</summary>
public sealed class GitHubUpdatePullRequestTitleRequestDto
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;
}

/// <summary>Body for POST /repos/{owner}/{repo}/pulls/{pull_number}/requested_reviewers.</summary>
public sealed class GitHubRequestReviewersRequestDto
{
    [JsonPropertyName("reviewers")]
    public List<string> Reviewers { get; set; } = new();

    [JsonPropertyName("team_reviewers")]
    public List<string> TeamReviewers { get; set; } = new();
}

/// <summary>Item from GET /repos/{owner}/{repo}/collaborators.</summary>
public sealed class GitHubCollaboratorDto
{
    [JsonPropertyName("login")]
    public string Login { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;
}

/// <summary>Item from GET /repos/{owner}/{repo}/teams.</summary>
public sealed class GitHubTeamDto
{
    [JsonPropertyName("slug")]
    public string Slug { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

/// <summary>One active rule of GET /repos/{owner}/{repo}/rules/branches/{branch}. Only what limits the merge method is read.</summary>
public sealed class GitHubBranchRuleDto
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("parameters")]
    public GitHubBranchRuleParametersDto? Parameters { get; set; }
}

public sealed class GitHubBranchRuleParametersDto
{
    /// <summary>The methods a <c>pull_request</c> rule permits (merge, squash, rebase). Null when the rule does not limit them.</summary>
    [JsonPropertyName("allowed_merge_methods")]
    public List<string>? AllowedMergeMethods { get; set; }
}

/// <summary>Subset of GET /repos/{owner}/{repo} used to determine which merge methods GitHub currently permits for this repository.</summary>
public sealed class GitHubRepositoryMergeSettingsDto
{
    [JsonPropertyName("allow_merge_commit")]
    public bool? AllowMergeCommit { get; set; }

    [JsonPropertyName("allow_squash_merge")]
    public bool? AllowSquashMerge { get; set; }

    [JsonPropertyName("allow_rebase_merge")]
    public bool? AllowRebaseMerge { get; set; }

    /// <summary>Whether the repository is archived. Null when the answer does not say.</summary>
    [JsonPropertyName("archived")]
    public bool? Archived { get; set; }
}

/// <summary>Item from GET /repos/{owner}/{repo}/pulls/{pull_number}/reviews.</summary>
public sealed class GitHubPullRequestReviewDto
{
    [JsonPropertyName("user")]
    public GitHubUserDto? User { get; set; }

    /// <summary>APPROVED, CHANGES_REQUESTED, COMMENTED, DISMISSED, or PENDING.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("submitted_at")]
    public DateTimeOffset? SubmittedAt { get; set; }
}

/// <summary>GET /repos/{owner}/{repo}/commits/{ref}/check-runs</summary>
public sealed class GitHubCheckRunsResponse
{
    [JsonPropertyName("total_count")]
    public int TotalCount { get; set; }

    [JsonPropertyName("check_runs")]
    public List<GitHubCheckRunDto> CheckRuns { get; set; } = new();
}

public sealed class GitHubCheckRunDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>queued, in_progress, completed.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    /// <summary>success, failure, neutral, cancelled, skipped, timed_out, action_required, or null while not completed.</summary>
    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; set; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The suite the run belongs to: one per workflow run, so a push and a pull request of the same commit have their own.</summary>
    [JsonPropertyName("check_suite")]
    public GitHubCheckSuiteRefDto? CheckSuite { get; set; }

    /// <summary>Browser URL for this check run. GitHub Actions jobs typically land on <c>/actions/runs/{runId}/job/{jobId}</c>.</summary>
    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }
}

/// <summary>The <c>check_suite</c> of a check run.</summary>
public sealed class GitHubCheckSuiteRefDto
{
    [JsonPropertyName("id")]
    public long? Id { get; set; }
}

/// <summary>Body for PUT /repos/{owner}/{repo}/pulls/{pull_number}/merge.</summary>
public sealed class GitHubMergePullRequestRequestDto
{
    /// <summary>merge, squash, or rebase.</summary>
    [JsonPropertyName("merge_method")]
    public string MergeMethod { get; set; } = string.Empty;

    /// <summary>Expected head SHA. GitHub returns 409 if the branch has moved since this value was read, preventing an unintended merge of newer commits.</summary>
    [JsonPropertyName("sha")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha { get; set; }
}

/// <summary>Response from PUT /repos/{owner}/{repo}/pulls/{pull_number}/merge.</summary>
public sealed class GitHubMergePullRequestResponseDto
{
    [JsonPropertyName("sha")]
    public string? Sha { get; set; }

    [JsonPropertyName("merged")]
    public bool Merged { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
