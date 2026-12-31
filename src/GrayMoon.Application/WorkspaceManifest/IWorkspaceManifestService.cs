namespace GrayMoon.Application.WorkspaceManifest;

// Inside the namespace, so WorkspaceManifest binds to the type and not to this namespace.
using GrayMoon.Common.Manifest;

/// <summary>
/// Keeps the Workspace definition of a Workspace in step with its database: builds it, writes it, detects drift. The
/// file's name, format and parsing belong to <see cref="IWorkspaceManifestFile"/>.
/// </summary>
public interface IWorkspaceManifestService
{
    Task<WorkspaceManifest> BuildFromDatabaseAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the three shared files of the target checkout as one step: the Workspace definition, then the managed
    /// <c>.gitignore</c> section and, when the definition has <c>"codegraph": true</c>, <c>codegraph.json</c>. The definition
    /// on disk owns the repository list; only <paramref name="edit"/> adds or removes a repository. The two dependent
    /// files list what the new definition lists. A definition that exists and cannot be read stops the write and no file
    /// changes; without one, all Sources are listed. Does nothing when there is no Workspace repository. Cancellation is
    /// looked at until the definition is sent and never after that. Never throws except for that cancellation.
    /// </summary>
    Task<WorkspaceSharedFilesResult> WriteSharedFilesAsync(int workspaceId, WorkspaceDefinitionEdit edit, CancellationToken cancellationToken = default);

