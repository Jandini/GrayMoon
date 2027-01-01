using System.Collections.Concurrent;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common.Git;
using GrayMoon.Abstractions.Exceptions;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Git;

public sealed partial class WorkspaceGitService
{
    /// <summary>Maps the App's project model onto the wire shape carried by <see cref="RepositoryStateSnapshot"/>. An empty (not null) input stays empty, since a probed empty scan is meaningful.</summary>
    private static List<RepositorySyncProjectNotification>? ToProjectNotifications(IReadOnlyList<SyncProjectInfo>? projects)
    {
        if (projects == null)
            return null;
        return projects
            .Select(p => new RepositorySyncProjectNotification
            {
                Name = p.ProjectName,
                ProjectType = (int)p.ProjectType,
                ProjectPath = p.ProjectFilePath,
                TargetFramework = p.TargetFramework,
                PackageId = p.PackageId,
                PackageReferences = (p.PackageReferences ?? [])
                    .Select(pr => new RepositorySyncPackageReferenceNotification { Name = pr.Name, Version = pr.Version })
                    .ToList()
            })
            .ToList();
    }

    /// <summary>
    /// A payload is read also when the response failed: the Worker marks the response of a failed command as failed, and only
    /// the payload says whether a checkout is left and how GitHub SSO can be authorized. Without one there was no answer.
    /// </summary>
    private static RepoGitVersionInfo ParseSyncRepositoryResponse(WorkerCommandResponse response)
    {
        if (response.Data == null || ReadSyncPayload(response.Data) is not { } payload)
        {
            var transportError = RedactAndBound(response.Error, MaxFailureLength) ?? "Sync failed";
            return new RepoGitVersionInfo
            {
                Version = "-",
                Branch = "-",
                ErrorMessage = transportError,
                FatalSyncFailure = true,
                Snapshot = new RepositoryStateSnapshot
                {
                    ErrorMessage = transportError,
                    FatalSyncFailure = true,
                }
            };
        }

        var version = payload.Version;
        var branch = payload.Branch;
        var tag = payload.Tag;
        var gitVersionError = payload.GitVersionError;
        var gitFetchError = payload.GitFetchError;
        var commandSucceeded = response.Success && payload.CommandSucceeded;
        var commit = payload.Commit;
        var projectsCount = GetProjects(response.Data);
        var projectsDetail = GetProjectsDetail(response.Data);
        var (outgoingCommits, incomingCommits, defaultBehind, defaultAhead) = GetCommitCounts(response.Data);
        var (localBranches, remoteBranches, defaultBranch, tags, currentTag) = GetBranches(response.Data);
        var (hasUpstream, upstreamProbed) = GetUpstream(response.Data);
        // Prefer Tag from the top-level response, fall back to currentTag from the branches block.
        var resolvedTag = !string.IsNullOrWhiteSpace(tag) ? tag : currentTag;
        var combinedError = CombineRepoErrors(
            payload.ErrorMessage, gitFetchError, gitVersionError, maxLength: commandSucceeded ? MaxWarningLength : MaxFailureLength);
        var fatal = !commandSucceeded;
        if (fatal && string.IsNullOrWhiteSpace(combinedError))
            combinedError = RedactAndBound(response.Error, MaxFailureLength) ?? "Sync failed.";

        var authorizationUrl = GitHubSsoAuthorization.TryValidateAuthorizationUrl(payload.SsoAuthorizationUrl);
        var sso = string.Equals(payload.FailureKind, GitRemoteFailureKind.SsoAuthorizationRequired, StringComparison.Ordinal)
            || GitHubSsoAuthorization.IsSsoRequired(combinedError);
        if (!sso)
            authorizationUrl = null;

        // When the command bailed out (a failed fetch, say) every field below is absent rather than genuinely
        // null, so nothing is marked probed and no column gets cleared on the strength of a null.
        var probed = commandSucceeded;
        var onTag = !string.IsNullOrWhiteSpace(resolvedTag);

        return new RepoGitVersionInfo
        {
            Version = version,
            Branch = branch,
            Tag = resolvedTag,
            Commit = commit,
            Tags = tags,
            Projects = projectsCount,
            ProjectsDetail = projectsDetail,
            OutgoingCommits = outgoingCommits,
            IncomingCommits = incomingCommits,
            DefaultBranchBehindCommits = defaultBehind,
            DefaultBranchAheadCommits = defaultAhead,
            HasUpstream = hasUpstream,
            LocalBranches = localBranches,
            RemoteBranches = remoteBranches,
            DefaultBranch = defaultBranch,
            ErrorMessage = combinedError,
            FatalSyncFailure = fatal,
            NotCloned = fatal && payload.NotCloned,
            SsoAuthorizationRequired = sso,
            SsoAuthorizationUrl = authorizationUrl,
            SsoOAuthApplication = sso ? GitHubSsoAuthorization.CleanLabel(payload.SsoOAuthApplication) : null,
            SsoOrganization = sso ? GitHubSsoAuthorization.CleanLabel(payload.SsoOrganization) : null,
            Snapshot = new RepositoryStateSnapshot
            {
                BranchName = branch,
                CheckedOutTag = resolvedTag,
                HeadCommit = commit,
                GitVersion = version == "-" ? null : version,
                DefaultBranchName = defaultBranch,
                OutgoingCommits = outgoingCommits,
                IncomingCommits = incomingCommits,
                DefaultBranchBehind = defaultBehind,
                DefaultBranchAhead = defaultAhead,
                HasUpstream = onTag ? null : hasUpstream,
                LocalBranches = localBranches?.ToList(),
                RemoteBranches = remoteBranches?.ToList(),
                Tags = tags?.ToList(),
                Projects = HasProjectsBlock(response.Data) ? ToProjectNotifications(projectsDetail) ?? [] : null,
                ErrorMessage = combinedError,
                FatalSyncFailure = fatal,
                NotCloned = fatal && payload.NotCloned,
                IdentityProbed = probed,
                // A reported GitVersion failure is a probe result too: it clears the stored version, which the
                // grid then shows as unresolved, instead of leaving a stale number from before the failure.
                GitVersionProbed = probed && (version != "-" || !string.IsNullOrWhiteSpace(gitVersionError)),
                CommitCountsProbed = probed && !onTag,
                UpstreamProbed = probed && !onTag && upstreamProbed,
                BranchesProbed = probed && localBranches != null,
                ProjectsProbed = probed && HasProjectsBlock(response.Data),
            }
        };
    }

