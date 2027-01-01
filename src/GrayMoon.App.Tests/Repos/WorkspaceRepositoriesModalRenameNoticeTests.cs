using System.Text.RegularExpressions;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// The rename notice of the repositories dialog drew its renames as a list, so the browser put a dot before each one.
/// Its lines are now the lines of the message corner, and one rename has its own words.
/// </summary>
public sealed class WorkspaceRepositoriesModalRenameNoticeTests
{
    private static readonly RenamedRepositoryInfo Engineering = new() { OrgName = "Jandini", OldName = "GrayMoon.Engineering", NewName = "GrayMoon.Engineer" };
    private static readonly RenamedRepositoryInfo Alpha = new() { OrgName = "acme", OldName = "alpha-old", NewName = "alpha" };

    [Fact]
    public async Task A_rename_is_a_line_without_a_list()
    {
        var notice = Notice(await RenderAsync([Engineering]));

        Assert.DoesNotContain("<li", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("<ul", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("gm-callout__list", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rename_shows_the_owner_the_old_name_an_arrow_and_the_new_name()
    {
        var notice = Notice(await RenderAsync([Engineering]));

        Assert.Contains(
            "<span class=\"gm-corner-line__owner\">Jandini /</span>"
            + "<span class=\"gm-corner-line__old\">GrayMoon.Engineering</span>"
            + "<i class=\"bi bi-arrow-right gm-corner-line__arrow\" aria-label=\"renamed to\"></i>"
            + "<span class=\"gm-corner-line__name\">GrayMoon.Engineer</span>",
            notice,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_line_has_the_tooltip_of_the_message_corner()
    {
        var notice = Notice(await RenderAsync([Engineering]));

        Assert.Contains("title=\"Jandini / GrayMoon.Engineering to GrayMoon.Engineer\"", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_rename_has_a_title_and_a_text_for_one()
    {
        var notice = Notice(await RenderAsync([Engineering]));

        Assert.Contains("<div class=\"gm-callout__title\">A repository was renamed in GitHub.</div>", notice, StringComparison.Ordinal);
        Assert.Contains("<div class=\"gm-callout__text\">It was updated automatically. Workspace links are kept.</div>", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_renames_have_a_line_each_in_their_order_and_the_words_for_several()
    {
        var notice = Notice(await RenderAsync([Engineering, Alpha]));

        Assert.Contains("<div class=\"gm-callout__title\">Repositories were renamed in GitHub.</div>", notice, StringComparison.Ordinal);
        Assert.Contains("<div class=\"gm-callout__text\">They were updated automatically. Workspace links are kept.</div>", notice, StringComparison.Ordinal);
        Assert.Equal(
            ["Jandini / GrayMoon.Engineering to GrayMoon.Engineer", "acme / alpha-old to alpha"],
            Regex.Matches(notice, "<div class=\"gm-corner-line\" title=\"([^\"]*)\">").Select(line => line.Groups[1].Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_rename_without_an_owner_starts_with_the_old_name(string? owner)
    {
        var notice = Notice(await RenderAsync([new RenamedRepositoryInfo { OrgName = owner, OldName = "alpha-old", NewName = "alpha" }]));

        Assert.Contains(
            "<div class=\"gm-corner-line\" title=\"alpha-old to alpha\"><span class=\"gm-corner-line__old\">alpha-old</span>",
            notice,
            StringComparison.Ordinal);
        Assert.DoesNotContain("gm-corner-line__owner", notice, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_rename_there_is_no_notice(bool emptyList)
    {
        var html = await RenderAsync(emptyList ? [] : null);

        Assert.Contains("modal-repos-container", html, StringComparison.Ordinal);
        Assert.DoesNotContain("gm-callout", html, StringComparison.Ordinal);
        Assert.DoesNotContain("renamed in GitHub", html, StringComparison.Ordinal);
    }

    /// <summary>The part of the dialog from the notice on; the rest of the dialog has its own titles and lists.</summary>
    private static string Notice(string html)
    {
        var start = html.IndexOf("<div class=\"gm-callout ", StringComparison.Ordinal);
        Assert.True(start >= 0, "The dialog shows no rename notice.");
        return html[start..html.IndexOf("<div class=\"modal-footer\"", start, StringComparison.Ordinal)];
    }

    /// <summary>The dialog as a page shows it after a fetch, without the white space between elements.</summary>
    private static async Task<string> RenderAsync(IReadOnlyList<RenamedRepositoryInfo>? renames)
    {
        var tracker = new WorkerConnectionTracker("2.0.0");
        var bridge = new WorkerBridge(null!, tracker, null!, Options.Create(new WorkerBridgeOptions()), NullLogger<WorkerBridge>.Instance);
        await using var services = new ServiceCollection()
            .AddSingleton<IRepositoryListQueryService, NoRepositories>()
            .AddSingleton<IJSRuntime, NoScript>()
            .AddSingleton(_ => new WorkerNoticeService(tracker, bridge))
            .BuildServiceProvider();
        await using var page = new ComponentTestRenderer(services);
        await page.RenderAsync<WorkspaceRepositoriesModal>(new()
        {
            [nameof(WorkspaceRepositoriesModal.IsVisible)] = true,
            [nameof(WorkspaceRepositoriesModal.HasConnectors)] = true,
            [nameof(WorkspaceRepositoriesModal.RenameWarnings)] = renames,
        });
        return Regex.Replace(await page.HtmlAsync(), @">\s+<", "><");
    }

    private sealed class NoRepositories : IRepositoryListQueryService
    {
        public Task<bool> AnyAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<int> CountAsync(RepositoryListFilter filter, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<RepositoryListPageResult> GetPageAsync(RepositoryListRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<int>> GetMatchingIdsAsync(RepositoryListFilter filter, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyList<RepositoryListItemDto>> GetByIdsAsync(IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RepositoryListItemDto>>([]);

        public Task<IReadOnlyList<int>> FilterExistingIdsAsync(IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyDictionary<string, int>> GetIdsByCloneUrlsAsync(IReadOnlyList<string> cloneUrls, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
    }

    private sealed class NoScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult<TValue>(default!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult<TValue>(default!);
    }
}