    /// <summary>Writes the Workspace definition only, without adding or removing a repository (Restore).</summary>
    Task<OperationResult> WriteAuthoritativeManifestAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates tag pins on existing repository entries in <c>graymoon.json</c> and writes the file when it changed.
    /// Does not create a git commit. Does nothing when the Workspace has no Workspace repository.
    /// </summary>
    Task<OperationResult> SetRepositoryTagPinsAsync(int workspaceId, IReadOnlyList<WorkspaceRepositoryTagPinChange> changes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the branch and commit of read-only repositories on existing entries in <c>graymoon.json</c> and writes
    /// the file when it changed. Does not create a git commit. Does nothing when the Workspace has no Workspace
    /// repository. Returns a failed result instead of throwing; an entry that is not read-only in the file is a failure.
    /// </summary>
    Task<OperationResult> SetRepositoryReferenceRevisionsAsync(int workspaceId, IReadOnlyList<WorkspaceRepositoryReferenceRevisionChange> changes, CancellationToken cancellationToken = default);
    /// <summary>
    /// Replaces <c>versionFiles</c> in <c>graymoon.json</c> with the version configurations in the database and writes
    /// the file when it changed. Nothing else in the file changes. Does not create a git commit. Does nothing when the
    /// Workspace has no Workspace repository; fails when the definition is missing or cannot be read. Writes only while
    /// the file still has <paramref name="expectedSha256"/> (<see cref="WorkspaceVersionFilesState.Sha256"/> of the
    /// check the caller acted on), so an edit made outside GrayMoon since then is never overwritten.
    /// </summary>
    Task<OperationResult> WriteVersionFilesAsync(int workspaceId, string? expectedSha256, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compares <c>versionFiles</c> of the <c>graymoon.json</c> on disk (special Workspace) with the version
    /// configurations in the database. Changes nothing. Never throws except for cancellation.
    /// </summary>
    Task<WorkspaceVersionFilesState> CheckVersionFilesAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the version configurations equal to <c>versionFiles</c> on disk: adds and replaces like
    /// <see cref="MergeVersionFilesFromDefinitionAsync"/> and also removes the configurations of linked repositories
    /// the file does not list. The Workspace files themselves stay. Fails without changing anything when the file is
    /// missing or cannot be read. Only on the user's explicit request.
    /// </summary>
    Task<OperationResult> ReloadVersionFilesFromDefinitionAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges version files of a Workspace definition into the database (Restore): the definition is the source of
    /// truth, so its pattern replaces an existing configuration of the same file, and a missing Workspace file is
    /// added. Configurations the definition does not list are kept. Returns the entries whose repository is not
    /// linked to the Workspace (<c>repository/path</c>); those are skipped.
    /// </summary>
    Task<IReadOnlyList<string>> MergeVersionFilesIntoDatabaseAsync(int workspaceId, IReadOnlyList<WorkspaceManifestVersionFile>? versionFiles, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads <c>versionFiles</c> from the <c>graymoon.json</c> in the root of the Workspace repository of the special
    /// Workspace and merges them into the database with <see cref="MergeVersionFilesIntoDatabaseAsync"/>. No other
    /// repository is searched. Does nothing (success) when the Workspace has no Workspace repository, the file is
    /// absent, or it lists no version files; fails when the file cannot be read or parsed.
    /// </summary>
    Task<OperationResult> MergeVersionFilesFromDefinitionAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the managed <c>.gitignore</c> section with the repositories that the definition of the target checkout lists,
    /// or with the Sources when there is no definition. Fails when the definition cannot be read.
    /// </summary>
    Task<OperationResult> WriteManagedGitIgnoreAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when CodeGraph is on for this computer: <c>"codegraph": true</c> in <c>graymoon.local.json</c>, else in the
    /// Workspace definition (<c>graymoon.json</c> of the target context). False when the effective value is false or
    /// absent, when there is no Workspace repository, or when it cannot be read. Never throws.
    /// </summary>
    Task<bool> IsCodeGraphEnabledAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The effective CodeGraph switch: this computer's <c>codegraph</c> (<c>graymoon.local.json</c>), else the shared one
    /// (<c>graymoon.json</c>). Null when neither sets it, there is no Workspace repository, or it cannot be read. Never
    /// throws. An explicit false turns the integration off; null does not.
    /// </summary>
    Task<bool?> GetCodeGraphSwitchAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The shared CodeGraph switch of <c>graymoon.json</c> only. It alone decides whether GrayMoon maintains the shared
    /// <c>codegraph.json</c>; this computer's override of the switch never changes a tracked file. Never throws.
    /// </summary>
    Task<bool?> GetSharedCodeGraphSwitchAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        GetCodeGraphSwitchAsync(workspaceId, cancellationToken);

    /// <summary>The CodeGraph switch with its shared value, this computer's override and the effective result. Never throws.</summary>
    async Task<WorkspaceSwitchSetting> GetCodeGraphSettingAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var shared = await GetCodeGraphSwitchAsync(workspaceId, cancellationToken);
        return new WorkspaceSwitchSetting(shared, null, new WorkspaceEffectiveSwitch(shared, shared is null ? WorkspaceSettingSource.Default : WorkspaceSettingSource.Shared));
    }

    /// <summary>
    /// Sets this computer's CodeGraph switch in <c>graymoon.local.json</c> (null: use the shared one). Changes no tracked
    /// file. Fails when there is no Workspace repository or the local file cannot be written.
    /// </summary>
    Task<OperationResult> SetCodeGraphLocalAsync(int workspaceId, bool? enabled, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Fail("Settings for this computer are not available."));

    /// <summary>
    /// Writes <c>"codegraph": true</c> or <c>false</c> into <c>graymoon.json</c> and leaves every other property alone.
    /// Fails when the Workspace has no Workspace repository or the definition cannot be read. Does not delete an index.
    /// </summary>
    Task<OperationResult> SetCodeGraphEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="SetCodeGraphEnabledAsync"/>, and in the same write <c>codegraphExcludeBuildOutput</c>. Null leaves that
    /// setting as the file has it.
    /// </summary>
    Task<OperationResult> SetCodeGraphForTeamAsync(int workspaceId, bool enabled, bool? excludeBuildOutput, CancellationToken cancellationToken = default) =>
        excludeBuildOutput is null
            ? SetCodeGraphEnabledAsync(workspaceId, enabled, cancellationToken)
            : Task.FromResult(OperationResult.Fail("The build output setting is not available."));

    /// <summary>
    /// The setting "Exclude build output" with its shared value, this computer's override and the effective result. No
    /// effective value: GrayMoon leaves <c>exclude</c> in <c>codegraph.json</c> as it is. Never throws.
    /// </summary>
    Task<WorkspaceSwitchSetting> GetCodeGraphBuildOutputSettingAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorkspaceSwitchSetting(null, null, default));

    /// <summary>Sets this computer's "Exclude build output" in <c>graymoon.local.json</c> (null: use the shared one). Changes no tracked file itself.</summary>
    Task<OperationResult> SetCodeGraphBuildOutputLocalAsync(int workspaceId, bool? excluded, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Fail("Settings for this computer are not available."));

    /// <summary>
    /// Changes only the build output patterns in the <c>codegraph.json</c> of the target checkout, as the effective setting
    /// says. Does nothing when the file is not there. The file is tracked by Git, also when the setting is this computer's.
    /// </summary>
    Task<OperationResult> WriteCodeGraphBuildOutputAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Fail("The build output setting is not available."));

