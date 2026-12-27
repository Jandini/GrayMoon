using System.Text.RegularExpressions;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Every message goes through the message design (css/messages.css): the Callout component, the page strips, the
/// bottom-right corner and the Worker card. Hand-written callout markup, Bootstrap alerts, the old page callouts and
/// a toast that only says the Worker is missing would bring back the looks the design replaced.
/// </summary>
public sealed class MessageMarkupConventionTests
{
    /// <summary>The components that render the callout markup themselves.</summary>
    private static readonly string[] MessageComponents =
    [
        "Components/Shared/Callout.razor",
        "Components/Shared/MessageCorner.razor",
        "Components/Shared/WorkerCard.razor",
        "Components/AiOperations/AgentDecisionCards.razor",
    ];

    private static IEnumerable<string> ComponentFiles() =>
        Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components"), "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".razor", StringComparison.Ordinal) || file.EndsWith(".cs", StringComparison.Ordinal));

    [Fact]
    public void Only_the_message_components_write_callout_markup()
    {
        var offenders = ComponentFiles()
            .Where(file => !MessageComponents.Contains(ConventionSource.Relative(file)))
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "class=\"[^\"]*\\bgm-callout( |\")"))
            .Select(ConventionSource.Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void No_component_uses_bootstrap_alerts_or_the_old_page_callouts()
    {
        var offenders = ComponentFiles()
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "class=\"[^\"]*\\b(alert|alert-\\w+|page-error-callout|page-warning-callout|page-callout)\\b"))
            .Select(ConventionSource.Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void A_missing_worker_is_refused_through_the_worker_card_not_a_toast()
    {
        // The one quiet line in the Git Changes diff pane is the only place a page says it in its own words.
        var offenders = ComponentFiles()
            .Where(file => ConventionSource.Relative(file) != "Components/Pages/WorkspaceGitChanges.razor.cs")
            .Where(file => File.ReadAllText(file).Contains("Worker not connected. Start the GrayMoon Worker", StringComparison.Ordinal))
            .Select(ConventionSource.Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("Is the worker running")]
    [InlineData("\"Worker is offline")]
    [InlineData("Worker not connected. The file is read")]
    [InlineData("OfflineNotice")]
    [InlineData("Removing needs the Worker")]
    public void No_component_shows_its_own_worker_message(string text)
    {
        var offenders = ComponentFiles()
            .Where(file => File.ReadAllText(file).Contains(text, StringComparison.Ordinal))
            .Select(ConventionSource.Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    /// <summary>
    /// Every Workspace Repositories action that starts a page job without StartPageJob refuses first while the Worker
    /// is unavailable (Sync, Fetch, Return to Default, Push, Undo Push, Update, Create pull requests). Without the
    /// check the job ran and failed with "Sync failed. The GrayMoon Worker is not connected." in a page strip.
    /// </summary>
    [Fact]
    public void Every_repositories_page_job_refuses_without_the_worker()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(ConventionSource.AppDirectory, "Components", "Pages"), "WorkspaceRepositories*.cs"))
        {
            var text = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);
            var methods = Regex.Split(text, "\n(?=    (?:private|internal|public|protected)[^\n]*\\()");
            offenders.AddRange(methods
                .Where(method => Regex.IsMatch(method, @"(?<!private void )StartStructuralJob\(|JobService\.StartJob\((?!PageJobKey, label, async)")
                                 && !method.Contains("WorkerNotice.RefuseIfUnavailable()", StringComparison.Ordinal))
                .Select(method => $"{Path.GetFileName(file)}: {method.Split('\n')[0].Trim()}"));
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void The_corner_holds_the_toasts_the_workspace_actions_the_agent_requests_and_the_worker_card()
    {
        var layout = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Layout", "MainLayout.razor"));

        var corner = Regex.Match(layout, "<div class=\"gm-corner\">(.*?)</div>", RegexOptions.Singleline);
        Assert.True(corner.Success);
        var parts = Regex.Matches(corner.Groups[1].Value, "<(\\w+) />").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["MessageCorner", "WorkspaceActionNotificationPanel", "AgentDecisionCards", "WorkerCard"], parts);
        Assert.False(File.Exists(Path.Combine(ConventionSource.AppDirectory, "Components", "Shared", "Toast.razor")));
    }
}
