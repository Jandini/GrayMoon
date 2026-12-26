using System.Diagnostics;
using System.Text.Json;
using GrayMoon.Application.BranchActivity;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The largest size the design was made for, in a database file as the App has it: 200 repositories, 2,000 commits, 50,000 paths.</summary>
[Collection(nameof(MeasuresTheProcess))]
public sealed class LargeHistoryTests(ITestOutputHelper output)
{
    /// <summary>Alone: the memory is that of the whole process.</summary>
    [CollectionDefinition(nameof(MeasuresTheProcess), DisableParallelization = true)]
    public sealed class MeasuresTheProcess;

    [Fact]
    [Trait("Category", "Long")]
    public async Task Two_hundred_repositories_stay_within_every_limit()
    {
        const int Repositories = 200;
        const int CommitsEach = 10;
        const int BigCommit = 8000;
        await using var file = await DatabaseFile.CreateAsync();
        var (workspaceId, contextId) = await SeedAsync(file, Repositories, CommitsEach, BigCommit);
        using var store = new BranchActivityProjectionStore(file.Factory, TimeProvider.System);

        async Task<(CurrentActivity Activity, TimeSpan Time, long Memory)> LoadAsync()
        {
            var memory = GC.GetTotalMemory(forceFullCollection: true);
            var watch = Stopwatch.StartNew();
            var activity = (await store.GetCurrentAsync(workspaceId, contextId, default))!;
            return (activity, watch.Elapsed, GC.GetTotalMemory(forceFullCollection: true) - memory);
        }

        var (activity, cold, held) = await LoadAsync();
        var projection = activity.Projection;
        var (_, warm, _) = await LoadAsync();
        await using (var db = file.Open())
        {
            // One repository moved: everything else is taken over.
            var history = db.WorkspaceGitContextBranchHistories.OrderBy(h => h.Id).Last();
            history.Generation++;
            await db.SaveChangesAsync();
        }

        var (_, oneChanged, _) = await LoadAsync();
        var watch = Stopwatch.StartNew();
        var rebuilt = BranchActivityProjectionBuilder.Build("g", projection.Repositories);
        var merge = watch.Elapsed;

        var web = ActivityServer.Web;
        var topology = new ActivityTopology(
            activity.Rows.ToDictionary(r => r.RepositoryId, _ => (int?)3),
            activity.Rows.SelectMany((r, i) => activity.Rows.Take(i).TakeLast(8).Select(d => (r.RepositoryId, On: d.RepositoryId))).ToLookup(d => d.RepositoryId, d => d.On));
        var manifest = JsonSerializer.SerializeToUtf8Bytes(BranchActivityManifest.Create(workspaceId, contextId, activity.Rows, projection, topology), web).Length;
        watch.Restart();
        var chunks = Playback.ChunksOf(projection).ConvertAll(c => JsonSerializer.SerializeToUtf8Bytes(c, web).Length);
        var writing = watch.Elapsed;
        var pages = Playback.PagesOf(projection).ConvertAll(p => JsonSerializer.SerializeToUtf8Bytes(p, web).Length);
        watch.Restart();
        var playback = Playback.Of(projection);
        var decode = watch.Elapsed;
        watch.Restart();
        for (var i = 0; i < 100; i++)
            playback.Reducer.Seek(i * 7919 % (projection.StepCount + 1));
        var seek = watch.Elapsed / 100;

        output.WriteLine($"""
            steps {projection.StepCount}, events {projection.EventCount}, rows {projection.Repositories.Sum(r => r.RowCount)}
            manifest {manifest:N0} bytes
            chunks {chunks.Count}: {string.Join(", ", chunks.Select(c => c.ToString("N0")))}; all written in {writing.TotalMilliseconds:N0} ms
            path pages {pages.Count}: {string.Join(", ", pages.Select(c => c.ToString("N0")))}
            cold {cold.TotalMilliseconds:N0} ms, one repository changed {oneChanged.TotalMilliseconds:N0} ms, held already {warm.TotalMilliseconds:N1} ms, order and cut alone {merge.TotalMilliseconds:N0} ms
            held {held / 1048576.0:N1} MiB measured, {projection.Weight / 1048576.0:N1} MiB counted
            reducer: decode with checkpoints {decode.TotalMilliseconds:N0} ms, seek {seek.TotalMilliseconds:N2} ms on average
            """);

        Assert.Equal(Repositories * CommitsEach, projection.StepCount);
        Assert.Equal(projection.StepCount, rebuilt.StepCount);
        Assert.Equal(50_000, projection.Repositories.Sum(r => r.EventPath.Distinct().Count()));
        Assert.Equal(BigCommit, playback.Steps(s => s.EventCount).Max());
        Assert.InRange(manifest, 1, 256 * 1024);
        Assert.All(chunks, c => Assert.InRange(c, 1, projection.Limits.ChunkBytes));
        Assert.All(pages, p => Assert.InRange(p, 1, projection.Limits.PathPageBytes));
        // What is counted decides how much is held, so it has to be near the truth.
        Assert.InRange(projection.Weight, held / 2, held * 3);
    }

