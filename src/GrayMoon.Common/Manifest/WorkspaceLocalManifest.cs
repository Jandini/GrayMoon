using System.Text;
using System.Text.Json;
using GrayMoon.Common.Git;

namespace GrayMoon.Common.Manifest;

/// <summary>
/// The personal settings of one Workspace checkout (<c>graymoon.local.json</c> next to <c>graymoon.json</c> in the root of
/// the Workspace repository). Sparse: every property is an override of the shared definition, and an absent or null one
/// inherits it. The file is never committed (the managed <c>.gitignore</c> section and the local Git exclude ignore it) and
/// never holds a credential, a path, a grant or a token. Schema version 1, independent of <c>graymoon.json</c>'s version.
/// Read and written only through <see cref="WorkspaceLocalManifestFile"/>.
/// </summary>
/// <param name="CodeGraph"><c>codegraph</c>: this computer's CodeGraph switch; null inherits the shared one.</param>
/// <param name="Mcp"><c>mcp</c>: this computer's "Let AI agents use GrayMoon"; null inherits. It never authorizes a client.</param>
/// <param name="ReferenceDefault"><c>workspace.reference</c>: whether a Source added later starts read only here; null inherits.</param>
/// <param name="Ai"><c>ai.providers</c>: per-provider model overrides, merged into the shared ones by provider id.</param>
/// <param name="Repositories"><c>repositories</c>: per-repository read only overrides, keyed by normalized repository URL.</param>
/// <param name="CodeGraphExcludeBuildOutput"><c>codegraphExcludeBuildOutput</c>: whether <c>codegraph.json</c> excludes build output; null inherits.</param>
public sealed record WorkspaceLocalManifest(
    bool? CodeGraph = null,
    bool? Mcp = null,
    bool? ReferenceDefault = null,
    IReadOnlyList<WorkspaceManifestAiProvider>? Ai = null,
    IReadOnlyList<WorkspaceLocalRepository>? Repositories = null,
    bool? CodeGraphExcludeBuildOutput = null)
{
    public const int SchemaVersion = 1;

    public static WorkspaceLocalManifest Empty { get; } = new();

    /// <summary>True when the file holds no override at all.</summary>
    public bool IsEmpty =>
        CodeGraph is null && CodeGraphExcludeBuildOutput is null && Mcp is null && ReferenceDefault is null
        && Ai is not { Count: > 0 } && Repositories is not { Count: > 0 };

    /// <summary>The override of one repository, or null when it has none.</summary>
    public WorkspaceLocalRepository? Repository(string repositoryUrl)
    {
        var key = RepositoryUrlIdentity.NormalizeRepositoryUrl(repositoryUrl);
        return (Repositories ?? []).FirstOrDefault(r =>
            string.Equals(RepositoryUrlIdentity.NormalizeRepositoryUrl(r.RepositoryUrl), key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The file with the read only override of one repository set to <paramref name="reference"/> and its local revision
    /// to <paramref name="revision"/>. Null for both removes the repository's entry. A revision is kept only with
    /// <c>reference: true</c>.
    /// </summary>
    public WorkspaceLocalManifest WithRepository(string repositoryUrl, bool? reference, WorkspaceLocalReferenceRevision? revision)
    {
        var key = RepositoryUrlIdentity.NormalizeRepositoryUrl(repositoryUrl);
        var list = (Repositories ?? [])
            .Where(r => !string.Equals(RepositoryUrlIdentity.NormalizeRepositoryUrl(r.RepositoryUrl), key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (reference is not null)
            list.Add(new WorkspaceLocalRepository(key, reference, reference == true ? revision : null));
        return this with { Repositories = list.Count > 0 ? list : null };
    }

    /// <summary>The file with the local revision of a locally read only repository replaced. Others are left alone.</summary>
    public WorkspaceLocalManifest WithReferenceRevision(string repositoryUrl, WorkspaceLocalReferenceRevision revision)
    {
        var entry = Repository(repositoryUrl);
        return entry is { Reference: true }
            ? WithRepository(entry.RepositoryUrl, true, revision)
            : this;
    }
}

/// <summary>One <c>repositories</c> entry: a read only override and, with <c>reference: true</c>, the revision this computer recorded.</summary>
public sealed record WorkspaceLocalRepository(string RepositoryUrl, bool? Reference, WorkspaceLocalReferenceRevision? ReferenceRevision = null);

/// <summary>The branch and full commit hash of a repository that is read only on this computer only.</summary>
public sealed record WorkspaceLocalReferenceRevision(string Branch, string Commit);

/// <summary>Where an effective value came from.</summary>
public enum WorkspaceSettingSource
{
    /// <summary>Neither file sets it: GrayMoon's default.</summary>
    Default,

    /// <summary><c>graymoon.json</c>, shared by everyone who clones the Workspace repository.</summary>
    Shared,

    /// <summary><c>graymoon.local.json</c>, this computer only.</summary>
    Local,
}

/// <summary>An effective switch and where it came from.</summary>
public readonly record struct WorkspaceEffectiveSwitch(bool? Value, WorkspaceSettingSource Source)
{
    public bool IsOn => Value == true;
}

/// <summary>
/// Name, parse and serialize <c>graymoon.local.json</c>. Strict: an unknown or structural property, a wrong type, a
/// duplicate repository or provider, or an unsupported version is an error that names the problem, so a file this
/// version does not fully understand is never rewritten (it could lose what a newer GrayMoon wrote).
/// </summary>
public static class WorkspaceLocalManifestFile
{
    public const string FileName = "graymoon.local.json";

    /// <summary>The entry in the managed <c>.gitignore</c> section and the local Git exclude.</summary>
    public const string IgnoreEntry = "/" + FileName;

    private static readonly HashSet<string> SharedOnlyTopLevel = new(StringComparer.Ordinal)
    {
        "connectors", "versionFiles",
    };

    private static readonly HashSet<string> SharedOnlyRepository = new(StringComparer.Ordinal)
    {
        "name", "connectorUrl", "tag", "branch", "commit",
    };

    public static bool TryParse(string? content, out WorkspaceLocalManifest manifest, out string? error)
    {
        manifest = WorkspaceLocalManifest.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(content))
        {
            error = $"{FileName} is empty. Delete it or write {{ \"version\": 1 }}.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            manifest = ReadRoot(document.RootElement);
            return true;
        }
        catch (JsonException ex)
        {
            error = $"{FileName} could not be read: {ex.Message}";
            return false;
        }
        catch (LocalManifestException ex)
        {
            error = $"{FileName}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Deterministic JSON with LF line ends and a final newline: same settings, same bytes.</summary>
    public static string Serialize(WorkspaceLocalManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentSize = 2, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", WorkspaceLocalManifest.SchemaVersion);
            if (manifest.CodeGraph is { } codeGraph)
                writer.WriteBoolean("codegraph", codeGraph);
            if (manifest.CodeGraphExcludeBuildOutput is { } excludeBuildOutput)
                writer.WriteBoolean("codegraphExcludeBuildOutput", excludeBuildOutput);
            if (manifest.Mcp is { } mcp)
                writer.WriteBoolean("mcp", mcp);
            if (manifest.ReferenceDefault is { } referenceDefault)
            {
                writer.WriteStartObject("workspace");
                writer.WriteBoolean("reference", referenceDefault);
                writer.WriteEndObject();
            }

            if (manifest.Ai is { Count: > 0 } providers)
            {
                writer.WriteStartObject("ai");
                writer.WriteStartArray("providers");
                foreach (var provider in providers)
                {
                    writer.WriteStartObject();
                    writer.WriteString("provider", provider.Provider);
                    if (!string.IsNullOrWhiteSpace(provider.Model))
                        writer.WriteString("model", provider.Model);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            if (manifest.Repositories is { Count: > 0 } repositories)
            {
                writer.WriteStartArray("repositories");
                foreach (var repository in repositories
                             .Where(r => r.Reference is not null)
                             .OrderBy(r => RepositoryUrlIdentity.NormalizeRepositoryUrl(r.RepositoryUrl), StringComparer.OrdinalIgnoreCase))
                {
                    writer.WriteStartObject();
                    writer.WriteString("repositoryUrl", RepositoryUrlIdentity.NormalizeRepositoryUrl(repository.RepositoryUrl));
                    writer.WriteBoolean("reference", repository.Reference!.Value);
                    if (repository is { Reference: true, ReferenceRevision: { } revision })
                    {
                        writer.WriteStartObject("referenceRevision");
                        writer.WriteString("branch", revision.Branch);
                        writer.WriteString("commit", revision.Commit);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static WorkspaceLocalManifest ReadRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new LocalManifestException("the file must be a JSON object.");

        int? version = null;
        bool? codeGraph = null, excludeBuildOutput = null, mcp = null, referenceDefault = null;
        IReadOnlyList<WorkspaceManifestAiProvider>? ai = null;
        IReadOnlyList<WorkspaceLocalRepository>? repositories = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in root.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw new LocalManifestException($"\"{property.Name}\" is listed twice.");

            switch (property.Name)
            {
                case "version":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var v))
                        throw new LocalManifestException("\"version\" must be a number.");
                    version = v;
                    break;
                case "codegraph":
                    codeGraph = ReadSwitch(property.Value, "codegraph");
                    break;
                case "codegraphExcludeBuildOutput":
                    excludeBuildOutput = ReadSwitch(property.Value, "codegraphExcludeBuildOutput");
                    break;
                case "mcp":
                    mcp = ReadSwitch(property.Value, "mcp");
                    break;
                case "workspace":
                    referenceDefault = ReadWorkspace(property.Value);
                    break;
                case "ai":
                    ai = ReadAi(property.Value);
                    break;
                case "repositories":
                    repositories = ReadRepositories(property.Value);
                    break;
                default:
                    throw SharedOnlyTopLevel.Contains(property.Name)
                        ? new LocalManifestException($"\"{property.Name}\" is shared by the team; set it in graymoon.json, not here.")
                        : new LocalManifestException($"\"{property.Name}\" is not a setting this GrayMoon knows. Nothing was changed; remove it or update GrayMoon.");
            }
        }

        if (version is null)
            throw new LocalManifestException("\"version\" is missing; write \"version\": 1.");
        if (version != WorkspaceLocalManifest.SchemaVersion)
            throw new LocalManifestException($"version {version} is not supported by this GrayMoon (it reads version {WorkspaceLocalManifest.SchemaVersion}). Update GrayMoon.");

        return new WorkspaceLocalManifest(codeGraph, mcp, referenceDefault, ai, repositories, excludeBuildOutput);
    }

    private static bool? ReadSwitch(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => throw new LocalManifestException($"\"{name}\" must be true, false or null."),
    };

    private static bool? ReadWorkspace(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new LocalManifestException("\"workspace\" must be an object.");

        bool? reference = null;
        foreach (var property in value.EnumerateObject())
        {
            reference = property.Name switch
            {
                "reference" => ReadSwitch(property.Value, "workspace.reference"),
                "profile" => throw new LocalManifestException("\"workspace.profile\" is shared by the team; set it in graymoon.json, not here."),
                _ => throw new LocalManifestException($"\"workspace.{property.Name}\" is not a setting this GrayMoon knows."),
            };
        }

        return reference;
    }

    private static IReadOnlyList<WorkspaceManifestAiProvider>? ReadAi(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new LocalManifestException("\"ai\" must be an object.");

        var providers = new List<WorkspaceManifestAiProvider>();
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name != "providers")
                throw new LocalManifestException($"\"ai.{property.Name}\" is not a setting this GrayMoon knows.");
            if (property.Value.ValueKind == JsonValueKind.Null)
                continue;
            if (property.Value.ValueKind != JsonValueKind.Array)
                throw new LocalManifestException("\"ai.providers\" must be an array.");

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new LocalManifestException("each \"ai.providers\" entry must be an object.");

                string? provider = null;
                string? model = null;
                foreach (var field in item.EnumerateObject())
                {
                    switch (field.Name)
                    {
                        case "provider":
                            provider = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()?.Trim() : null;
                            if (string.IsNullOrEmpty(provider))
                                throw new LocalManifestException("\"ai.providers[].provider\" must be a provider id such as \"claude\".");
                            break;
                        case "model":
                            model = field.Value.ValueKind switch
                            {
                                JsonValueKind.String => field.Value.GetString(),
                                JsonValueKind.Null => null,
                                _ => throw new LocalManifestException("\"ai.providers[].model\" must be a string."),
                            };
                            break;
                        default:
                            throw new LocalManifestException($"\"ai.providers[].{field.Name}\" is not a setting this GrayMoon knows; credentials and paths stay on this computer outside the file.");
                    }
                }

                if (provider is null)
                    throw new LocalManifestException("an \"ai.providers\" entry has no \"provider\".");
                if (!ids.Add(provider))
                    throw new LocalManifestException($"the AI provider \"{provider}\" is listed twice; keep one entry.");
                providers.Add(new WorkspaceManifestAiProvider(provider, string.IsNullOrWhiteSpace(model) ? null : model.Trim()));
            }
        }

        return providers.Count > 0 ? providers : null;
    }

    private static IReadOnlyList<WorkspaceLocalRepository>? ReadRepositories(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Array)
            throw new LocalManifestException("\"repositories\" must be an array.");

        var result = new List<WorkspaceLocalRepository>();
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new LocalManifestException("each \"repositories\" entry must be an object.");

            string? url = null;
            bool? reference = null;
            WorkspaceLocalReferenceRevision? revision = null;
            foreach (var field in item.EnumerateObject())
            {
                switch (field.Name)
                {
                    case "repositoryUrl":
                        url = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()?.Trim() : null;
                        if (string.IsNullOrEmpty(url))
                            throw new LocalManifestException("\"repositories[].repositoryUrl\" must be the repository's URL.");
                        break;
                    case "reference":
                        reference = ReadSwitch(field.Value, "repositories[].reference");
                        break;
                    case "referenceRevision":
                        revision = ReadRevision(field.Value);
                        break;
                    default:
                        throw SharedOnlyRepository.Contains(field.Name)
                            ? new LocalManifestException($"\"repositories[].{field.Name}\" is shared by the team; set it in graymoon.json, not here.")
                            : new LocalManifestException($"\"repositories[].{field.Name}\" is not a setting this GrayMoon knows.");
                }
            }

            if (url is null)
                throw new LocalManifestException("a \"repositories\" entry has no \"repositoryUrl\".");
            var key = RepositoryUrlIdentity.NormalizeRepositoryUrl(url);
            if (!urls.Add(key))
                throw new LocalManifestException($"the repository {key} is listed twice; keep one entry.");
            if (revision is not null && reference != true)
                throw new LocalManifestException($"the repository {key} has a \"referenceRevision\" but is not \"reference\": true.");

            if (reference is not null)
                result.Add(new WorkspaceLocalRepository(key, reference, revision));
        }

        return result.Count > 0 ? result : null;
    }

    private static WorkspaceLocalReferenceRevision? ReadRevision(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new LocalManifestException("\"referenceRevision\" must be an object with \"branch\" and \"commit\".");

        string? branch = null, commit = null;
        foreach (var field in value.EnumerateObject())
        {
            var text = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()?.Trim() : null;
            switch (field.Name)
            {
                case "branch":
                    branch = text;
                    break;
                case "commit":
                    commit = text;
                    break;
                default:
                    throw new LocalManifestException($"\"referenceRevision.{field.Name}\" is not allowed; a local revision has a branch and a commit, never a tag.");
            }
        }

        if (string.IsNullOrEmpty(branch) || string.IsNullOrEmpty(commit))
            throw new LocalManifestException("\"referenceRevision\" needs both \"branch\" and \"commit\".");
        if (!WorkspaceDefinitionTagPin.IsFullCommitHash(commit))
            throw new LocalManifestException("\"referenceRevision.commit\" must be the full commit hash.");
        return new WorkspaceLocalReferenceRevision(branch, commit.ToLowerInvariant());
    }

    private sealed class LocalManifestException(string message) : Exception(message);
}

/// <summary>
/// Resolves the effective settings from the shared definition and this computer's overrides: shared first, then the
/// allowed local fields, then GrayMoon's defaults. Pure: no file access.
/// </summary>
public static class WorkspaceEffectiveSettings
{
    public static WorkspaceEffectiveSwitch CodeGraph(WorkspaceManifest? shared, WorkspaceLocalManifest? local) =>
        Switch(shared?.CodeGraph, local?.CodeGraph);

    /// <summary>Whether <c>codegraph.json</c> excludes build output. No value means GrayMoon leaves <c>exclude</c> as it is.</summary>
    public static WorkspaceEffectiveSwitch CodeGraphExcludeBuildOutput(WorkspaceManifest? shared, WorkspaceLocalManifest? local) =>
        Switch(shared?.CodeGraphExcludeBuildOutput, local?.CodeGraphExcludeBuildOutput);

    public static WorkspaceEffectiveSwitch Mcp(WorkspaceManifest? shared, WorkspaceLocalManifest? local) =>
        Switch(shared?.Mcp, local?.Mcp);

    /// <summary>The read only default for Sources added later. Absent everywhere means false.</summary>
    public static WorkspaceEffectiveSwitch ReferenceDefault(bool sharedDefault, WorkspaceLocalManifest? local) =>
        local?.ReferenceDefault is { } value
            ? new WorkspaceEffectiveSwitch(value, WorkspaceSettingSource.Local)
            : new WorkspaceEffectiveSwitch(sharedDefault, WorkspaceSettingSource.Shared);

    /// <summary>Whether a Source is read only: this computer's override, else the shared state.</summary>
    public static WorkspaceEffectiveSwitch Reference(bool sharedReference, WorkspaceLocalRepository? local) =>
        local?.Reference is { } value
            ? new WorkspaceEffectiveSwitch(value, WorkspaceSettingSource.Local)
            : new WorkspaceEffectiveSwitch(sharedReference, WorkspaceSettingSource.Shared);

    /// <summary>
    /// The revision a read only repository is recorded at: the local one when this computer made it read only, else the
    /// shared one when the shared definition makes it read only. A tag pin is never a reference revision.
    /// </summary>
    public static (string Branch, string Commit, WorkspaceSettingSource Source)? ReferenceRevision(
        WorkspaceManifestRepository? sharedEntry,
        bool sharedReference,
        WorkspaceLocalRepository? local)
    {
        if (local?.Reference is { } localReference)
        {
            return localReference && local.ReferenceRevision is { } revision
                ? (revision.Branch, revision.Commit, WorkspaceSettingSource.Local)
                : null;
        }

        return sharedReference && sharedEntry is { Tag: null, Branch: { } branch, Commit: { } commit }
            ? (branch, commit, WorkspaceSettingSource.Shared)
            : null;
    }

    /// <summary>
    /// The <c>ai</c> section to use: the shared providers, with every provider this computer lists replaced by its local
    /// entry (matched by id, ignoring case). A provider only one side lists is kept, unknown ids included. A local entry
    /// without a model selects GrayMoon's default for that provider.
    /// </summary>
    public static WorkspaceManifestAi? Ai(WorkspaceManifest? shared, WorkspaceLocalManifest? local)
    {
        var sharedProviders = shared?.Ai?.Providers ?? [];
        var localProviders = local?.Ai ?? [];
        if (localProviders.Count == 0)
            return shared?.Ai;

        var localIds = localProviders.Select(p => p.Provider).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = sharedProviders.Where(p => !localIds.Contains(p.Provider)).Concat(localProviders).ToList();
        return new WorkspaceManifestAi(merged);
    }

    private static WorkspaceEffectiveSwitch Switch(bool? shared, bool? local) =>
        local is { } l ? new WorkspaceEffectiveSwitch(l, WorkspaceSettingSource.Local)
        : shared is { } s ? new WorkspaceEffectiveSwitch(s, WorkspaceSettingSource.Shared)
        : new WorkspaceEffectiveSwitch(null, WorkspaceSettingSource.Default);
}

/// <summary>
/// A switch as this computer sees it: the shared value (<c>graymoon.json</c>), this computer's override
/// (<c>graymoon.local.json</c>), and the effective result. <see cref="LocalProblem"/> says why the local file is not in
/// effect (unreadable, invalid or tracked by Git); the effective value then ignores it.
/// </summary>
public sealed record WorkspaceSwitchSetting(bool? Shared, bool? Local, WorkspaceEffectiveSwitch Effective, string? LocalProblem = null)
{
    public bool HasWorkspaceRepository { get; init; } = true;

    /// <summary>
    /// Why <c>graymoon.json</c> could not be read. <see cref="Shared"/> is then null without the team having left the switch out, so
    /// nothing may be done that an explicit <c>false</c> forbids.
    /// </summary>
    public string? SharedProblem { get; init; }

    /// <summary>The shared definition could have an "off" that nobody saw, and this computer has no choice of its own.</summary>
    public bool IsUnknown => SharedProblem is not null && Local is null;
}
