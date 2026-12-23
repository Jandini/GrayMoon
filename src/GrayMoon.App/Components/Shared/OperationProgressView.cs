using System.Text;

namespace GrayMoon.App.Components.Shared;

/// <summary>
/// One labeled value of a progress report, such as <c>Level</c> "5 of 7" or <c>CI</c> "3 passed". The label is
/// styled apart from its value and never joined to it with a colon. <see cref="Alert"/> is a part of the value shown in
/// the error color (", 1 failed"); <see cref="Tooltip"/> carries details that must not grow the surface, such as one
/// line per repository.
/// </summary>
public sealed record ProgressField(string Label, string Value, string? Alert = null, string? Tooltip = null);

/// <summary>
/// Turns an <see cref="OperationProgress"/> into what the Agents tile, the navigation tooltip and the loading overlay
/// show: the tile's labeled fields (<see cref="Fields"/>), the one-line text (<see cref="OneLine"/>), the per-repository
/// details (<see cref="RepositoryLines"/>) and the overlay's text (<see cref="OverlayMessage"/>). Times are drawn from the report's timestamps and <c>now</c>, so a caller re-renders
/// on a clock instead of waiting for a new report.
/// </summary>
public static class OperationProgressView
{
    public const string LevelLabel = "Level";
    public const string WaveLabel = "Wave";
    public const string TimeLeftLabel = "Left";
    public const string ChecksLabel = "CI";

    /// <summary>
    /// The labeled fields in display order: stage, time left, CI results. What a wait still waits for is in the message
    /// (<see cref="Message"/>); CI is there only once a repository has a result. How long the operation runs is beside its start time, so the row fits the tile.
    /// </summary>
    public static IReadOnlyList<ProgressField> Fields(OperationProgress? progress, DateTimeOffset now)
    {
        if (progress is null)
            return [];

        var fields = new List<ProgressField>();
        if (progress.Stage is { } stage)
            fields.Add(StageField(stage));

        if (progress.Wait is { } wait)
        {
            if (wait.Deadline is { } deadline)
                fields.Add(new ProgressField(TimeLeftLabel, Duration(deadline - now)));
            if (ChecksField(progress, wait) is { } checks)
                fields.Add(checks);
        }

        return fields;
    }

    /// <summary>
    /// The report as the loading overlay's text, in the overlay's own layout: the message line (a package wait says
    /// "Waiting for 3 packages..." or "Found 1 of 3 packages", a CI wait "Waiting for CI in 2 repositories"), then the time left as mm:ss while the wait has a
    /// deadline, then "Level n". The labeled fields of <see cref="Fields"/> are for the Agents tile, not the overlay.
    /// </summary>
    public static string OverlayMessage(OperationProgress progress, DateTimeOffset now)
    {
        var lines = new List<string> { Message(progress) };
        if (progress.Wait?.Deadline is { } deadline)
        {
            var left = deadline - now;
            var totalSeconds = left < TimeSpan.Zero ? 0 : (long)left.TotalSeconds;
            lines.Add($"{totalSeconds / 60:D2}:{totalSeconds % 60:D2}");
        }

        if (progress.Stage is { Kind: OperationStageKind.Level } stage)
            lines.Add($"{LevelLabel} {stage.Number}");
        return string.Join('\n', lines);
    }

    /// <summary>
    /// The message line of every reader: a package wait says how many packages it waits for or found, a CI wait in how
    /// many repositories CI has not finished. The CI count goes down, so it never reads as finished work.
    /// </summary>
    public static string Message(OperationProgress progress)
    {
        if (progress.Wait is { Reason: OperationWaitReason.Packages, Needed: { } needed } wait && needed > 0)
        {
            var noun = needed == 1 ? "package" : "packages";
            var found = wait.Found ?? 0;
            return found == 0 ? $"Waiting for {needed} {noun}..." : $"Found {found} of {needed} {noun}";
        }

        if (progress.Wait is { Reason: OperationWaitReason.Checks, Needed: { } all } checks && all - (checks.Found ?? 0) is > 0 and var remaining)
            return $"{progress.Message.Trim()} in {remaining} {(remaining == 1 ? "repository" : "repositories")}";

        return progress.Message.Trim();
    }

