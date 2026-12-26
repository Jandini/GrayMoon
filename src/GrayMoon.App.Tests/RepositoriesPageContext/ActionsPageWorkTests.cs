using GrayMoon.App.Components.Pages;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Ui;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>What the Actions page still owes after it, or the context of the click, was left; and what it does beside its own load.</summary>
public sealed class ActionsPageWorkTests
{
    [Fact]
    public async Task Workflows_that_were_not_started_because_the_page_was_left_are_said()
    {
        await using var page = await OpenAsync();
        var (run, github, started) = await RunAsync(page, 40);

        await page.LeaveAsync();
        // The page starts the first ones in one turn, so all of them are counted by now.
        var count = started();
        github.SetResult();
        await run;

        // What had begun is finished; no further one begins in the background.
        Assert.Equal(count, started());
        var said = Assert.Single(page.Corner);
        Assert.Equal((MessageSeverity.Warning, "Re-run all did not finish", "Feature other", $"{40 - count} of 40 workflows were not started, because the page was left."),
            (said.Severity, said.Title, said.Text, said.Lines.Single().Name));
        Assert.Empty(page.Toasts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workflows_that_failed_after_the_page_or_their_Feature_was_left_stay_in_the_corner(bool isPageLeft)
    {
        await using var page = await OpenAsync();
        var (run, github, _) = await RunAsync(page, 1);

        await (isPageLeft ? page.LeaveAsync() : page.ChooseAsync(page.Workspace));
        github.SetException(new InvalidOperationException("GitHub said no."));
        await run;

        var said = Assert.Single(page.Corner);
        Assert.Equal((MessageSeverity.Error, "Re-run all did not finish", "Feature other"), (said.Severity, said.Title, said.Text));
        Assert.Equal("graymoon-api", said.Lines.Single().Name);
        Assert.Contains("GitHub said no.", said.Lines.Single().Detail);
        Assert.Empty(page.Toasts);
    }

    [Fact]
    public async Task Workflows_that_were_all_started_before_the_page_was_left_say_nothing()
    {
        await using var page = await OpenAsync();
        var (run, github, _) = await RunAsync(page, 1);

        await page.LeaveAsync();
        github.SetResult();
        await run;

        Assert.Empty(page.Corner);
        Assert.Empty(page.Toasts);
    }

    // ---- the DbContext of the circuit: the next load reads on it

    [Fact]
    public async Task The_AI_filter_is_stored_beside_the_DbContext_that_the_page_loads_with()
    {
        await using var page = await OpenAsync();
        var before = ((Workspace)page.Field("workspace")!).ExcludeAiWorkflows;
        page.Sent.Forget();

        await page.CallAsync("ToggleExcludeAiWorkflowsAsync");

        Assert.Empty(page.Sent.Texts);
        Assert.Equal(!before, ((Workspace)page.Field("workspace")!).ExcludeAiWorkflows);
    }

    /// <summary>Without a catch it ended the circuit, and with it everything the tab showed.</summary>
    [Fact]
    public async Task An_AI_filter_that_could_not_be_stored_is_said_and_stays_as_it_was()
    {
        await using var page = await OpenAsync();
        var before = ((Workspace)page.Field("workspace")!).ExcludeAiWorkflows;
        await page.ExecuteSqlAsync("CREATE TRIGGER no_update BEFORE UPDATE ON Workspaces BEGIN SELECT RAISE(ABORT, 'disk is full'); END");

        await page.CallAsync("ToggleExcludeAiWorkflowsAsync");

        Assert.Single(page.Toasts);
        Assert.Equal(before, ((Workspace)page.Field("workspace")!).ExcludeAiWorkflows);
        Assert.False((bool)page.Field("_isTogglingAiFilter")!);
    }

    /// <summary>
    /// The save of the filter waits for its turn to write, and the person chooses another context, whose load reads the
    /// Workspace and whose workflows are started again. All of it was on the one DbContext of the tab.
    /// </summary>
    [Theory]
    [InlineData("load")]
    [InlineData("rerun")]
    public async Task What_the_page_reads_while_the_filter_is_being_stored_does_not_meet_the_save(string read)
    {
        await using var file = await DatabaseFile.CreateAsync();
        int workspaceId;
        await using (var db = file.Open())
        {
            var workspace = new Workspace { Name = "Demo" };
            db.Add(workspace);
            db.Add(new Connector { ConnectorName = "GitHub", ConnectorType = ConnectorType.GitHub, ApiBaseUrl = "http://127.0.0.1:9/", UserToken = "test-token", IsActive = false });
            await db.SaveChangesAsync();
            workspaceId = workspace.WorkspaceId;
        }

        await using var circuit = file.Services.CreateAsyncScope();
        var workspaces = circuit.ServiceProvider.GetRequiredService<WorkspaceRepository>();
        await using var other = file.Open();
        await using var writing = await other.Database.BeginTransactionAsync();
        var save = workspaces.UpdateExcludeAiWorkflowsAsync(workspaceId, false);
        Assert.False(save.IsCompleted, save.Exception?.ToString() ?? "nothing holds the save back");

        if (read == "load")
            Assert.NotNull(await workspaces.GetByIdAsync(workspaceId));
        else
        {
            // The connector is found; GitHub is not there.
            var failure = await Record.ExceptionAsync(() => circuit.ServiceProvider.GetRequiredService<GitHubActionsService>()
                .RerunWorkflowAsync(new GitHubActionEntry { RunId = 1, Owner = "o", RepositoryName = "r", ConnectorName = "GitHub" }));
            Assert.IsNotType<InvalidOperationException>(failure);
        }

        await writing.RollbackAsync();
        await save;
        await using var after = file.Open();
        Assert.False((await after.Workspaces.FindAsync(workspaceId))!.ExcludeAiWorkflows);
    }

    private static async Task<ContextPage<WorkspaceActions>> OpenAsync()
    {
        var page = await ContextPage<WorkspaceActions>.CreateAsync();
        await page.OpenAsync(page.Feature);
        return page;
    }

    private static async Task<(Task Run, TaskCompletionSource GitHub, Func<int> Started)> RunAsync(ContextPage<WorkspaceActions> page, int count)
    {
        var row = Assert.Single(page.Rows);
        var github = new TaskCompletionSource();
        var started = 0;
        List<(WorkspaceActions.WorkspaceActionRow, WorkspaceActions.WorkflowActionLine)> lines =
            [.. Enumerable.Range(1, count).Select(i => (row, new WorkspaceActions.WorkflowActionLine { Action = new ActionStatusInfo { Status = "failed", BranchName = row.CiBranchName, WorkflowId = i, RunId = i } }))];
        var run = page.CallAsync("RunBulkAsync", lines, "Re-running", "Re-run all", "Re-ran", null,
            (Func<GitHubActionEntry, Task>)(_ => { Interlocked.Increment(ref started); return github.Task; }), false);
        await page.UntilAsync(() => started > 0, "the first ones are asked for");
        return (run, github, () => started);
    }
}
