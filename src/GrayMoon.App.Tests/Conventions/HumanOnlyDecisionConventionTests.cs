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
        typeof(IntegrationAuthorizationStore).GetMethod(nameof(IntegrationAuthorizationStore.ApproveAsync))!,
        typeof(IntegrationAuthorizationStore).GetMethod(nameof(IntegrationAuthorizationStore.DenyAsync))!,
        typeof(IntegrationAuthorizationStore).GetMethod(nameof(IntegrationAuthorizationStore.RevokeAsync))!,
        // Marking an operation reviewed after a restart (the AI Operations page).
        typeof(OperationJournal).GetMethod(nameof(OperationJournal.ResolveRecoveryAsync))!,
        // Grant management (design: only in the Blazor UI).
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.CreateAsync))!,
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.RevokeAsync))!,
        typeof(GrayMoon.App.Services.Mcp.McpGrantStore).GetMethod(nameof(GrayMoon.App.Services.Mcp.McpGrantStore.SetCapabilitiesAsync))!,
    ];

    [Fact]
    public void Only_GrayMoon_UI_components_approve_deny_or_release_a_hold()
    {
        var callers = FindCallers(typeof(Workspace).Assembly)
            .Where(c => !c.StartsWith("GrayMoon.App.Components.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(callers.Count == 0,
            "Only the GrayMoon UI may approve, deny or release a hold. Callers outside GrayMoon.App.Components:"
            + Environment.NewLine + string.Join(Environment.NewLine, callers));
    }

    [Fact]
    public void Scan_finds_a_call_in_plain_code()
    {
        Assert.Contains(typeof(SampleApprover).FullName!, FindCallers(typeof(HumanOnlyDecisionConventionTests).Assembly));
    }

    private static HashSet<string> FindCallers(Assembly assembly)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (method, callee) in IlCallScanner.Calls(assembly))
        {
            if (!HumanOnly.Any(h => h.Module == callee.Module && h.MetadataToken == callee.MetadataToken))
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