    /// <summary>
    /// The effective "Let AI agents use GrayMoon" switch (<c>"mcp"</c>): this computer's (<c>graymoon.local.json</c>),
    /// else the shared one (<c>graymoon.json</c>). Null when neither sets it, when there is no Workspace repository, or
    /// the definition cannot be read. Never throws. Also brings this computer's copy of the switch
    /// (<c>Workspaces.McpEnabled</c>, which the agent endpoint reads) in step with the files; a local file that cannot be
    /// trusted stores off. It never authorizes a client by itself: the grants still decide.
    /// </summary>
    Task<bool?> GetMcpSwitchAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The "mcp" switch with its shared value, this computer's override and the effective result, refreshing the stored
    /// copy like <see cref="GetMcpSwitchAsync"/>. Null when the definition cannot be read. Never throws.
    /// </summary>
    async Task<WorkspaceSwitchSetting?> GetMcpSettingAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var shared = await GetMcpSwitchAsync(workspaceId, cancellationToken);
        return new WorkspaceSwitchSetting(shared, null, new WorkspaceEffectiveSwitch(shared, shared is null ? WorkspaceSettingSource.Default : WorkspaceSettingSource.Shared));
    }

    /// <summary>
    /// Sets this computer's "mcp" switch in <c>graymoon.local.json</c> (null: use the shared one) and refreshes the stored
    /// copy. Writes no client file. Fails when there is no Workspace repository or the local file cannot be written.
    /// </summary>
    Task<OperationResult> SetMcpLocalAsync(int workspaceId, bool? enabled, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Fail("Settings for this computer are not available."));

    /// <summary>
    /// The effective <c>ai</c> section: the per-provider model choices of the Workspace definition (<c>graymoon.json</c>),
    /// with each provider this computer lists in <c>graymoon.local.json</c> replaced by its entry. Null with no error when
    /// there is no Workspace repository and no section in either file; an error when either file exists but cannot be
    /// read or parsed, so the caller never silently ignores a broken file.
    /// </summary>
    Task<(WorkspaceManifestAi? Ai, string? Error)> ReadAiAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records in this computer's <c>graymoon.local.json</c> that <paramref name="providerId"/> was used with
    /// <paramref name="model"/> (null: the CLI default, written without a model), unless the effective <c>ai</c> section
    /// already names a model for it. Never writes the shared <c>graymoon.json</c>, so an AI run leaves no change to commit.
    /// Succeeds without writing when the Workspace has no Workspace repository. Never throws.
    /// </summary>
    Task<OperationResult> RecordAiProviderInUseAsync(int workspaceId, string providerId, string? model, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <c>codegraph.json</c> into the Workspace repository of <paramref name="contextId"/>, or of the target
    /// checkout when null. Its <c>include</c> lists the repositories of the definition in that checkout, or the Sources
    /// when there is no definition. Fails when the definition cannot be read. Does not check the <c>codegraph</c>
    /// setting; does nothing when the Workspace has no Workspace repository.
    /// </summary>
    Task<WorkspaceCodeGraphConfigResult> WriteCodeGraphConfigAsync(int workspaceId, Features.WorkspaceFeatureContextId? contextId = null, CancellationToken cancellationToken = default);
    Task<WorkspaceManifestDrift> DetectDriftAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same service, reading and writing the Workspace repository checkout of <paramref name="contextId"/>
    /// (a Feature's worktree) wherever this service otherwise uses the special Workspace. Workspace settings opened
    /// from a context use it, so <c>graymoon.json</c>, <c>.gitignore</c> and <c>codegraph.json</c> change in the
    /// folder the user is working in and the special Workspace's files are left alone. The database is not
    /// per-context. A test double that keeps no files returns itself.
    /// </summary>
    IWorkspaceManifestService ForContext(Features.WorkspaceFeatureContextId contextId) => this;
}
