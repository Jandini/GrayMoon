using System.ComponentModel.DataAnnotations;
using GrayMoon.Abstractions.Workspaces;

namespace GrayMoon.App.Models;

public class Workspace
{
    public int WorkspaceId { get; set; }

    [Required]
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    public bool IsDefault { get; set; }

    [MaxLength(500)]
    public string? RootPath { get; set; }

    public DateTime? LastSyncedAt { get; set; }

    public bool IsInSync { get; set; }

    public bool ExcludeAiWorkflows { get; set; } = true;

    /// <summary>
    /// One of the three independent profile axes: whether this Workspace does .NET project and NuGet
    /// package discovery, dependency levels and dependency-aware push, or is a plain multi-repository
    /// Git Workspace. It says nothing about versioning or CI, which are their own axes.
    /// </summary>
    /// <remarks>
    /// The model defaults are deliberately Basic/None/None so a brand-new database created by
    /// EnsureCreated() starts clean; <c>MigrateWorkspaceProfileColumnsAsync</c> backfills the rows of an
    /// existing database to the .NET triple instead, because every pre-profile Workspace must keep
    /// behaving exactly as it does today.
    /// </remarks>
    public WorkspaceType Type { get; set; } = WorkspaceType.Basic;

    /// <summary>
    /// One of the three independent profile axes: how repository versions are calculated. Independent of
    /// <see cref="Type"/> - a Basic Workspace may still use GitVersion.
    /// </summary>
    public WorkspaceVersioningMode VersioningMode { get; set; } = WorkspaceVersioningMode.None;

    /// <summary>
    /// One of the three independent profile axes: which CI system this Workspace is integrated with.
    /// Independent of <see cref="Type"/> and of GitHub source control, which stays available with no CI.
    /// </summary>
    public WorkspaceCiProvider CiProvider { get; set; } = WorkspaceCiProvider.None;

    /// <summary>Persisted GrayMoon-managed Feature storage root for this Workspace (e.g. C:\Users\name\.graymoon\AVR\features). Set on first Feature creation from the global Feature storage setting; not relocated when that setting or the Workspace name changes.</summary>
    [MaxLength(1000)]
    public string? ManagedFeatureStorageRoot { get; set; }

    /// <summary>
    /// Whether a Source repository added to this Workspace later starts as a reference (read-only) repository on this
    /// computer: <see cref="LocalReferenceDefault"/> when set, else <see cref="SharedReferenceDefault"/>. It is a default
    /// for new links only; it never changes an existing link and is not an input of the policy. Written only through
    /// <c>WorkspaceReferenceProjection</c>.
    /// </summary>
    public bool ReferenceDefault { get; set; }

    /// <summary>The shared default (<c>workspace.reference</c> of graymoon.json). The Workspace definition is built from it.</summary>
    public bool SharedReferenceDefault { get; set; }

    /// <summary>This computer's default (<c>workspace.reference</c> of graymoon.local.json); null inherits the shared one.</summary>
    public bool? LocalReferenceDefault { get; set; }

    /// <summary>
    /// Why this computer's settings (graymoon.local.json) are not in effect as written: the file cannot be read or is
    /// tracked by Git, or a repository it makes read only is waiting for its checkouts to be safe. Null when none.
    /// Separate from <see cref="ManifestDriftDetectedAt"/>: it is never shared drift.
    /// </summary>
    public string? LocalSettingsProblem { get; set; }

    /// <summary>Set when the Workspace repository definition file (graymoon.json) was last found to differ from this Workspace; null when in agreement or never checked. Reconciliation state, not Git state.</summary>
    public DateTime? ManifestDriftDetectedAt { get; set; }

    /// <summary>
    /// The AI provider (<c>claude</c>, <c>codex</c>, <c>cursor</c>) pinned on this machine for generating commit messages and
    /// pull request text in this Workspace; null when none is pinned. Local state only: never written to graymoon.json.
    /// </summary>
    [MaxLength(32)]
    public string? PinnedAiProviderId { get; set; }

    /// <summary>
    /// "Let AI agents use GrayMoon": whether MCP grants may see and act in this Workspace. The switch is written to
    /// <c>graymoon.json</c> as <c>"mcp": true</c> together with this column; the column is what every MCP request is
    /// authorized against, so a request never needs the Worker to read the file.
    /// </summary>
    public bool McpEnabled { get; set; }

    /// <summary>
    /// This computer's copy of <c>"agentSkills"</c> in <c>graymoon.json</c>: whether GrayMoon installs and updates its own
    /// agent skills while <see cref="McpEnabled"/> is on. True when the property is absent. Lets the skills updater skip
    /// a Workspace without reading the file.
    /// </summary>
    public bool AgentSkillsEnabled { get; set; } = true;

    public ICollection<WorkspaceRepositoryLink> Repositories { get; set; } = new List<WorkspaceRepositoryLink>();
}
