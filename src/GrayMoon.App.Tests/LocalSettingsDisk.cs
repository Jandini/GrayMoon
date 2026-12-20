using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Common.Manifest;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

/// <summary>
/// graymoon.local.json as the Worker would serve it: reads, compare and swap writes and the Git checks of
/// <c>PrepareLocalSettingsFile</c>. Put in front of a test's own handler with <see cref="Wrap"/>; every other command
/// goes to that handler.
/// </summary>
internal sealed class LocalSettingsDisk
{
    /// <summary>The file's content; null when there is no file.</summary>
    public string? Content { get; set; }

    /// <summary>Git tracks the file.</summary>
    public bool Tracked { get; set; }

    /// <summary>Git ignores the file. When false, adding the local exclude makes it true, as the Worker does.</summary>
    public bool Ignored { get; set; } = true;

    /// <summary>When set, reading the file fails with this message.</summary>
    public string? ReadError { get; set; }

    /// <summary>Runs before a conditional write compares the hash: an edit by another program at that moment.</summary>
    public Action<LocalSettingsDisk>? BeforeWrite { get; set; }

    public int Writes { get; private set; }

    public int Conflicts { get; private set; }

    public int ExcludesAdded { get; private set; }

    public WorkspaceLocalManifest? Manifest =>
        Content is not null && WorkspaceLocalManifestFile.TryParse(Content, out var manifest, out _) ? manifest : null;

    public Func<string, object, WorkerCommandResponse> Wrap(Func<string, object, WorkerCommandResponse> inner) =>
        (command, args) => TryHandle(command, JsonSerializer.SerializeToElement(args)) ?? inner(command, args);

    /// <summary>Serves the file on the harness's Worker; a read or write of another file is refused.</summary>
    public void ServeOn(FakeWorkerBridge bridge)
    {
        foreach (var command in new[] { WorkerHubMethods.PrepareLocalSettingsFile, "GetFileContents", WorkerHubMethods.WriteRepositoryFile })
        {
            bridge.Respond(command, args => TryHandle(command, JsonSerializer.SerializeToElement(args))
                ?? new WorkerCommandResponse(false, null, $"No canned response for '{command}'."));
        }
    }

    public static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private WorkerCommandResponse? TryHandle(string command, JsonElement args)
    {
        if (command == WorkerHubMethods.PrepareLocalSettingsFile)
        {
            var addExclude = args.GetProperty("addExclude").GetBoolean();
            var excludeAdded = false;
            if (!Tracked && !Ignored && addExclude)
            {
                Ignored = true;
                excludeAdded = true;
                ExcludesAdded++;
            }

            return new WorkerCommandResponse(true, new { success = true, tracked = Tracked, ignored = Ignored, excludeAdded }, null);
        }

        if (!args.TryGetProperty("filePath", out var path) || path.GetString() != WorkspaceLocalManifestFile.FileName)
            return null;

        if (command == "GetFileContents")
        {
            if (ReadError is not null)
                return new WorkerCommandResponse(true, new { errorMessage = ReadError }, null);
            return Content is null
                ? new WorkerCommandResponse(true, new { errorMessage = "File not found: " + WorkspaceLocalManifestFile.FileName }, null)
                : new WorkerCommandResponse(true, new { content = Content }, null);
        }

        if (command != WorkerHubMethods.WriteRepositoryFile)
            return null;

        BeforeWrite?.Invoke(this);
        var expected = args.TryGetProperty("expectedSha256", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var mustNotExist = args.TryGetProperty("mustNotExist", out var m) && m.ValueKind == JsonValueKind.True;
        var current = Content is null ? null : Hash(Content);
        if ((mustNotExist && Content is not null) || (expected is not null && expected != current))
        {
            Conflicts++;
            return new WorkerCommandResponse(false, new { success = false, conflict = true, currentSha256 = current }, "conflict");
        }

        Content = args.GetProperty("content").GetString();
        Writes++;
        return new WorkerCommandResponse(true, new { success = true, written = true, currentSha256 = Hash(Content!) }, null);
    }

    /// <summary>A <see cref="WorkspaceLocalSettings"/> over the fixture's database and scripted Worker.</summary>
    public static WorkspaceLocalSettings CreateService(ManifestTestFixture fixture, FakeHubContext<WorkspaceSyncHub>? hub = null) =>
        new(
            fixture.Factory,
            fixture.Bridge,
            new FakeWorkspacePathResolver(fixture.Factory),
            new FakeFeatureContextResolver(),
            new ReferenceActivationChecker(
                fixture.Factory,
                fixture.Bridge,
                new FakeWorkspacePathResolver(fixture.Factory),
                new FakeFeatureContextResolver(),
                Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions()),
                NullLogger<ReferenceActivationChecker>.Instance),
            hub ?? new FakeHubContext<WorkspaceSyncHub>(),
            NullLogger<WorkspaceLocalSettings>.Instance);
}
