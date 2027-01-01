using System.Runtime.CompilerServices;
using GrayMoon.App.Services.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

/// <summary>The coordinator over a test's own runner; one per runner, like the singleton pair in the App.</summary>
internal static class TestCoordinator
{
    private static readonly ConditionalWeakTable<WorkspaceOperationRunner, OperationCoordinator> Coordinators = new();

    public static OperationCoordinator Over(WorkspaceOperationRunner runner, TimeProvider? time = null) =>
        Coordinators.GetValue(runner, r => new OperationCoordinator(r, time ?? TimeProvider.System, NullLogger<OperationCoordinator>.Instance));
}

/// <summary>A standalone operation of an untyped structural intent by a human, for tests of the operation alone.</summary>
internal static class TestOperations
{
    public static WorkspaceOperation Create(int workspaceId, string operationKind, string overlayKey, string displayMessage) =>
        new(
            new GrayMoon.Application.Operations.OperationDescriptor(operationKind, GrayMoon.Application.Operations.OperationRisk.Local, Structural: true, displayMessage),
            GrayMoon.Application.Operations.OperationActor.Human,
            workspaceId,
            overlayKey,
            displayMessage,
            contextId: null,
            TimeProvider.System,
            NullLogger.Instance);
}