    private static async Task<(int WorkspaceId, int ContextId)> SeedAsync(DatabaseFile file, int repositories, int commitsEach, int bigCommit)
    {
        await using var db = file.Open();
        var workspace = new Workspace { Name = "large" };
        var connector = new Connector { ConnectorName = "github", ApiBaseUrl = "https://api.github.com/" };
        var context = new WorkspaceFeatureContext { Workspace = workspace, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
        db.WorkspaceFeatureContexts.Add(context);
        var rest = 50_000 - bigCommit;
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var r = 0; r < repositories; r++)
        {
            var name = $"company-service-{r:000}";
            var history = new WorkspaceGitContextBranchHistory
            {
                WorkspaceFeatureContext = context,
                WorkspaceRepository = new WorkspaceRepositoryLink
                {
                    Workspace = workspace,
                    Repository = new Repository { Connector = connector, RepositoryName = name, OrgName = "company", CloneUrl = $"https://example/{name}.git" },
                },
                BranchName = "feature/large", ParentRef = "refs/remotes/origin/main", ParentSource = GitHistoryParentSource.Recorded,
                RangePolicy = GitHistoryRangePolicy.ParentBranch, State = BranchHistoryState.Ready, Generation = 1, RangeKey = Rig.Sha(name),
                TipSha = Rig.Sha($"{r}/{commitsEach}"), AnchorSha = Rig.Sha($"{r}/0"), SpineCount = commitsEach, CommitCount = commitsEach,
            };
            db.WorkspaceGitContextBranchHistories.Add(history);
            for (var c = 1; c <= commitsEach; c++)
            {
                // 50,000 paths in all: one commit with 8,000 of them, the others share the rest.
                var number = r * commitsEach + c - 1;
                var count = number == 777 ? bigCommit : rest / 1999 + (number < rest % 1999 + (number > 777 ? 1 : 0) ? 1 : 0);
                db.WorkspaceGitContextCommits.Add(new WorkspaceGitContextCommit
                {
                    History = history, Sha = Rig.Sha($"{r}/{c}"), ParentShas = Rig.Sha($"{r}/{c - 1}"), Ordinal = c, SpineIndex = c, AuthorName = $"Author {number % 40}",
                    CommittedAtUtc = start.AddMinutes(number * 37 % 100_000), Subject = $"Change number {number} of the large history, with a usual subject", FileCount = count,
                    Files = Enumerable.Range(0, count).Select(f => new WorkspaceGitContextCommitFile
                    {
                        Seq = f, Kind = GitChangeKind.Added, Path = $"src/Company.Service/Area{f % 12}/Feature{c}/SomeTypicalClassName{f}.cs", NewMode = "100644", NewBlob = Rig.Sha($"{number}/{f}"),
                    }).ToList(),
                });
            }

            await db.SaveChangesAsync();
            foreach (var stored in db.ChangeTracker.Entries().Where(e => e.Entity is WorkspaceGitContextCommit or WorkspaceGitContextCommitFile).ToList())
                stored.State = EntityState.Detached;
        }

        return (workspace.WorkspaceId, context.WorkspaceFeatureContextId);
    }
}
