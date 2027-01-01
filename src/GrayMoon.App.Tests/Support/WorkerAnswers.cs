using System.Text.Json;
using GrayMoon.Abstractions.Worker;

namespace GrayMoon.App.Tests;

/// <summary>
/// The form in which the Worker sends an answer. <c>JobBackgroundService.GetCommandSuccessAndError</c> decides it, and
/// <c>WorkerJsonContextTests</c> of the Worker holds that rule. The scripted bridges of the tests pass every answer
/// through here, so a test cannot give the App an answer that no Worker sends.
/// </summary>
internal static class WorkerAnswers
{
    /// <summary>
    /// A payload that says <c>success: false</c> makes the response failed too, with the text of the payload, and the
    /// payload stays in it. Any other answer is left as it is.
    /// </summary>
    public static WorkerCommandResponse AsSent(WorkerCommandResponse response)
    {
        if (!response.Success || response.Data is null)
            return response;

        var payload = JsonSerializer.SerializeToElement(response.Data, response.Data.GetType());
        if (payload.ValueKind != JsonValueKind.Object || Find(payload, "success") is not { ValueKind: JsonValueKind.False })
            return response;

        var error = Find(payload, "errorMessage") is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
        return new WorkerCommandResponse(false, response.Data, string.IsNullOrWhiteSpace(error) ? "Command failed." : error);
    }

    private static JsonElement? Find(JsonElement payload, string name)
    {
        foreach (var property in payload.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }
}
