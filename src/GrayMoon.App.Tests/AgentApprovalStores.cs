using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

/// <summary>What <see cref="AgentApprovalStores.AskAsync"/> asked for in one context, in every state a removal can meet.</summary>
internal sealed record AskedInContext(
    string PendingWork, string ApprovedWork, string PendingMerge, string ApprovedMerge, string RunningMerge, string PendingApproval, string ApprovedApproval);

/// <summary>The stores of what agents ask a person for, over a test's database, and what each one announced.</summary>
internal sealed class AgentApprovalStores
{
    public const string AsAsked = "work Pending, Approved; merge Pending, Approved, Running; one-time Pending, Approved";

    /// <summary>What a removal leaves: a running merge authorization belongs to its run, which closes it.</summary>
    public const string Ended = "work Closed, Closed; merge Closed, Closed, Running; one-time Expired, Expired";

    public AgentApprovalStores(IDbContextFactory<AppDbContext> factory)
        : this(factory, new OperationHoldStore(factory, TimeProvider.System, NullLogger<OperationHoldStore>.Instance))
    {
    }

    private AgentApprovalStores(IDbContextFactory<AppDbContext> factory, OperationHoldStore holds)
        : this(new WorkAuthorizationStore(factory, TimeProvider.System), new MergeAuthorizationStore(factory, holds, TimeProvider.System),
            new OperationApprovalStore(factory, holds, TimeProvider.System), null)
    {
    }

    private AgentApprovalStores(WorkAuthorizationStore work, MergeAuthorizationStore merges, OperationApprovalStore approvals, RemovedContextApprovals? removed)
    {
        (Work, Merges, Approvals) = (work, merges, approvals);
        Removed = removed ?? new RemovedContextApprovals(work, merges, approvals, TimeProvider.System, NullLogger<RemovedContextApprovals>.Instance);
        work.Changed += () => Announced.Add("work");
        merges.Changed += () => Announced.Add("merge");
        approvals.Changed += () => Announced.Add("one-time");
    }

    public static AgentApprovalStores Of(IServiceProvider services) => new(
        services.GetRequiredService<WorkAuthorizationStore>(),
        services.GetRequiredService<MergeAuthorizationStore>(),
        services.GetRequiredService<OperationApprovalStore>(),
        services.GetRequiredService<RemovedContextApprovals>());

    public WorkAuthorizationStore Work { get; }
    public MergeAuthorizationStore Merges { get; }
    public OperationApprovalStore Approvals { get; }
    public RemovedContextApprovals Removed { get; }

    /// <summary>The stores that raised Changed since the last <see cref="AskAsync"/>.</summary>
    public List<string> Announced { get; } = [];

    /// <summary>Asks for one of each in <paramref name="contextId"/> and decides as <see cref="AsAsked"/> says.</summary>
    public async Task<AskedInContext> AskAsync(int workspaceId, int contextId)
    {
        var context = new WorkspaceFeatureContextId(contextId);
        async Task<string> WorkAsync(int grantId) =>
            (await Work.RequestAsync(grantId, workspaceId, context, McpCapabilities.Commit | McpCapabilities.RemotePush, null, null)).Authorization.AuthorizationId;
        async Task<string> MergeAsync() =>
            (await Merges.RequestAsync(1, workspaceId, context, [1], null, new Dictionary<int, MergeMethod>(), 1, false, ["line"], "Merge.")).AuthorizationId;
        async Task<string> ApprovalAsync() =>
            (await Approvals.RequestAsync(1, "pull-request.merge", OperationScope.Context(workspaceId, context), "arguments", "evidence", "Merge.")).ApprovalId;

        var asked = new AskedInContext(await WorkAsync(1), await WorkAsync(2), await MergeAsync(), await MergeAsync(), await MergeAsync(), await ApprovalAsync(), await ApprovalAsync());
        Assert.True(await Work.ApproveAsync(asked.ApprovedWork, WorkAuthorizationStore.DefaultLifetime));
        Assert.True(await Merges.ApproveAsync(asked.ApprovedMerge));
        Assert.True(await Merges.ApproveAsync(asked.RunningMerge));
        Assert.Equal(MergeStartResult.Started, await Merges.TryStartAsync(asked.RunningMerge, 1, workspaceId, contextId));
        Assert.True(await Approvals.ApproveAsync(asked.ApprovedApproval));
        Assert.Equal(AsAsked, await StatesAsync(asked));
        Announced.Clear();
        return asked;
    }

    public async Task<string> StatesAsync(AskedInContext asked)
    {
        async Task<object> WorkAsync(string id) => (await Work.GetAsync(id))!.State;
        async Task<object> MergeAsync(string id) => (await Merges.GetAsync(id))!.State;
        async Task<object> ApprovalAsync(string id) => (await Approvals.GetAsync(id))!.State;
        return $"work {await WorkAsync(asked.PendingWork)}, {await WorkAsync(asked.ApprovedWork)}; "
            + $"merge {await MergeAsync(asked.PendingMerge)}, {await MergeAsync(asked.ApprovedMerge)}, {await MergeAsync(asked.RunningMerge)}; "
            + $"one-time {await ApprovalAsync(asked.PendingApproval)}, {await ApprovalAsync(asked.ApprovedApproval)}";
    }
}
