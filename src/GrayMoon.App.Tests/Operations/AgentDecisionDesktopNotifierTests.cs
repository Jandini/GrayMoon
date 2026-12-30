using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Operations;

namespace GrayMoon.App.Tests.Operations;

/// <summary>One Windows notification per request that starts to wait for a person, and nothing for a change that adds none.</summary>
public sealed class AgentDecisionDesktopNotifierTests
{
    private static IReadOnlyList<DesktopNotification> Sent(AgentDecisionTestContext f) =>
        f.Desktop.ClientsImpl.AllProxy.Sent.ToArray().Select(m =>
        {
            Assert.Equal("Notify", m.Method);
            return Assert.IsType<DesktopNotification>(Assert.Single(m.Args));
        }).ToList();

    private static async Task<IReadOnlyList<DesktopNotification>> SentWhenAsync(AgentDecisionTestContext f, int count)
    {
        for (var i = 0; i < 200 && f.Desktop.ClientsImpl.AllProxy.Sent.Count < count; i++)
            await Task.Delay(25);
        var sent = Sent(f);
        Assert.Equal(count, sent.Count);
        return sent;
    }

    private static async Task<AgentDecisionDesktopNotifier> StartAsync(AgentDecisionTestContext f, bool connected = true)
    {
        var notifier = f.Create<AgentDecisionDesktopNotifier>();
        await notifier.StartAsync(CancellationToken.None);
        if (connected)
            notifier.OnDesktopConnected("desktop");
        return notifier;
    }

