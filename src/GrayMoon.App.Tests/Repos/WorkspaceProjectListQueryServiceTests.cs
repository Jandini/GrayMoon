using System.Data.Common;
using GrayMoon.App.Services.Queries;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GrayMoon.App.Tests.Repos;

public class WorkspaceProjectListQueryServiceTests
{
    [Fact]
    public async Task First_chunk_is_bounded_for_workspace()
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var workspaceId = ctx.DbContext.Workspaces.Select(w => w.WorkspaceId).First();
        var page = await ctx.ProjectQuery.GetPageAsync(
            new WorkspaceProjectListRequest(workspaceId, null, 50, null));

        Assert.True(page.Items.Count <= 50);
        Assert.All(page.Items, p => Assert.False(string.IsNullOrWhiteSpace(p.ProjectName)));
    }

    [Fact]
    public async Task Search_filters_projects()
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var workspaceId = ctx.DbContext.Workspaces.Select(w => w.WorkspaceId).First();
        var count = await ctx.ProjectQuery.CountAsync(new WorkspaceProjectListFilter(workspaceId, "csproj"));
        Assert.True(count > 0);

        var page = await ctx.ProjectQuery.GetPageAsync(
            new WorkspaceProjectListRequest(workspaceId, "csproj", 50, null));
        Assert.True(page.Items.Count > 0);
        Assert.All(page.Items, p =>
            Assert.Contains("csproj", $"{p.ProjectName} {p.ProjectFilePath} {p.ProjectType} {p.TargetFramework}", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Empty_search_returns_total_count()
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var workspaceId = ctx.DbContext.Workspaces.Select(w => w.WorkspaceId).First();
        var count = await ctx.ProjectQuery.CountAsync(new WorkspaceProjectListFilter(workspaceId, null));
        Assert.Equal(10, count);
    }

    [Fact]
    public async Task No_results_for_missing_search()
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var workspaceId = ctx.DbContext.Workspaces.Select(w => w.WorkspaceId).First();
        var count = await ctx.ProjectQuery.CountAsync(new WorkspaceProjectListFilter(workspaceId, "zzzz-not-found"));
        Assert.Equal(0, count);
    }

    /// <summary>
    /// The page keeps its instance when the context changes, so with two quick Backs the list of the second is read while the
    /// first is still being read. One shared database context refuses that and can stay broken for the rest of the tab.
    /// </summary>
    [Theory]
    [InlineData("count")]
    [InlineData("index")]
    [InlineData("rows")]
    [InlineData("page")]
    public async Task Every_read_works_while_another_one_is_running(string running)
    {
        await using var ctx = await ListQueryTestContext.CreateAsync();
        var workspaceId = ctx.DbContext.Workspaces.Select(w => w.WorkspaceId).First();
        var ids = await ctx.ProjectQuery.GetIndexAsync(new WorkspaceProjectListFilter(workspaceId, null));
        var hold = new HoldFirstCommand();
        var query = ctx.CreateProjectQuery(hold);

        var held = ReadAsync(running);
        Assert.True(hold.IsHeld);
        Assert.False(held.IsCompleted);

        try
        {
            foreach (var other in new[] { "count", "index", "rows", "page" })
                Assert.Equal(10, await ReadAsync(other));
        }
        finally
        {
            hold.Release();
        }

        Assert.Equal(10, await held);

        async Task<int> ReadAsync(string read) => read switch
        {
            "count" => await query.CountAsync(new WorkspaceProjectListFilter(workspaceId, null)),
            "index" => (await query.GetIndexAsync(new WorkspaceProjectListFilter(workspaceId, null))).Count,
            "rows" => (await query.GetByIdsAsync(ids)).Count,
            "page" => (await query.GetPageAsync(new WorkspaceProjectListRequest(workspaceId, null, 50, null))).Items.Count,
            _ => throw new ArgumentOutOfRangeException(nameof(read), read, null),
        };
    }

    /// <summary>Holds the first command until <see cref="Release"/>; SQLite answers at once, so nothing overlaps by itself.</summary>
    private sealed class HoldFirstCommand : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsHeld { get; private set; }

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!IsHeld)
            {
                IsHeld = true;
                await _released.Task;
            }

            return result;
        }
    }
}
