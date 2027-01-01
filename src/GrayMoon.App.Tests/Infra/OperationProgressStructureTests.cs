using System.Text.Json;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Infra;

/// <summary>
/// Issues 4 and 5 (2026-12-17 triage): progress is a record, not a string with newlines. The level, the wait (since,
/// deadline, found of needed) and the per-repository CI rows reach every reader whole; the times are timestamps, so a
/// wait does not report again on every clock tick; the readers show each value as its own labeled field.
/// </summary>
public sealed class OperationProgressStructureTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    private static OperationProgress CiReport() => OperationProgress.WaitingForChecks(
        OperationStage.Level(5, 7),
        Since,
        Since.AddMinutes(5).AddSeconds(17),
        [
            OperationRepositoryProgress.Checks("GrayMoon", 12, "89e731a0f046c0ffee89e731a0f046c0ffee1234", passed: 3, failed: 0, running: 0),
            OperationRepositoryProgress.Checks("GrayMoon.Desktop", 7, "0123456789abcdef0123456789abcdef01234567", passed: 1, failed: 1, running: 0),
            OperationRepositoryProgress.Checks("GrayMoon.Release", 3, null, passed: 0, failed: 0, running: 2),
        ]);

    private static WorkspaceOperation NewOperation(TimeProvider clock) =>
        new(new OperationDescriptor("workspace.push", OperationRisk.Remote, Structural: true, "Pushing..."),
            OperationActor.Human, 1, "/workspaces/1", "Pushing...", contextId: null, clock, NullLogger.Instance);

    [Fact]
    public void The_operation_adapter_keeps_the_stage_the_wait_and_the_repositories_in_the_snapshot()
    {
        var operation = NewOperation(new ManualClock());

        operation.ToOperationProgress().Report(CiReport());

        var snapshot = operation.ToSnapshot();
        Assert.Equal("Waiting for CI", snapshot.Progress);
        var detail = Assert.IsType<OperationProgress>(snapshot.ProgressDetail);
        Assert.Equal(OperationStage.Level(5, 7), detail.Stage);
        Assert.Equal(new OperationWait(OperationWaitReason.Checks, Since, Since.AddMinutes(5).AddSeconds(17), 2, 3), detail.Wait);
        Assert.Equal(3, detail.Repositories!.Count);
        Assert.Equal("89e731a0f046c0ffee89e731a0f046c0ffee1234", detail.Repositories[0].Sha);
    }

    [Fact]
    public void The_job_handle_adapter_keeps_the_record_for_a_circuit_job_and_for_a_bound_operation()
    {
        var job = new BackgroundJobHandle("/workspaces/1", "Starting...");
        job.ToOperationProgress().Report(CiReport());
        Assert.Equal("Waiting for CI", job.DisplayMessage);
        Assert.Equal(OperationStage.Level(5, 7), job.Progress!.Stage);

        var operation = NewOperation(new ManualClock());
        var bound = new BackgroundJobHandle("/workspaces/1", operation);
        bound.ToOperationProgress().Report(CiReport());
        Assert.Equal(3, operation.Progress!.Repositories!.Count);
        Assert.Same(operation.Progress, bound.Progress);
    }

    [Fact]
    public async Task The_MCP_context_adapter_keeps_the_record_on_the_coordinator_snapshot()
    {
        var clock = new ManualClock();
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance, clock);
        var coordinator = new OperationCoordinator(runner, clock, NullLogger<OperationCoordinator>.Instance);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = coordinator.TryAdmit(
            new OperationRequest(new OperationDescriptor("workspace.push", OperationRisk.Remote, Structural: true, "Pushing..."), OperationScope.Structural(1), OperationActor.Human),
            async (op, _) =>
            {
                op.ToOperationProgress().Report(CiReport());
                reported.SetResult();
                await release.Task;
                return OperationOutcomeReport.Succeeded();
            }).Id!.Value;
        await reported.Task;

        Assert.Equal(OperationStage.Level(5, 7), coordinator.Get(id)!.ProgressDetail!.Stage);
        release.SetResult();
    }

    [Fact]
    public void The_two_lane_progress_forwards_the_whole_record()
    {
        var published = new List<OperationProgress>();
        var lanes = new TwoLaneProgress(published.Add);

        lanes.PushLane.Report(CiReport());
        lanes.UpdateLane.Report(new OperationProgress("Updating...") { Stage = OperationStage.Level(6, 7) });
        lanes.EndUpdate();

        Assert.Equal(OperationStage.Level(5, 7), published[0].Stage);
        Assert.Equal(3, published[0].Repositories!.Count);
        Assert.Equal(OperationStage.Level(6, 7), published[1].Stage);
        Assert.Equal(OperationWaitReason.Checks, published[2].Wait!.Reason);
    }

    [Fact]
    public void A_package_wait_does_not_raise_the_sequence_on_every_clock_tick()
    {
        var clock = new ManualClock(Since);
        var operation = NewOperation(clock);
        var wait = new PackageWaitProgress(operation.ToOperationProgress().WithStage(OperationStage.Level(2, 3)), needed: 3, since: Since);
        var deadline = Since.AddMinutes(30);
        var before = operation.Sequence;

        // One tick per second for five minutes, with nothing found: the old loop reported a new countdown each time.
        for (var tick = 0; tick < 300; tick++)
        {
            wait.Report(found: 0, deadline);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(before + 1, operation.Sequence);

        // A package found (and the deadline it extends) is a real change.
        wait.Report(found: 1, deadline.AddMinutes(10));
        Assert.Equal(before + 2, operation.Sequence);
        var progress = operation.Progress!;
        Assert.Equal(PackageWaitProgress.Message, progress.Message);
        Assert.Equal(OperationStage.Level(2, 3), progress.Stage);
        Assert.Equal(new OperationWait(OperationWaitReason.Packages, Since, deadline.AddMinutes(10), 1, 3), progress.Wait);
    }

    [Fact]
    public void A_repeated_report_does_not_move_the_sequence_but_a_changed_row_does()
    {
        var operation = NewOperation(new ManualClock());
        var checks = new ChecksWaitProgress(operation.ToOperationProgress(), OperationStage.Level(5, 7), Since);
        checks.Seed([("GrayMoon", 12, "aaa"), ("GrayMoon.Desktop", 7, "bbb")]);
        var seeded = operation.Sequence;

        checks.Update("GrayMoon", 12, "aaa", passed: 0, failed: 0, running: 1);
        var running = operation.Sequence;
        checks.Update("GrayMoon", 12, "aaa", passed: 0, failed: 0, running: 1);
        Assert.Equal(running, operation.Sequence);
        Assert.True(running > seeded);

        checks.Update("GrayMoon", 12, "aaa", passed: 2, failed: 0, running: 0);
        var progress = operation.Progress!;
        Assert.Equal(2, progress.Repositories!.Count);
        Assert.Equal(OperationRepositoryPhase.ChecksPassed, progress.Repositories[0].Phase);
        Assert.Equal(OperationRepositoryPhase.WaitingForChecks, progress.Repositories[1].Phase);
        Assert.Equal(1, progress.Wait!.Found);
        Assert.Equal(2, progress.Wait.Needed);
    }

    [Fact]
    public void The_fields_show_level_time_left_and_CI_apart_from_the_message()
    {
        var fields = OperationProgressView.Fields(CiReport(), Since.AddSeconds(65));

        Assert.Equal(
            [
                new ProgressField("Level", "5 of 7"),
                new ProgressField("Left", "4:12"),
            ],
            fields.Take(2));
        var ci = fields[2];
        Assert.Equal("CI", ci.Label);
        Assert.Equal("1 passed", ci.Value);
        Assert.Equal(", 1 failed", ci.Alert);
        Assert.All(fields, field => Assert.DoesNotContain(":", field.Label));
        Assert.DoesNotContain(fields, field => field.Value.Contains("Waiting for CI", StringComparison.Ordinal));
    }

    [Fact]
    public void The_tile_keeps_repositories_and_SHAs_out_of_its_fields_and_puts_them_in_the_tooltip()
    {
        var report = CiReport();
        var fields = OperationProgressView.Fields(report, Since);

        Assert.DoesNotContain(fields, field => field.Value.Contains("GrayMoon", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, field => field.Value.Contains("89e731a0f046", StringComparison.Ordinal));
        Assert.Equal(3, fields.Count);

        var snapshot = NewOperationWith(report).ToSnapshot();
        var tooltip = AiOperations.TileTooltip(snapshot, snapshot.ProgressDetail, cancelling: false);
        Assert.Equal(
            "Waiting for CI in 1 repository\n"
            + "GrayMoon #12 - CI passed (3 passed, 0 failed, 0 running) 89e731a0f046c0ffee89e731a0f046c0ffee1234\n"
            + "GrayMoon.Desktop #7 - CI failed (1 passed, 1 failed, 0 running) 0123456789abcdef0123456789abcdef01234567\n"
            + "GrayMoon.Release #3 - waiting for CI (0 passed, 0 failed, 2 running)",
            tooltip);
    }

    [Fact]
    public void The_loading_overlay_keeps_its_own_layout_without_the_tiles_labeled_fields()
    {
        var level = OperationStage.Level(5, 7);
        var deadline = Since.AddMinutes(5);

        var none = new OperationProgress("Waiting for packages")
        {
            Stage = level,
            Wait = new OperationWait(OperationWaitReason.Packages, Since, deadline, 0, 3),
        };
        Assert.Equal("Waiting for 3 packages...\n03:55\nLevel 5", OperationProgressView.OverlayMessage(none, Since.AddSeconds(65)));

        var some = none with { Wait = none.Wait! with { Found = 1 } };
        Assert.Equal("Found 1 of 3 packages\n00:00\nLevel 5", OperationProgressView.OverlayMessage(some, deadline.AddSeconds(3)));

        var pushing = new OperationProgress("Pushing 2 repositories...") { Stage = level };
        Assert.Equal("Pushing 2 repositories...\nLevel 5", OperationProgressView.OverlayMessage(pushing, Since));

        var overlay = OperationProgressView.OverlayMessage(CiReport(), Since.AddSeconds(65));
        Assert.Equal("Waiting for CI in 1 repository\n04:12\nLevel 5", overlay);
        Assert.DoesNotContain("Waited", overlay, StringComparison.Ordinal);
        Assert.DoesNotContain("Time left", overlay, StringComparison.Ordinal);
    }

    /// <summary>
    /// Regression (session report 2026-12-18, section 6): Level, Waited, Time left and Packages did not fit the tile, so
    /// "Packages 0 of 8 found" was cut off. The count is the message line, as on the loading overlay.
    /// </summary>
    [Fact]
    public void A_package_wait_says_its_count_in_the_message_and_keeps_two_fields()
    {
        var wait = new OperationProgress("Waiting for packages")
        {
            Stage = OperationStage.Level(5, 7),
            Wait = new OperationWait(OperationWaitReason.Packages, Since, Since.AddMinutes(5), 0, 8),
        };

        Assert.Equal([new ProgressField("Level", "5 of 7"), new ProgressField("Left", "3:55")], OperationProgressView.Fields(wait, Since.AddSeconds(65)));
        Assert.Equal("Waiting for 8 packages...", OperationProgressView.Message(wait));
        Assert.Equal("Found 3 of 8 packages", OperationProgressView.Message(wait with { Wait = wait.Wait! with { Found = 3 } }));
        Assert.Equal("Waiting for CI in 1 repository", OperationProgressView.Message(CiReport()));
        Assert.Equal("Found 3 of 8 packages | Level 5 of 7", OperationProgressView.OneLine(wait with { Wait = wait.Wait! with { Found = 3 } }));
    }

    /// <summary>
    /// Regression (2026-12-23): the tile said "CI 0 of 1 done", which reads as if one were done. The message says in how
    /// many repositories CI is still awaited, and the CI field is there only once a repository has a result.
    /// </summary>
    [Theory]
    [InlineData(1, 0, 0, "Waiting for CI in 1 repository", null, null)]
    [InlineData(3, 0, 0, "Waiting for CI in 3 repositories", null, null)]
    [InlineData(2, 1, 0, "Waiting for CI in 2 repositories", "1 passed", null)]
    [InlineData(1, 1, 1, "Waiting for CI in 1 repository", "1 passed", ", 1 failed")]
    [InlineData(2, 0, 1, "Waiting for CI in 2 repositories", "", "1 failed")]
    [InlineData(0, 2, 0, "Waiting for CI", "2 passed", null)]
    public void A_CI_wait_says_what_is_left_and_shows_only_results(int waiting, int passed, int failed, string message, string? value, string? alert)
    {
        var rows = Enumerable.Range(0, waiting).Select(i => OperationRepositoryProgress.Checks($"W{i}", null, null, 0, 0, 1))
            .Concat(Enumerable.Range(0, passed).Select(i => OperationRepositoryProgress.Checks($"P{i}", null, null, 1, 0, 0)))
            .Concat(Enumerable.Range(0, failed).Select(i => OperationRepositoryProgress.Checks($"F{i}", null, null, 0, 1, 0)))
            .Append(new OperationRepositoryProgress("NoCi", OperationRepositoryPhase.NoChecks))
            .ToList();
        var report = OperationProgress.WaitingForChecks(null, Since, null, rows);

        Assert.Equal(message, OperationProgressView.Message(report));
        var ci = OperationProgressView.Fields(report, Since).SingleOrDefault(field => field.Label == "CI");
        Assert.Equal(value, ci?.Value);
        Assert.Equal(alert, ci?.Alert);
    }

    [Fact]
    public void The_navigation_tooltip_is_one_line()
    {
        Assert.Equal("Waiting for CI in 1 repository | Level 5 of 7 | CI 1 passed, 1 failed", OperationProgressView.OneLine(CiReport()));
        Assert.Equal("Waiting for packages... 04:32 Level 5", OperationProgressView.OneLine(new OperationProgress("Waiting for packages...\n04:32\nLevel 5")));
    }

    [Fact]
    public void The_MCP_receipt_carries_a_progress_object_with_stage_wait_and_repositories()
    {
        var receipt = McpReceipt.From(NewOperationWith(CiReport()).ToSnapshot());

        using var json = JsonDocument.Parse(McpResult.Serialize(receipt));
        var progress = json.RootElement.GetProperty("progress");
        Assert.Equal("Waiting for CI", progress.GetProperty("message").GetString());
        var stage = progress.GetProperty("stage");
        Assert.Equal("level", stage.GetProperty("kind").GetString());
        Assert.Equal(5, stage.GetProperty("number").GetInt32());
        Assert.Equal(7, stage.GetProperty("of").GetInt32());
        var wait = progress.GetProperty("wait");
        Assert.Equal("checks", wait.GetProperty("reason").GetString());
        Assert.Equal(Since, wait.GetProperty("since").GetDateTimeOffset());
        Assert.True(wait.TryGetProperty("deadline", out _));
        var repositories = progress.GetProperty("repositories");
        Assert.Equal(3, repositories.GetArrayLength());
        Assert.Equal(1, repositories[1].GetProperty("failed").GetInt32());
        Assert.Equal("checksFailed", repositories[1].GetProperty("phase").GetString());
    }

    [Fact]
    public void A_plain_message_keeps_the_receipt_progress_as_one_short_line()
    {
        var operation = NewOperation(new ManualClock());
        operation.ReportProgress("Pushing 2 repositories...\nLevel 3");

        var receipt = McpReceipt.From(operation.ToSnapshot());

        Assert.Equal("Pushing 2 repositories... Level 3", receipt.Progress!.Message);
        Assert.Null(receipt.Progress.Stage);
    }

    private static WorkspaceOperation NewOperationWith(OperationProgress report)
    {
        var operation = NewOperation(new ManualClock());
        operation.ReportProgress(report);
        return operation;
    }
}
