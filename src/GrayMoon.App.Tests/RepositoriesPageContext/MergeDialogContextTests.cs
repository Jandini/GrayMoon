using System.Net;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>
/// The merge dialogs warn about commits that are only in the local checkout. A Feature has a checkout of its own, so the page
/// says which context the dialog was opened in, in each of its reads.
/// </summary>
public sealed class MergeDialogContextTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_merge_dialog_warns_about_the_checkout_of_the_context_it_was_opened_in(bool isFeature)
    {
        await using var page = await OpenAsync(isFeature);

        await page.CallAsync("OpenMergeDialogAsync", page.Field<Dictionary<int, WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId]);
        Assert.Equal(Expected(isFeature), Shown());

        // After a push or a pull in the dialog, and at every poll.
        await SetCommitsAsync(page, isFeature, outgoing: 3, incoming: 4);
        await page.CallAsync("RefreshMergeDialogDetailsAsync", page.Ctx.RepositoryId, isFeature ? 8 : 7);
        Assert.Equal((true, 3, 4), Shown());

        (bool, int, int) Shown()
        {
            var details = Of(page.Field<object>("_mergePrModal"), "Details");
            return ((bool)Of(details, "IsLocalStateKnown"), (int)Of(details, "UnpushedCommitsCount"), (int)Of(details, "IncomingCommitsCount"));
        }
    }

    /// <summary>"3 uncommitted changes" leads to these files. Without the filter the page opens with its map.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_link_to_the_uncommitted_changes_opens_the_list_of_this_repository(bool isFeature)
    {
        await using var page = await OpenAsync(isFeature);
        var link = page.Field<Dictionary<int, WorkspaceRepositoryLink>>("_linkByRepoId")[page.Ctx.RepositoryId];

        await page.CallAsync("OpenMergeDialogAsync", link);

        var url = page.Given<string>(typeof(GrayMoon.App.Components.Modals.MergePullRequestModal), "ChangesUrl");
        Assert.Contains($"/changes?q=repo%3A{link.Repository!.RepositoryName}", url);
        Assert.Equal(isFeature, url.Contains($"context={page.Feature.Value}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_list_of_pull_requests_warns_about_the_checkouts_of_the_context_it_was_opened_in(bool isFeature)
    {
        await using var page = await OpenAsync(isFeature);

        await page.CallAsync("OpenMergePullRequestsDialogForAllAsync");
        await page.UntilAsync(() => Rows().Any(row => (bool)Of(row, "HasLocalWarning")), "the state of the checkout is read");
        Assert.Equal(Expected(isFeature), Shown());

        // Back from the dialog of one of them.
        await SetCommitsAsync(page, isFeature, outgoing: 3, incoming: 4);
        await page.CallAsync("RefreshBulkMergeRowAfterDrillInAsync", page.Ctx.RepositoryId);
        Assert.Equal((true, 3, 4), Shown());

        (bool, int, int) Shown()
        {
            var row = Assert.Single(Rows());
            return (!(bool)Of(row, "IsLocalStateUnknown"), (int)Of(row, "UnpushedCommitsCount"), (int)Of(row, "IncomingCommitsCount"));
        }

        IEnumerable<object> Rows() => ((System.Collections.IEnumerable)Of(page.Field<object>("_bulkMergeModal"), "Rows")).Cast<object>();
    }

    /// <summary>The state of the dialogs is private to the page.</summary>
    private static object Of(object state, string property) => state.GetType().GetProperty(property)!.GetValue(state)!;

    private static (bool, int, int) Expected(bool isFeature) => isFeature ? (true, 1, 1) : (true, 5, 6);

    private static async Task<RepositoriesPageFixture> OpenAsync(bool isFeature)
    {
        var page = await RepositoriesPageFixture.CreateAsync(new OnePullRequest());
        await SetCommitsAsync(page, isFeature: false, outgoing: 5, incoming: 6);
        await page.OpenAsync(isFeature ? page.Feature : null);
        return page;
    }

    private static async Task SetCommitsAsync(RepositoriesPageFixture page, bool isFeature, int outgoing, int incoming)
    {
        await using var db = await page.Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        if (isFeature)
            await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == page.Feature.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.OutgoingCommits, outgoing).SetProperty(r => r.IncomingCommits, incoming));
        else
            await db.WorkspaceRepositories
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.OutgoingCommits, outgoing).SetProperty(r => r.IncomingCommits, incoming).SetProperty(r => r.BranchHasUpstream, true));
    }

    /// <summary>A GitHub that knows the pull request it is asked for, open and without reviews or checks.</summary>
    private sealed class OnePullRequest : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            object? answer = path.Split('/') switch
            {
                [.., "pulls", var number] => new { number = int.Parse(number), title = "One", state = "open", mergeable = true, head = new { @ref = "feature/x", sha = "abc" }, @base = new { @ref = "main", sha = "def" }, html_url = "https://github.com" + path },
                [.., "reviews"] => Array.Empty<object>(),
                [.., "check-runs"] => new { total_count = 0, check_runs = Array.Empty<object>() },
                [.., "actions", "runs"] => new { total_count = 0, workflow_runs = Array.Empty<object>() },
                [.., "repos", _, _] => new { allow_merge_commit = true },
                _ => null,
            };
            return Task.FromResult(new HttpResponseMessage(answer is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(answer ?? new { message = "Not Found" }), System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
