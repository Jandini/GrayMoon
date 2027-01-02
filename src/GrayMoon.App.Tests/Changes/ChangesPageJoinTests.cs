using System.Reflection;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.GitChanges;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;
using static GrayMoon.App.Tests.Changes.ChangesPageMutationTests;

namespace GrayMoon.App.Tests.Changes;

/// <summary>Where the page, the one list and the box of the commit message meet: what a row, a key or a job brings that is not of the page any more.</summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageJoinTests
{
    /// <summary>
    /// A row of a commit has no repository of the Workspace. Its key can be that of a working row, so the rows of the page itself have no repository
    /// here: only the number can refuse then.
    /// </summary>
    [Theory]
    [InlineData("StageAsync", GitChangesTreeRowKind.File, false)]
    [InlineData("StageAsync", GitChangesTreeRowKind.Repository, false)]
    [InlineData("UnstageAsync", GitChangesTreeRowKind.File, true)]
    [InlineData("UnstageAsync", GitChangesTreeRowKind.Repository, true)]
    [InlineData("ConfirmDiscardFileOrFolderAsync", GitChangesTreeRowKind.File, false)]
    [InlineData("ConfirmDiscardFileOrFolderAsync", GitChangesTreeRowKind.Repository, false)]
    public async Task A_row_without_a_repository_starts_nothing(string click, GitChangesTreeRowKind kind, bool isStaged)
    {
        await using var page = await OpenChangedAsync(click);
        TakeRepositoriesFromRows(page);
        var row = page.Field<List<GitChangesTreeRow>>("_rows").First(r => r.Kind == kind && r.IsStagedSection == isStaged);

        await ExpectNothingAsync(page, () => page.CallAsync(
            click, row.WorkspaceRepositoryId, kind == GitChangesTreeRowKind.File ? GitChangeOperationScope.ExplicitPaths : GitChangeOperationScope.Repository,
            row.FilePath is { } path ? new[] { path } : Array.Empty<string>(), row.Key));
    }

    [Theory]
    [InlineData("stage selected", "StageSelectedAsync")]
    [InlineData("unstage selected", "UnstageSelectedAsync")]
    [InlineData("discard selected", "ConfirmDiscardSelected")]
    public async Task Selected_rows_without_a_repository_start_nothing(string way, string click)
    {
        await using var page = await OpenChangedAsync(way);
        Assert.NotEmpty(page.Field<HashSet<string>>("_multiSelectedKeys"));
        TakeRepositoriesFromRows(page);

        await ExpectNothingAsync(page, () => page.CallAsync(click));
    }

    private static void TakeRepositoriesFromRows(ChangesPageFixture page) =>
        SetField(page, "_rows", page.Field<List<GitChangesTreeRow>>("_rows").Select(r => r with { WorkspaceRepositoryId = 0 }).ToList());

    private static async Task ExpectNothingAsync(ChangesPageFixture page, Func<Task> click)
    {
        await page.WaitForEarlierJobsAsync();
        var before = page.LastJob;

        await click();

        // A job is admitted before the click returns, and the page hears of each.
        Assert.Same(before, page.LastJob);
        Assert.Empty(page.Field<HashSet<int>>("_mutatingRepositoryIds"));
        Assert.DoesNotContain("modal-dialog", await page.Renderer.HtmlAsync());
        Assert.Empty(page.Toasts.Toasts);
        Assert.Empty(page.Mutations);
    }

    /// <summary>The key was pressed in the box that the commit replaced. It brings the whole text of that box with it, which is committed.</summary>
    [Fact]
    public async Task A_key_that_comes_after_the_commit_does_not_bring_the_message_back()
    {
        await using var page = await OpenChangedAsync("commit all");
        var memory = page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>();
        var pressed = Box(page).OnMessageInput;
        await StartAsync(page, "commit all");
        await page.UntilAsync(() => page.LastJob is { State: BackgroundJobState.Completed } && page.Field<string>("_workspaceCommitMessage") == "", "the commit");

        await page.OnPageAsync(() => pressed.InvokeAsync(new ChangeEventArgs { Value = "Message." }));

        Assert.Equal("", page.Field<string>("_workspaceCommitMessage"));
        Assert.Equal("", memory.Get(page.Ctx.WorkspaceId, page.Workspace.Value) ?? "");
        Assert.Equal("", Box(page).Message);

        // The box that is there now takes the next message.
        await page.OnPageAsync(() => Box(page).OnMessageInput.InvokeAsync(new ChangeEventArgs { Value = "The next one" }));
        Assert.Equal("The next one", memory.Get(page.Ctx.WorkspaceId, page.Workspace.Value));
    }

    /// <summary>The box that is shown. It is another component after a change of the page around it.</summary>
    private static ChangesCommitBox Box(ChangesPageFixture page)
    {
        var activator = typeof(ChangesPageFixture).GetField("_activator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        return ((IEnumerable<IComponent>)activator.GetType().GetProperty("Created")!.GetValue(activator)!).OfType<ChangesCommitBox>().Last();
    }

    /// <summary>"Push committed" was asked for at the click. The work goes on without the page, and without the whole circuit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_push_after_a_commit_is_made_also_when_nobody_is_there_any_more(bool isCircuitGone)
    {
        await using var page = await OpenChangedAsync("commit all and push");
        var committed = page.Hold<GitChangesCommitResult>();
        page.Operations.Answers["CommitAsync"] = _ => committed.Task;
        page.Pushes.Answers["PushAsync"] = args => Task.FromResult(OperationResult.Ok() with { PushedRepositoryIds = (IReadOnlySet<int>)args[2]! });
        await StartAsync(page, "commit all and push");
        await page.UntilAsync(() => page.Mutations.Count == 1, "the commit");
        var job = page.LastJob!;

        if (isCircuitGone)
            await EndCircuitAsync(page);
        else
            await page.OnPageAsync(() => page.Page.DisposeAsync().AsTask());
        committed.SetResult(new GitChangesCommitResult { Success = true });
        await page.UntilAsync(() => job.State != BackgroundJobState.Running, "the end of the job");

        Assert.Equal(BackgroundJobState.Completed, job.State);
        Assert.Equal([page.Ctx.RepositoryId], (IReadOnlySet<int>)Assert.Single(page.Pushes.Named("PushAsync"))[2]!);
        // The message was used, and is not there at the next visit.
        Assert.Equal("", page.Ctx.Resolve<WorkspaceGitChangesCommitMessageMemory>().Get(page.Ctx.WorkspaceId, page.Workspace.Value) ?? "");
    }

    /// <summary>As the host of a circuit ends it: its components first, on their dispatcher, then its services.</summary>
    private static async Task EndCircuitAsync(ChangesPageFixture page)
    {
        await page.OnPageAsync(() => page.Renderer.DisposeAsync().AsTask());
        var scope = (AsyncServiceScope)typeof(ChangesPageFixture).GetField("_scope", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        await scope.DisposeAsync();
    }
}
