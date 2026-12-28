using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;

namespace GrayMoon.App.Services.Worker;

/// <summary>
/// A merge that a cancelled or timed-out command left open in a checkout because undoing it failed. The caller stopped
/// waiting when it cancelled, so the Worker's answer arrives when nobody waits for it, and it is the only report of that
/// merge. Every open tab shows it as a card that stays until it is closed.
/// </summary>
public sealed class LateMergeFailures(ILogger<LateMergeFailures> logger)
{
    public event Action<CornerResult>? Reported;

    /// <summary>Looks at an answer no caller waited for. Every other answer is dropped, as before.</summary>
    public void Look(string requestId, WorkerCommandResponse response)
    {
        if (response.Data is not JsonElement { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("mergeAbortFailed", out var failed)
            || failed.ValueKind != JsonValueKind.True)
        {
            return;
        }

        var folder = data.TryGetProperty("mergeLeftOpenIn", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        logger.LogError("Worker request {RequestId} was given up and left a merge open in {Folder}: {Error}", requestId, folder, response.Error);
        var card = new CornerResult(
            $"merge-left-open-{folder ?? requestId}",
            MessageSeverity.Error,
            "A merge is still open",
            response.Error,
            folder is null ? [] : [new CornerLine(folder)],
            DateTime.UtcNow);
        Listeners.Tell(Reported, listener => listener(card), logger);
    }
}
