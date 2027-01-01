using GrayMoon.App.Services.Features;
using GrayMoon.Application;

namespace GrayMoon.App.Tests;

/// <summary>The pull of the main checkouts before a Feature is removed, with an answer the test gives.</summary>
internal sealed class FakeMainCheckoutsPull : IMainCheckoutsPull
{
    public int Calls { get; private set; }
    public PullBehindResult Answer { get; set; } = PullBehindResult.Nothing;

    public Task<PullBehindResult> RunAsync(int workspaceId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Answer);
    }
}
