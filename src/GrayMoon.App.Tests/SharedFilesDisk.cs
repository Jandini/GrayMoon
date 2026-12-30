using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application.Features;
using GrayMoon.Common.Manifest;

namespace GrayMoon.App.Tests;

/// <summary>
/// The files of the Workspace repository as the Worker sees them: a <see cref="ScriptedWorkerBridge"/> that reads and
/// writes text in memory with the Worker's own rules (missing file, compare and swap, byte order mark). Keys are
/// <c>folder/file</c>, so a Feature checkout has its own files.
/// </summary>
internal sealed class SharedFilesDisk
{
    public const string Definition = "graymoon.json";
    public const string GitIgnore = ".gitignore";
    public const string CodeGraph = "codegraph.json";

    private static readonly WorkspaceManifestFile File = new();

    public SharedFilesDisk(ScriptedWorkerBridge bridge) => bridge.Handler = Answer;

    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>The files that were really changed, in order.</summary>
    public List<string> Written { get; } = [];

    /// <summary>The error the Worker answers for a file, or null.</summary>
    public Func<string, string?>? ReadError { get; set; }

    /// <summary>The error the Worker answers for a write of a file, or null.</summary>
    public Func<string, string?>? WriteError { get; set; }

    /// <summary>The write of this file reaches the Worker and its answer never comes back.</summary>
    public string? LostWrite { get; set; }

    /// <summary>Runs after a file was read and before the caller gets the text.</summary>
    public Action<string>? AfterRead { get; set; }

    /// <summary>Runs when a write arrives, before it is decided.</summary>
    public Action<string>? BeforeWrite { get; set; }

    /// <summary>Every command that is not a read or write of a file.</summary>
    public Func<string, object, WorkerCommandResponse> Other { get; set; } = (command, args) => DetachScript.Answer(command, args);

    /// <summary>Repository folders that hold a <c>.csproj</c>.</summary>
    public HashSet<string> DotNetFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string this[string key] => Files[key];

    public Dictionary<string, string> Snapshot() => new(Files, StringComparer.Ordinal);

    /// <summary>The three files of <paramref name="folder"/>, in step with each other, for these repositories.</summary>
    public void Seed(string folder, WorkspaceManifest definition, string newline = "\n")
    {
        var names = definition.Repositories.Select(r => r.Name).ToList();
        Files[$"{folder}/{Definition}"] = File.Serialize(definition).Replace("\n", newline);
        Files[$"{folder}/{GitIgnore}"] = ManagedGitIgnoreSection.Apply("bin/" + newline, names);
        Files[$"{folder}/{CodeGraph}"] = CodeGraphConfigFile.Apply(newline, names)!.Replace("\r\n", "\n").Replace("\n", newline);
    }

    public WorkspaceManifest Parse(string folder = ManifestTestFixture.WorkspaceFolder)
    {
        Assert.True(File.TryParse(Files[$"{folder}/{Definition}"].TrimStart('\uFEFF'), out var manifest, out var error), error);
        return manifest!;
    }

    public string[] DefinitionNames(string folder = ManifestTestFixture.WorkspaceFolder) =>
        Parse(folder).Repositories.Select(r => r.Name).ToArray();

    /// <summary>The repository names of the managed block.</summary>
    public string[] IgnoredNames(string folder = ManifestTestFixture.WorkspaceFolder) =>
        Files[$"{folder}/{GitIgnore}"].Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith('/') && line is not "/.codegraph/" && line != ManagedGitIgnoreSection.LocalSettingsEntry)
            .Select(line => line.Trim('/'))
            .ToArray();

    public string[] IncludedNames(string folder = ManifestTestFixture.WorkspaceFolder) =>
        System.Text.Json.JsonDocument.Parse(Files[$"{folder}/{CodeGraph}"]).RootElement.GetProperty("include")
            .EnumerateArray().Select(e => e.GetString()!.TrimEnd('/')).ToArray();

    private WorkerCommandResponse Answer(string command, object args)
    {
        if (command == "SearchFiles")
        {
            var repository = ManifestTestFixture.ToJson(args).GetProperty("repositoryName").GetString()!;
            return new WorkerCommandResponse(true, new { files = DotNetFolders.Contains(repository) ? new[] { new { repositoryName = repository } } : [] }, null);
        }

        if (command is not "GetFileContents" and not WorkerHubMethods.WriteRepositoryFile)
            return Other(command, args);

        var json = ManifestTestFixture.ToJson(args);
        var file = json.GetProperty("filePath").GetString()!;
        var key = json.GetProperty("workspaceName").GetString() + "/" + file;
        return command == "GetFileContents" ? Read(key, file) : Write(key, json);
    }

    private WorkerCommandResponse Read(string key, string file)
    {
        if (ReadError?.Invoke(key) is { } error)
            return new WorkerCommandResponse(true, new { errorMessage = error }, null);
        var found = Files.TryGetValue(key, out var content);
        AfterRead?.Invoke(key);
        return found
            ? new WorkerCommandResponse(true, new { content = content!.TrimStart('\uFEFF') }, null)
            : new WorkerCommandResponse(true, new { errorMessage = $"File not found: {file}" }, null);
    }

    private WorkerCommandResponse Write(string key, System.Text.Json.JsonElement json)
    {
        BeforeWrite?.Invoke(key);
        if (WriteError?.Invoke(key) is { } error)
            return new WorkerCommandResponse(false, new { success = false, errorMessage = error }, error);

        var current = Files.GetValueOrDefault(key);
        var currentSha = current is null ? null : WorkspaceLocalSettings.Hash(current);
        var mustNotExist = json.TryGetProperty("mustNotExist", out var exist) && exist.GetBoolean();
        var expected = json.TryGetProperty("expectedSha256", out var sha) ? sha.GetString() : null;
        if ((mustNotExist && current is not null) || (expected is not null && expected != currentSha))
            return new WorkerCommandResponse(false, new { success = false, conflict = true, currentSha256 = currentSha }, "conflict");

        var content = json.GetProperty("content").GetString()!;
        if (content != current)
        {
            Files[key] = content;
            Written.Add(key);
        }

        if (LostWrite == key)
        {
            OperationAmbient.Current?.MarkReplyLost();
            return new WorkerCommandResponse(false, null, "Worker command timed out: no response or output for 120s.");
        }

        return new WorkerCommandResponse(true, new { success = true, written = content != current }, null);
    }
}

/// <summary>Context 42 is a Feature in folder <c>feature-x</c>; every other context is the special Workspace <c>ws</c>.</summary>
internal sealed class FeatureFolderPathResolver : IWorkspaceContextPathResolver
{
    public const string FeatureFolder = "feature-x";
    public static readonly WorkspaceFeatureContextId Feature = new(42);

    public Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
        Task.FromResult($@"{ManifestTestFixture.WorkspaceRoot}\{(contextId == Feature ? FeatureFolder : ManifestTestFixture.WorkspaceFolder)}");

    public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorkerWorkspaceArgs(ManifestTestFixture.WorkspaceRoot, contextId == Feature ? FeatureFolder : ManifestTestFixture.WorkspaceFolder, "ws-root"));
}