    private static RepoGitVersionInfo ParseRefreshRepositoryVersionResponse(WorkerCommandResponse response)
    {
        if (!response.Success || response.Data == null)
            return new RepoGitVersionInfo { Version = "-", Branch = "-", Snapshot = new RepositoryStateSnapshot() };

        var (version, branch, tag, gitVersionError, gitFetchError, commit) = GetVersionBranch(response.Data);
        var (outgoingCommits, incomingCommits, defaultBehind, defaultAhead) = GetCommitCounts(response.Data);
        var (hasUpstream, remoteBranches, localBranches) = GetRefreshBranchesAndUpstream(response.Data);
        var combinedError = CombineRepoErrors(gitFetchError, gitVersionError);
        var onTag = !string.IsNullOrWhiteSpace(tag);
        return new RepoGitVersionInfo
        {
            Version = version,
            Branch = branch,
            Tag = tag,
            Commit = commit,
            OutgoingCommits = outgoingCommits,
            IncomingCommits = incomingCommits,
            DefaultBranchBehindCommits = defaultBehind,
            DefaultBranchAheadCommits = defaultAhead,
            RemoteBranches = remoteBranches,
            LocalBranches = localBranches,
            ErrorMessage = combinedError,
            Snapshot = new RepositoryStateSnapshot
            {
                BranchName = branch,
                CheckedOutTag = tag,
                // HEAD moves with every commit the update makes; the effective version is decided per HEAD.
                HeadCommit = commit,
                GitVersion = version == "-" ? null : version,
                OutgoingCommits = outgoingCommits,
                IncomingCommits = incomingCommits,
                DefaultBranchBehind = defaultBehind,
                DefaultBranchAhead = defaultAhead,
                // When pinned to a tag there is no branch to compare against.
                HasUpstream = onTag ? null : hasUpstream,
                RemoteBranches = remoteBranches?.ToList(),
                LocalBranches = localBranches?.ToList(),
                ErrorMessage = combinedError,
                IdentityProbed = true,
                GitVersionProbed = version != "-" || !string.IsNullOrWhiteSpace(gitVersionError),
                CommitCountsProbed = !onTag,
                UpstreamProbed = !onTag && hasUpstream.HasValue,
                // This command lists branches but not tags, so it must not replace the persisted refs.
                BranchesProbed = false,
                ProjectsProbed = false,
            }
        };
    }

