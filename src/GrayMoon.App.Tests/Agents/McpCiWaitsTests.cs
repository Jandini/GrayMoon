using GrayMoon.App.Services.Mcp;

namespace GrayMoon.App.Tests.Agents;

/// <summary>Since when a commit has no CI run, which outlives the call that read it.</summary>
public sealed class McpCiWaitsTests
{
    private readonly ManualClock _clock = new();

    private DateTimeOffset Read(McpCiWaits waits, int grantId = 1, int contextId = 1, int repositoryId = 1, string commit = "a") =>
        waits.WithoutRunSince(grantId, contextId, repositoryId, commit, _clock.GetUtcNow());

    [Fact]
    public void The_first_time_stays_for_each_client_context_repository_and_commit()
    {
        using var waits = new McpCiWaits(_clock);
        var first = Read(waits);
        _clock.Advance(TimeSpan.FromMinutes(2));
        var later = _clock.GetUtcNow();

        Assert.Equal(first, Read(waits));
        Assert.Equal(later, Read(waits, grantId: 2));
        Assert.Equal(later, Read(waits, contextId: 2));
        Assert.Equal(later, Read(waits, repositoryId: 2));
        Assert.Equal(later, Read(waits, commit: "b"));
    }

    [Fact]
    public void A_run_that_started_is_forgotten()
    {
        using var waits = new McpCiWaits(_clock);
        Read(waits);
        _clock.Advance(TimeSpan.FromMinutes(2));

        waits.RunStarted(1, 1, 1, "a");

        Assert.Equal(_clock.GetUtcNow(), Read(waits));
    }

    [Fact]
    public void A_commit_is_forgotten_thirty_minutes_after_its_last_read_and_not_after_its_first()
    {
        using var waits = new McpCiWaits(_clock);
        var first = Read(waits);
        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(first, Read(waits));
        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(first, Read(waits));

        // The read of another commit drops it too.
        _clock.Advance(McpCiWaits.WithoutRunMemory);
        Read(waits, commit: "b");

        Assert.Equal(_clock.GetUtcNow(), Read(waits));
    }
}
