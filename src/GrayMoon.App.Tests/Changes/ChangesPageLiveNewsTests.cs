using System.Reflection;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.EntityFrameworkCore;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The page follows what is stored without a connection of its own, so that it cannot stay behind the map. No test here calls a load.</summary>
public sealed class ChangesPageLiveNewsTests
{
    private static Task ShowsAsync(ChangesPageFixture page, params string[] paths) =>
        page.UntilAsync(() => page.Field<WorkspaceGitChangesView?>("_view") is { } view && view.Repositories.SelectMany(r => r.Changes).Select(c => c.Path).Order().SequenceEqual(paths.Order()), string.Join(", ", paths));

    private static int Patches(ChangesPageFixture page) => page.Reads.Named("GetRepositoryAsync").Count;

    /// <summary>Nothing listens at the address of the hub, as after a lost connection.</summary>
    [Fact]
    public async Task What_is_stored_is_shown_without_a_connection()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");

        await page.ScanAsync(files: [Changed("src/a.cs"), Changed("src/b.cs")]);
        await ShowsAsync(page, "src/a.cs", "src/b.cs");

        await page.ScanAsync();
        await page.WhenAsync(h => h.Contains(">Nothing to commit<"));
    }

    /// <summary>The first load has read the files already, and is not shown yet.</summary>
    [Fact]
    public async Task What_is_stored_during_the_first_load_is_shown()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        var isLater = false;
        page.Reads.Answers["GetContextAsync"] = args => AnswerAsync(args);
        async Task<WorkspaceGitChangesView> AnswerAsync(object?[] args)
        {
            var read = await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
            if (!isLater)
            {
                isLater = true;
                await page.ScanAsync(files: Changed("src/b.cs"));
            }

            return read;
        }

        await page.OpenListAsync();

        await ShowsAsync(page, "src/b.cs");
    }

    [Fact]
    public async Task Only_the_shown_context_is_followed_also_while_another_one_is_chosen()
    {
        await using var page = await CreateAsync();
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.ScanAsync(feature, files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        await page.WaitForEarlierJobsAsync();
        await page.UntilAsync(() => !page.Field<bool>("_isFollowing"), "the look");
        var looks = page.Reads.Named("GetContextStampsAsync").Count;
        await page.ScanAsync(feature, files: Changed("src/f.cs"));
        await page.OnPageAsync(() => Task.CompletedTask);
        Assert.Equal(looks, page.Reads.Named("GetContextStampsAsync").Count);
        await ShowsAsync(page, "src/a.cs");

        var slow = page.Hold();
        page.Reads.Answers["GetContextAsync"] = args => AnswerAsync(args);
        async Task<WorkspaceGitChangesView> AnswerAsync(object?[] args)
        {
            var read = await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
            await slow.Task;
            return read;
        }
        await page.ChooseAsync(feature);
        await page.UntilAsync(() => page.Reads.Named("GetContextAsync").Any(a => Equals(a[1], feature)), "the load");
        await page.ScanAsync(feature, files: Changed("src/g.cs"));
        await page.ScanAsync(files: Changed("src/late.cs"));
        slow.SetResult();

        await ShowsAsync(page, "src/g.cs");
    }

    /// <summary>A scan that finds the same costs one small read.</summary>
    [Fact]
    public async Task What_did_not_change_is_not_read_again()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        await page.WaitForEarlierJobsAsync();
        var (patches, loads) = (Patches(page), page.Reads.Named("GetContextSummariesAsync").Count);

        for (var i = 0; i < 3; i++)
            page.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(page.Ctx.WorkspaceId, page.Workspace.Value);
        await page.OnPageAsync(() => Task.CompletedTask);
        await page.UntilAsync(() => !page.Field<bool>("_isFollowing"), "the look");

        Assert.Equal((patches, loads), (Patches(page), page.Reads.Named("GetContextSummariesAsync").Count));
    }

    [Fact]
    public async Task An_error_comes_and_goes_with_the_same_files()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");

        await page.FailAsync("The HEAD is damaged.");
        await page.UntilAsync(() => page.Field<WorkspaceGitChangesView?>("_view")!.Repositories.Single().LastErrorMessage == "The HEAD is damaged.", "the error");

        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.UntilAsync(() => page.Field<WorkspaceGitChangesView?>("_view")!.Repositories.Single().LastErrorCode is null, "no error");
    }

    /// <summary>Unlinking tells every context, and no single repository.</summary>
    [Fact]
    public async Task A_repository_that_left_the_Workspace_leaves_the_list()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.AddRepositoryAsync("second", page.Workspace, Changed("src/s.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs", "src/s.cs");

        await using (var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.WorkspaceRepositories.Where(r => r.WorkspaceRepositoryId != page.Ctx.WorkspaceRepositoryId).ExecuteDeleteAsync();
        page.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(page.Ctx.WorkspaceId, IWorkspaceGitChangesNotifier.AllContexts);

        await ShowsAsync(page, "src/a.cs");
    }

    /// <summary>The look at the database fails: the whole load is tried once, and it says what is wrong. The next news brings the files.</summary>
    [Fact]
    public async Task After_a_failed_look_the_next_news_loads_the_files()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        page.Reads.Answers["GetContextStampsAsync"] = page.Reads.Answers["GetContextSummariesAsync"] = _ => throw new InvalidOperationException("locked");

        await page.ScanAsync(files: Changed("src/b.cs"));
        await page.UntilAsync(() => page.Field<string?>("_errorMessage") is not null && !page.Field<bool>("_isFollowing"), "the failure");
        page.Reads.Answers.Remove("GetContextStampsAsync");
        page.Reads.Answers.Remove("GetContextSummariesAsync");
        await page.ScanAsync(files: Changed("src/c.cs"));

        await ShowsAsync(page, "src/c.cs");
        Assert.Null(page.Field<string?>("_errorMessage"));
    }

    /// <summary>The look failed, and while the whole load runs in its place something else is stored. That load has read already.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_is_stored_while_a_failed_look_is_repaired_is_shown(bool isLoadGood)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        await page.WaitForEarlierJobsAsync();
        await page.UntilAsync(() => !page.Field<bool>("_isFollowing"), "the look");
        var (hasRead, held) = (page.Hold(), page.Hold());
        page.Reads.Answers["GetContextStampsAsync"] = _ => throw new InvalidOperationException("locked");
        page.Reads.Answers["GetContextAsync"] = args => ReadAsync(args);
        await page.ScanAsync(files: Changed("src/b.cs"));
        await hasRead.Task.WaitAsync(TimeSpan.FromSeconds(20));

        page.Reads.Answers.Remove("GetContextStampsAsync");
        page.Reads.Answers.Remove("GetContextAsync");
        await page.ScanAsync(files: Changed("src/c.cs"));
        await page.OnPageAsync(() => Task.CompletedTask);
        held.SetResult();

        await ShowsAsync(page, "src/c.cs");

        async Task<WorkspaceGitChangesView> ReadAsync(object?[] args)
        {
            var read = await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
            hasRead.SetResult();
            await held.Task;
            return isLoadGood ? read : throw new InvalidOperationException("locked");
        }
    }

    /// <summary>The files could not be loaded, and the next try fails too. What is stored during that one is tried again.</summary>
    [Fact]
    public async Task What_is_stored_during_another_failed_load_is_shown()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        await page.WaitForEarlierJobsAsync();
        page.Reads.Answers["GetContextStampsAsync"] = page.Reads.Answers["GetContextSummariesAsync"] = _ => throw new InvalidOperationException("locked");
        await page.ScanAsync(files: Changed("src/b.cs"));
        await page.UntilAsync(() => page.Field<string?>("_errorMessage") is not null && !page.Field<bool>("_isFollowing"), "the failure");
        var (begun, held) = (page.Hold(), page.Hold());
        page.Reads.Answers["GetContextSummariesAsync"] = _ => FailAsync();
        await page.ScanAsync(files: Changed("src/c.cs"));
        await begun.Task.WaitAsync(TimeSpan.FromSeconds(20));

        page.Reads.Answers.Remove("GetContextStampsAsync");
        page.Reads.Answers.Remove("GetContextSummariesAsync");
        await page.ScanAsync(files: Changed("src/d.cs"));
        await page.OnPageAsync(() => Task.CompletedTask);
        held.SetResult();

        await ShowsAsync(page, "src/d.cs");

        async Task<WorkspaceGitChangesSummariesView> FailAsync()
        {
            begun.SetResult();
            await held.Task;
            throw new InvalidOperationException("locked");
        }
    }

    [Fact]
    public async Task A_look_that_keeps_failing_is_not_repeated_without_news()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        await page.WaitForEarlierJobsAsync();
        await page.UntilAsync(() => !page.Field<bool>("_isFollowing"), "the look");
        page.Reads.Answers["GetContextStampsAsync"] = _ => throw new InvalidOperationException("locked");
        var looks = page.Reads.Named("GetContextStampsAsync").Count;

        await page.ScanAsync(files: Changed("src/b.cs"));
        await ShowsAsync(page, "src/b.cs");
        await page.UntilAsync(() => !page.Field<bool>("_isFollowing"), "the look");

        Assert.Equal(looks + 1, page.Reads.Named("GetContextStampsAsync").Count);
    }

    [Fact]
    public async Task A_look_that_hangs_ends_with_the_page()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        await page.WaitForEarlierJobsAsync();
        await page.UntilAsync(() => !page.Field<bool>("_isFollowing"), "the look");
        var token = new TaskCompletionSource<CancellationToken>();
        page.Reads.Answers["GetContextStampsAsync"] = args => HangAsync((CancellationToken)args[2]!);
        await page.ScanAsync(files: Changed("src/b.cs"));
        var given = await token.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(given.IsCancellationRequested);
        page.Reads.Answers.Remove("GetContextStampsAsync");

        await page.ReplacePageAsync();

        Assert.True(given.IsCancellationRequested);

        async Task<IReadOnlyList<GitChangesRepositoryStamp>> HangAsync(CancellationToken cancellationToken)
        {
            token.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }
    }

    [Fact]
    public async Task A_page_that_is_gone_listens_no_more()
    {
        int Listening(ChangesPageFixture page) => ((Delegate?)typeof(WorkspaceGitChangesNotifier).GetField("Changed", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(page.Ctx.Resolve<IWorkspaceGitChangesNotifier>()))?.GetInvocationList().Count(d => d.Target is WorkspaceGitChanges) ?? 0;
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed("src/a.cs"));
        await page.OpenListAsync();
        await ShowsAsync(page, "src/a.cs");
        Assert.Equal(1, Listening(page));

        await page.ReplacePageAsync();

        await page.UntilAsync(() => page.Pages == 2 && Listening(page) == 1, "only the new page");
    }
}
