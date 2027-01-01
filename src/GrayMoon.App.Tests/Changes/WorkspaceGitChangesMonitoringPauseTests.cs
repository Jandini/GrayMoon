using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The pause of a context: counted, announced to the pages, and answered by one audit when the last one ends.</summary>
public sealed class WorkspaceGitChangesMonitoringPauseTests
{
    [Fact]
    public void The_last_pause_that_ends_asks_for_one_audit_of_its_context()
    {
        var audits = new RecordingAuditScheduler();
        var pause = TestMonitoringPause.Create(audits);

        var first = pause.Pause(1, 11);
        var second = pause.Pause(1, 11);
        var other = pause.Pause(2, 21);
        first.Dispose();
        first.Dispose();
        Assert.True(pause.IsPaused(11));
        Assert.Empty(audits.Requests);

        second.Dispose();
        Assert.False(pause.IsPaused(11));
        Assert.Equal([(1, 11, GitChangesAuditReason.PauseEnded)], audits.Requests);

        other.Dispose();
        Assert.Equal((2, 21, GitChangesAuditReason.PauseEnded), audits.Requests[^1]);
        Assert.Equal(2, audits.Requests.Count);
    }

    /// <summary>The audit must not find the pause it answers.</summary>
    [Fact]
    public void The_context_is_no_longer_paused_when_the_audit_is_asked_for()
    {
        var pausedAtRequest = new List<bool>();
        WorkspaceGitChangesMonitoringPause? pause = null;
        pause = TestMonitoringPause.Create(new CallbackScheduler(contextId => pausedAtRequest.Add(pause!.IsPaused(contextId))));

        pause.Pause(1, 11).Dispose();

        Assert.Equal([false], pausedAtRequest);
    }

    /// <summary>An operation that still runs when the App stops ends its pause after the services are gone.</summary>
    [Fact]
    public async Task A_pause_that_ends_after_the_App_stopped_does_not_fail_the_operation_that_held_it()
    {
        var file = await DatabaseFile.CreateAsync();
        var lease = file.Services.GetRequiredService<IWorkspaceGitChangesMonitoringPause>().Pause(1, 11);
        await file.Services.GetRequiredService<GitChangesAuditScheduler>().StopAsync(CancellationToken.None);
        await file.DisposeAsync();

        lease.Dispose();
    }

    [Fact]
    public void Pages_hear_when_a_context_becomes_paused_and_when_it_is_no_longer_paused()
    {
        var pause = TestMonitoringPause.Create();
        var heard = new List<(int ContextId, bool Paused)>();
        // A page that fails must not keep the others from hearing it, nor the audit from being asked for.
        pause.Changed += _ => throw new InvalidOperationException("page gone");
        pause.Changed += contextId => heard.Add((contextId, pause.IsPaused(contextId)));

        using (pause.Pause(1, 11))
        using (pause.Pause(1, 11))
        {
        }

        Assert.Equal([(11, true), (11, false)], heard);
    }

    private sealed class CallbackScheduler(Action<int> onRequest) : IGitChangesAuditScheduler
    {
        public void Request(int workspaceId, WorkspaceFeatureContextId contextId, GitChangesAuditReason reason) => onRequest(contextId.Value);
    }
}