    /// <summary>Reads the worker's git-config upstream answer plus whether it actually resolved it, so a worker that omits both leaves the persisted flag alone.</summary>
    private static (bool? HasUpstream, bool UpstreamProbed) GetUpstream(object data)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerVersionBranchResponse>(data);
        return (r?.HasUpstream, r?.UpstreamProbed ?? false);
    }

    private static (bool? HasUpstream, IReadOnlyList<string>? RemoteBranches, IReadOnlyList<string>? LocalBranches) GetRefreshBranchesAndUpstream(object data)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerVersionBranchResponse>(data);
        var remote = r?.RemoteBranches?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var local = r?.LocalBranches?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        return (r?.HasUpstream, remote?.Count > 0 ? remote : null, local?.Count > 0 ? local : null);
    }

    private static (string version, string branch, string? tag, string? gitVersionError, string? gitFetchError, string? commit) GetVersionBranch(object data)
    {
        var payload = ReadSyncPayload(data) ?? new SyncCommandPayload();
        return (payload.Version, payload.Branch, payload.Tag, payload.GitVersionError, payload.GitFetchError, payload.Commit);
    }

    private sealed class SyncCommandPayload
    {
        public string Version { get; init; } = "-";
        public string Branch { get; init; } = "-";
        public string? Tag { get; init; }
        public string? Commit { get; init; }
        public string? GitVersionError { get; init; }
        public string? GitFetchError { get; init; }
        public string? ErrorMessage { get; init; }
        public bool CommandSucceeded { get; init; } = true;
        public string? FailureKind { get; init; }
        public string? SsoAuthorizationUrl { get; init; }
        public string? SsoOAuthApplication { get; init; }
        public string? SsoOrganization { get; init; }
        public bool NotCloned { get; init; }
    }

    /// <summary>Null when the payload cannot be read.</summary>
    private static SyncCommandPayload? ReadSyncPayload(object data)
    {
        if (WorkerResponseJson.DeserializeWorkerResponse<WorkerVersionBranchResponse>(data) is not { } r)
            return null;

        // Commands that do not report their own result are treated as successful, which is what they were before.
        var commandSucceeded = r.Success ?? true;
        var tag = string.IsNullOrWhiteSpace(r.Tag) ? null : r.Tag;
        var commit = WorkspaceDefinitionTagPin.IsFullCommitHash(r.Commit)
            ? r.Commit!.Trim().ToLowerInvariant()
            : null;
        return new SyncCommandPayload
        {
            Version = r.Version ?? "-",
            Branch = r.Branch ?? "-",
            Tag = tag,
            Commit = commit,
            GitVersionError = r.GitVersionError,
            GitFetchError = r.GitFetchError,
            ErrorMessage = r.ErrorMessage,
            CommandSucceeded = commandSucceeded,
            FailureKind = r.FailureKind,
            SsoAuthorizationUrl = r.SsoAuthorizationUrl,
            SsoOAuthApplication = r.SsoOAuthApplication,
            SsoOrganization = r.SsoOrganization,
            NotCloned = r.NotCloned,
        };
    }

    private const int MaxWarningLength = 500;

    /// <summary>The text of a failure is what the person acts on: no usual Git text is this long, and an endless one still ends.</summary>
    private const int MaxFailureLength = 4_000;

    /// <summary>Redacts before it cuts: a secret address that is cut in the middle would no longer be recognized.</summary>
    private static string? RedactAndBound(string? text, int maxLength)
    {
        var redacted = GitHubSsoAuthorization.Redact(text);
        return redacted is null || redacted.Length <= maxLength ? redacted : redacted[..maxLength] + "...";
    }

    private static string? CombineRepoErrors(string? fetchError, string? versionError)
        => CombineRepoErrors(null, fetchError, versionError, MaxWarningLength);

    private static string? CombineRepoErrors(string? primary, string? fetchError, string? versionError, int maxLength)
    {
        var parts = new List<string>(3);
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var trimmed = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
            if (trimmed.Length == 0)
                return;
            if (parts.Any(existing => existing.Contains(trimmed, StringComparison.Ordinal) || trimmed.Contains(existing, StringComparison.Ordinal)))
                return;
            parts.Add(trimmed);
        }

        Add(primary);
        Add(fetchError);
        Add(versionError);
        if (parts.Count == 0)
            return null;

        return RedactAndBound(string.Join("\n", parts), maxLength);
    }

    private static int? GetProjects(object data)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerSyncProjectsResponse>(data);
        var projects = r?.Projects;
        if (projects == null) return null;
        return projects.Count > 0 ? projects.Count : null;
    }

    private static (int? Outgoing, int? Incoming, int? DefaultBehind, int? DefaultAhead) GetCommitCounts(object data)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerCommitCountsResponse>(data);
        return (r?.OutgoingCommits, r?.IncomingCommits, r?.DefaultBranchBehind, r?.DefaultBranchAhead);
    }

    private static (IReadOnlyList<string>? LocalBranches, IReadOnlyList<string>? RemoteBranches, string? DefaultBranch, IReadOnlyList<string>? Tags, string? CurrentTag) GetBranches(object data)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerBranchesResponse>(data);
        var local = r?.LocalBranches?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var remote = r?.RemoteBranches?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var defaultBranch = !string.IsNullOrWhiteSpace(r?.DefaultBranch) ? r.DefaultBranch : null;
        var tags = r?.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        var currentTag = !string.IsNullOrWhiteSpace(r?.CurrentTag) ? r.CurrentTag : null;
        return (local, remote, defaultBranch, tags, currentTag);
    }

    private static ProjectType? ComputeRepositoryType(IReadOnlyList<SyncProjectInfo>? projects)
    {
        if (projects == null || projects.Count == 0) return null;
        if (projects.Any(p => p.ProjectType == ProjectType.Service)) return ProjectType.Service;
        if (projects.Any(p => p.ProjectType == ProjectType.Package)) return ProjectType.Package;
        if (projects.Any(p => p.ProjectType == ProjectType.Executable)) return ProjectType.Executable;
        if (projects.Any(p => p.ProjectType == ProjectType.Library)) return ProjectType.Library;
        return ProjectType.Test;
    }

    private static IReadOnlyList<SyncProjectInfo>? GetProjectsDetail(object data)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerSyncProjectsResponse>(data);
        return GetProjectsDetail(r?.Projects);
    }

    /// <summary>
    /// Whether the response carried a project list at all. <see cref="GetProjectsDetail(object)"/> folds an
    /// empty list into null, which cannot be told apart from "the worker never scanned"; a probe marker needs
    /// exactly that distinction.
    /// </summary>
    /// <summary>
    /// Project list of a successful scan for reconciliation: null when the response carried no project list (not scanned,
    /// so nothing may be pruned), an empty list when the scan ran and found none (authoritative, stale rows are removed).
    /// </summary>
    private static IReadOnlyList<SyncProjectInfo>? GetAuthoritativeProjectsDetail(object? data)
    {
        if (data == null || !HasProjectsBlock(data))
            return null;
        return GetProjectsDetail(data) ?? [];
    }

    private static bool HasProjectsBlock(object data)
        => WorkerResponseJson.DeserializeWorkerResponse<WorkerSyncProjectsResponse>(data)?.Projects != null;

    private static IReadOnlyList<SyncProjectInfo>? GetProjectsDetail(List<WorkerProjectDto>? projects)
    {
        if (projects == null || projects.Count == 0) return null;
        var list = new List<SyncProjectInfo>();
        foreach (var p in projects)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) continue;
            var projectType = p.ProjectType >= 0 && p.ProjectType <= 4 ? (ProjectType)p.ProjectType : ProjectType.Library;
            var packageRefs = (p.PackageReferences ?? new List<WorkerPackageRefDto>())
                .Where(pr => !string.IsNullOrWhiteSpace(pr.Name))
                .Select(pr => new SyncPackageReference(pr.Name!.Trim(), pr.Version ?? ""))
                .ToList();
            list.Add(new SyncProjectInfo(
                p.Name,
                projectType,
                p.ProjectPath ?? "",
                p.TargetFramework ?? "",
                p.PackageId,
                packageRefs));
        }
        return list.Count > 0 ? list : null;
    }

    private static RepoSyncStatus ParseGetRepositoryVersionToStatus(object data, string? persistedVersion, string? persistedBranch)
    {
        var r = WorkerResponseJson.DeserializeWorkerResponse<WorkerGetRepositoryVersionResponse>(data);
        if (r == null || !r.Exists)
            return RepoSyncStatus.NotCloned;
        if (string.IsNullOrEmpty(r.Branch))
            return RepoSyncStatus.VersionMismatch;
        // A workspace that does not version its repositories has no version to compare, so only the branch
        // decides. An older worker omits the flag, which still means it ran a provider and so an empty
        // version is a failure.
        if (r.VersionProbed == false)
            return r.Branch == persistedBranch ? RepoSyncStatus.InSync : RepoSyncStatus.VersionMismatch;
        if (string.IsNullOrEmpty(r.Version))
            return RepoSyncStatus.VersionMismatch;
        return (r.Version == persistedVersion && r.Branch == persistedBranch) ? RepoSyncStatus.InSync : RepoSyncStatus.VersionMismatch;
    }
}
