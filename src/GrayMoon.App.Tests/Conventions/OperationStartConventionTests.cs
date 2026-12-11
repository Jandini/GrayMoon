using System.Reflection;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// Only the operation coordinator starts work on the Workspace lock (coordinator contract, step B). Everything else
/// starts through <c>IOperationCoordinator</c>, <c>OperationCoordinator.TryAdmit</c>, <c>IBackgroundJobService</c> or
/// the facade port <c>IWorkspaceOperationLock</c> (implemented by the coordinator, which applies the join rule).
/// Reading the lock (<c>IsBusy</c>, <c>GetRunning</c>, <c>ListActive</c>) stays open to anyone.
/// </summary>
public sealed class OperationStartConventionTests
{
    private static readonly MethodBase[] StartMethods = typeof(WorkspaceOperationRunner)
        .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
        .Where(m => m.Name.StartsWith("TryStart", StringComparison.Ordinal))
        .ToArray<MethodBase>();

    private static readonly HashSet<string> AllowedStarters = new(StringComparer.Ordinal)
    {
        typeof(OperationCoordinator).FullName!,
        typeof(WorkspaceOperationRunner).FullName!,
    };

    [Fact]
    public void Only_the_coordinator_starts_work_on_the_workspace_lock()
    {
        Assert.NotEmpty(StartMethods);
        var starters = FindStarters(typeof(Workspace).Assembly);

        Assert.Contains(typeof(OperationCoordinator).FullName!, starters);
        var others = starters.Where(s => !AllowedStarters.Contains(s)).Order(StringComparer.Ordinal).ToList();
        Assert.True(others.Count == 0,
            "These types start work on WorkspaceOperationRunner themselves. Start through IOperationCoordinator, "
            + "IBackgroundJobService or IWorkspaceOperationLock instead:" + Environment.NewLine + string.Join(Environment.NewLine, others));
    }

    [Fact]
    public void Scan_finds_a_start_in_plain_code()
    {
        Assert.Contains(typeof(SampleRunnerStarter).FullName!, FindStarters(typeof(OperationStartConventionTests).Assembly));
    }

    private static HashSet<string> FindStarters(Assembly assembly)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (method, callee) in IlCallScanner.Calls(assembly))
        {
            if (!StartMethods.Any(s => s.Module == callee.Module && s.MetadataToken == callee.MetadataToken))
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
internal static class SampleRunnerStarter
{
    public static bool Start(WorkspaceOperationRunner runner) =>
        runner.TryStart(1, "x", "/workspaces/1", "x", (_, _) => Task.CompletedTask, out _);
}
