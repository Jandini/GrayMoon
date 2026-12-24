using System.Reflection;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Operations;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Approving, denying and releasing a hold exist only in the GrayMoon UI (design, security rules): no MCP tool, REST
/// endpoint or service may call them. The scan fails on any caller outside <c>GrayMoon.App.Components</c>.
/// </summary>
public sealed class HumanOnlyDecisionConventionTests
{
    private static readonly MethodBase[] HumanOnly =
    [
        typeof(OperationApprovalStore).GetMethod(nameof(OperationApprovalStore.ApproveAsync))!,
        typeof(OperationApprovalStore).GetMethod(nameof(OperationApprovalStore.DenyAsync))!,
        typeof(OperationHoldStore).GetMethod(nameof(OperationHoldStore.ReleaseAsync))!,
        typeof(MergeAuthorizationStore).GetMethod(nameof(MergeAuthorizationStore.ApproveAsync))!,
        typeof(MergeAuthorizationStore).GetMethod(nameof(MergeAuthorizationStore.DenyAsync))!,
        typeof(MergeAuthorizationStore).GetMethod(nameof(MergeAuthorizationStore.RevokeAsync))!,
        typeof(WorkAuthorizationStore).GetMethod(nameof(WorkAuthorizationStore.ApproveAsync))!,
        typeof(WorkAuthorizationStore).GetMethod(nameof(WorkAuthorizationStore.DenyAsync))!,
        typeof(WorkAuthorizationStore).GetMethod(nameof(WorkAuthorizationStore.RevokeAsync))!,
        // Marking an operation reviewed after a restart (the Agents page).
        typeof(OperationJournal).GetMethod(nameof(OperationJournal.ResolveRecoveryAsync))!,
        // Grant management (design: only in the Blazor UI).
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.CreateAsync))!,
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.RevokeAsync))!,
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.SetCapabilitiesAsync))!,
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.SetCeilingAsync))!,
    ];

    /// <summary>The revocation that goes with a person's cancel: no UI code calls it, and nothing but the cancel may.</summary>
    private static readonly MethodBase RevokeForHumanCancel =
        typeof(WorkAuthorizationStore).GetMethod(nameof(WorkAuthorizationStore.RevokeForHumanCancel), BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public void Only_GrayMoon_UI_components_approve_deny_or_release_a_hold()
    {
        var callers = FindCallers(typeof(Workspace).Assembly, HumanOnly)
            .Where(c => !c.StartsWith("GrayMoon.App.Components.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(callers.Count == 0,
            "Only the GrayMoon UI may approve, deny or release a hold. Callers outside GrayMoon.App.Components:"
            + Environment.NewLine + string.Join(Environment.NewLine, callers));
    }

    [Fact]
    public void Only_the_operation_coordinator_ends_a_work_authorization_because_a_person_cancelled()
    {
        Assert.Equal([typeof(GrayMoon.App.Services.Jobs.OperationCoordinator).FullName!], FindCallers(typeof(Workspace).Assembly, [RevokeForHumanCancel]));
    }

    /// <summary>
    /// These block their thread until a person's hold is stored. A page calls <c>RequestCancelAsync</c> or
    /// <c>PlaceAsync</c>: on a circuit the wait can be for a transaction of that circuit (<c>HoldOnThePageThreadTests</c>).
    /// </summary>
    [Fact]
    public void No_page_code_calls_the_blocking_form_of_a_cancel_or_a_hold()
    {
        MethodBase[] blocking =
        [
            typeof(GrayMoon.App.Services.Jobs.OperationCoordinator).GetMethod(nameof(GrayMoon.App.Services.Jobs.OperationCoordinator.RequestCancel))!,
            typeof(GrayMoon.Application.Operations.IOperationCoordinator).GetMethod(nameof(GrayMoon.Application.Operations.IOperationCoordinator.RequestCancel))!,
            typeof(OperationHoldStore).GetMethod(nameof(OperationHoldStore.Place))!,
        ];

        string[] expected =
        [
            typeof(GrayMoon.App.Services.Jobs.OperationCoordinator).FullName!,
            typeof(GrayMoon.App.Services.Mcp.Tools.OperationTool).FullName!,
            typeof(OperationHoldStore).FullName!,
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), FindCallers(typeof(Workspace).Assembly, blocking).Order(StringComparer.Ordinal));
    }

    /// <summary>What ends with a deleted Feature or Workspace ends in one place, for all three stores and every deletion.</summary>
    [Theory]
    [InlineData(typeof(WorkAuthorizationStore), nameof(WorkAuthorizationStore.CloseRowsOfRemovedAsync))]
    [InlineData(typeof(MergeAuthorizationStore), nameof(MergeAuthorizationStore.CloseRowsOfRemovedAsync))]
    [InlineData(typeof(OperationApprovalStore), nameof(OperationApprovalStore.ExpireRowsOfRemovedAsync))]
    public void Only_the_deletion_of_a_Feature_or_Workspace_ends_rows_without_a_decision(Type store, string method)
    {
        var ends = store.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal([typeof(RemovedContextApprovals).FullName!], FindCallers(typeof(Workspace).Assembly, [ends]));
    }

    [Fact]
    public void Scan_finds_a_call_in_plain_code()
    {
        Assert.Contains(typeof(SampleApprover).FullName!, FindCallers(typeof(HumanOnlyDecisionConventionTests).Assembly, HumanOnly));
    }

    private static HashSet<string> FindCallers(Assembly assembly, MethodBase[] methods)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (method, callee) in IlCallScanner.Calls(assembly))
        {
            if (!methods.Any(h => h.Module == callee.Module && h.MetadataToken == callee.MetadataToken))
                continue;

            var owner = method.DeclaringType!;
            while (owner.DeclaringType != null)
                owner = owner.DeclaringType;
            result.Add(owner.FullName!);
        }

        return result;
    }
}

/// <summary>Synthetic code the scan must report.</summary>
internal static class SampleApprover
{
    public static Task<bool> Approve(OperationApprovalStore store) => store.ApproveAsync("x");
}
