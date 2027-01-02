using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Repos;

/// <summary>The folder for workspaces, as the Worker gets it.</summary>
public sealed class WorkspaceRootPathTests
{
    /// <summary>A whole drive keeps its separator: "C:" names the current folder of that drive.</summary>
    [Fact]
    public async Task A_root_that_is_a_whole_drive_keeps_its_separator()
    {
        var drive = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        var folder = Path.Combine(drive, "roots");

        Assert.Equal((drive, drive), await ReadAsync(drive));
        Assert.Equal((folder, folder), await ReadAsync(folder + Path.DirectorySeparatorChar));
    }

    private static async Task<(string? First, string? Refreshed)> ReadAsync(string stored)
    {
        await using var db = await GitChangesTestDbContext.CreateAsync();
        var settings = new AppSettingRepository(db.DbContext);
        await settings.SetValueAsync(AppSettingRepository.WorkspaceRootPathKey, stored);
        var service = new WorkspaceService(null!, NullLogger<WorkspaceService>.Instance, settings, Options.Create(new GrayMoon.App.Models.WorkspaceOptions())); // no call to the Worker

        var first = await service.GetRootPathAsync();
        await service.RefreshRootPathAsync();
        return (first, service.RootPath);
    }
}