    [Fact]
    public async Task Each_new_request_is_announced_once_and_opens_no_page()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f);

        var approval = await f.RequestApprovalAsync(f.A, summary: "agent text");
        await SentWhenAsync(f, 1);
        var merge = await f.RequestMergeAsync(f.B);
        await SentWhenAsync(f, 2);
        // The same request again returns the open one; approving another raises Changed too.
        var work = await f.RequestWorkAsync(f.B, note: "agent note");
        await f.RequestWorkAsync(f.B);
        var sent = await SentWhenAsync(f, 3);

        Assert.Equal([approval.ApprovalId, merge.AuthorizationId, work.AuthorizationId], sent.Select(n => n.Id));
        Assert.All(sent, n => Assert.Null(n.NavigationPath));
        Assert.Equal(["Remove Feature", "Merge Feature", "Commit and push in a Feature"], sent.Select(n => n.Title));
        Assert.Equal(["test-ws / orders\nClaude Code", "Beta / billing\nClaude Code", "Beta / billing\nClaude Code"], sent.Select(n => n.Message));
        Assert.DoesNotContain(sent, n => $"{n.Title}\n{n.Message}".Contains(" - ", StringComparison.Ordinal));
        Assert.DoesNotContain(sent, n => n.Message.Contains("agent text", StringComparison.Ordinal) || n.Message.Contains("agent note", StringComparison.Ordinal));
        await notifier.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_change_without_a_new_request_sends_nothing_and_decided_ids_are_forgotten()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f);
        var first = await f.RequestApprovalAsync(f.A);
        await f.RequestMergeAsync(f.A);
        await SentWhenAsync(f, 2);

        // Two changes that add nothing, then one that does: only the last is sent.
        Assert.True(await f.Approvals.ApproveAsync(first.ApprovalId));
        Assert.Equal(ApprovalUseResult.Granted, await f.Approvals.TryUseAsync(first.ApprovalId, f.GrantId, "feature.remove",
            GrayMoon.Application.Operations.OperationScope.Context(f.A.WorkspaceId, f.A.Feature), "args", "evidence", GrayMoon.Application.Operations.OperationId.New()));
        var last = await f.RequestApprovalAsync(f.B);

        Assert.Equal(last.ApprovalId, (await SentWhenAsync(f, 3))[2].Id);
        for (var i = 0; i < 200 && notifier.AnnouncedCount != 2; i++)
            await Task.Delay(25);
        Assert.Equal(2, notifier.AnnouncedCount);
        await notifier.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_request_that_waited_before_Desktop_connected_is_announced_once_when_it_does()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        var waiting = await f.RequestApprovalAsync(f.A);
        using var notifier = await StartAsync(f, connected: false);
        var second = await f.RequestApprovalAsync(f.B);
        Assert.Empty(Sent(f));

        notifier.OnDesktopConnected("desktop");
        Assert.Equal([waiting.ApprovalId, second.ApprovalId], (await SentWhenAsync(f, 2)).Select(n => n.Id));

        // The connection drops and comes back: nothing is said twice, and what came meanwhile is said.
        notifier.OnDesktopDisconnected("desktop");
        var meanwhile = await f.RequestMergeAsync(f.A);
        notifier.OnDesktopConnected("desktop");
        Assert.Equal(meanwhile.AuthorizationId, (await SentWhenAsync(f, 3))[2].Id);
        await notifier.StopAsync(CancellationToken.None);
    }

    /// <summary>A send reaches nobody, and still succeeds, when the connection went after the check.</summary>
    [Fact]
    public async Task A_request_sent_while_the_connection_dropped_is_announced_at_the_next_connection()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f);
        f.Desktop.ClientsImpl.AllProxy.OnNextSend = () => notifier.OnDesktopDisconnected("desktop");
        var asked = await f.RequestApprovalAsync(f.A);
        await SentWhenAsync(f, 1);

        notifier.OnDesktopConnected("desktop");

        Assert.Equal([asked.ApprovalId, asked.ApprovalId], (await SentWhenAsync(f, 2)).Select(n => n.Id));
        // Delivered now: another connection says nothing again.
        notifier.OnDesktopDisconnected("desktop");
        notifier.OnDesktopConnected("desktop");
        var next = await f.RequestApprovalAsync(f.B);
        Assert.Equal(next.ApprovalId, (await SentWhenAsync(f, 3))[2].Id);
        await notifier.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_request_sent_while_Desktop_reconnected_is_announced_to_the_new_connection()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f);
        f.Desktop.ClientsImpl.AllProxy.OnNextSend = () =>
        {
            notifier.OnDesktopDisconnected("desktop");
            notifier.OnDesktopConnected("desktop again");
        };

        var asked = await f.RequestApprovalAsync(f.A);

        Assert.Equal([asked.ApprovalId, asked.ApprovalId], (await SentWhenAsync(f, 2)).Select(n => n.Id));
        await notifier.StopAsync(CancellationToken.None);
    }

    /// <summary>The hub is what tells the notifier: a second connection keeps it going, and only the last one to go stops it.</summary>
    [Fact]
    public async Task The_hub_reports_each_connection_and_its_end()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f, connected: false);
        var first = await f.RequestApprovalAsync(f.A);

        await f.CreateHub(notifier, "one").OnConnectedAsync();
        Assert.Equal(first.ApprovalId, Assert.Single(await SentWhenAsync(f, 1)).Id);
        await f.CreateHub(notifier, "two").OnConnectedAsync();
        await f.CreateHub(notifier, "one").OnDisconnectedAsync(null);
        var second = await f.RequestApprovalAsync(f.B);
        Assert.Equal(second.ApprovalId, (await SentWhenAsync(f, 2))[1].Id);

        await f.CreateHub(notifier, "two").OnDisconnectedAsync(null);
        var alone = await f.RequestMergeAsync(f.A);
        await Task.Delay(200);
        Assert.Equal(2, Sent(f).Count);
        await f.CreateHub(notifier, "three").OnConnectedAsync();
        Assert.Equal(alone.AuthorizationId, (await SentWhenAsync(f, 3))[2].Id);
        await notifier.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Long_names_leave_the_whole_text_inside_a_Windows_notification()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f);
        await f.RenameAsync(f.B, new string('w', 200), new string('f', 100));

        await f.RequestWorkAsync(f.B);

        var message = Assert.Single(await SentWhenAsync(f, 1)).Message;
        Assert.EndsWith($"\n{AgentDecisionTestContext.Client}", message);
        Assert.Equal(2, message.Split('\n').Length);
        Assert.InRange(message.Length, 1, 255);
        await notifier.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Nothing_is_announced_after_the_App_stopped()
    {
        await using var f = await AgentDecisionTestContext.CreateAsync();
        using var notifier = await StartAsync(f);
        await f.RequestApprovalAsync(f.A);
        await SentWhenAsync(f, 1);

        await notifier.StopAsync(CancellationToken.None);
        await f.RequestApprovalAsync(f.B);

        foreach (var store in new object[] { f.Approvals, f.Merges, f.Work, f.McpAccess })
        {
            var handlers = (Delegate?)store.GetType().GetField("Changed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store);
            Assert.DoesNotContain(handlers?.GetInvocationList() ?? [], h => ReferenceEquals(h.Target, notifier));
        }

        Assert.Single(Sent(f));
    }
}