    /// <summary>True when the report has a wait, so its clocks move and the reader re-renders every second.</summary>
    public static bool HasClock(OperationProgress? progress) => progress?.Wait is not null;

    /// <summary>
    /// The report as one line for a tooltip that cannot re-render: the message, then the stage and the CI results. The
    /// clocks are left out, because a tooltip would show them stale.
    /// </summary>
    public static string OneLine(OperationProgress progress)
    {
        var parts = new List<string>();
        var message = Message(progress);
        if (message.Length > 0)
            parts.Add(string.Join(' ', message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        if (progress.Stage is { } stage)
            parts.Add(Text(StageField(stage)));
        if (progress.Wait is { } wait && ChecksField(progress, wait) is { } checks)
            parts.Add(Text(checks));
        return string.Join(" | ", parts);
    }

    /// <summary>One line per repository row: name, pull request, phase, check counts and the full SHA. Empty without rows.</summary>
    public static IReadOnlyList<string> RepositoryLines(OperationProgress? progress)
    {
        if (progress?.Repositories is not { Count: > 0 } rows)
            return [];

        return rows.Select(row =>
        {
            var line = new StringBuilder(row.Name);
            if (row.PullRequestNumber is { } pr)
                line.Append(" #").Append(pr);
            line.Append(" - ").Append(PhaseText(row.Phase));
            if (row.Passed + row.Failed + row.Running > 0)
                line.Append(" (").Append(row.Passed).Append(" passed, ").Append(row.Failed).Append(" failed, ").Append(row.Running).Append(" running)");
            if (!string.IsNullOrWhiteSpace(row.Sha))
                line.Append(' ').Append(row.Sha);
            return line.ToString();
        }).ToList();
    }

    /// <summary>A time span as m:ss, or h:mm:ss from one hour; never negative.</summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
            span = TimeSpan.Zero;
        var totalSeconds = (long)span.TotalSeconds;
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds / 60 % 60;
        var seconds = totalSeconds % 60;
        return hours > 0 ? $"{hours}:{minutes:D2}:{seconds:D2}" : $"{minutes}:{seconds:D2}";
    }

    private static ProgressField StageField(OperationStage stage)
        => new(stage.Kind == OperationStageKind.Wave ? WaveLabel : LevelLabel, stage.Of is { } of ? $"{stage.Number} of {of}" : $"{stage.Number}");

    /// <summary>The repositories whose CI passed or failed; null while there is no result, so no zero is shown.</summary>
    private static ProgressField? ChecksField(OperationProgress progress, OperationWait wait)
    {
        if (wait.Reason != OperationWaitReason.Checks || progress.Repositories is not { } rows)
            return null;

        var failed = rows.Count(row => row.ChecksFailed);
        var passed = rows.Count(row => row.ChecksDone && !row.ChecksFailed);
        if (passed + failed == 0)
            return null;

        return new ProgressField(
            ChecksLabel,
            passed > 0 ? $"{passed} passed" : string.Empty,
            failed == 0 ? null : passed > 0 ? $", {failed} failed" : $"{failed} failed",
            string.Join('\n', RepositoryLines(progress)));
    }

    private static string Text(ProgressField field) => $"{field.Label} {field.Value}{field.Alert}";

    private static string PhaseText(OperationRepositoryPhase phase) => phase switch
    {
        OperationRepositoryPhase.Pending => "pending",
        OperationRepositoryPhase.Pushing => "pushing",
        OperationRepositoryPhase.Pushed => "pushed",
        OperationRepositoryPhase.WaitingForChecks => "waiting for CI",
        OperationRepositoryPhase.ChecksPassed => "CI passed",
        OperationRepositoryPhase.ChecksFailed => "CI failed",
        OperationRepositoryPhase.NoChecks => "no CI",
        OperationRepositoryPhase.Merging => "merging",
        OperationRepositoryPhase.Merged => "merged",
        OperationRepositoryPhase.Failed => "failed",
        _ => phase.ToString(),
    };
}
