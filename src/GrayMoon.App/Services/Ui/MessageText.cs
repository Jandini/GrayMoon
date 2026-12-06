namespace GrayMoon.App.Services.Ui;

/// <summary>How serious a message is. It decides the colour of a callout, page strip, corner card or toast.</summary>
public enum MessageSeverity
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>Turns message text into what a message shows: a bold summary and a gray detail.</summary>
public static class MessageText
{
    /// <summary>
    /// Splits a message into its summary (the first line, or else the first sentence) and the rest. Every message
    /// starts with what happened, so that part is the bold summary and the reason or the list is the detail. A
    /// message of one sentence is all summary. A sentence ends at ". ", "! " or "? " followed by a capital letter or
    /// a digit, so "e.g. the" and "1.2. " do not split.
    /// </summary>
    public static (string Summary, string? Detail) Split(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return (string.Empty, null);

        var trimmed = text.Trim();
        var newline = trimmed.IndexOf('\n');
        if (newline > 0)
        {
            var first = trimmed[..newline].TrimEnd('\r', ' ');
            var rest = trimmed[(newline + 1)..].Trim();
            return (first, rest.Length > 0 ? rest : null);
        }

        for (var i = 0; i < trimmed.Length - 2; i++)
        {
            if (trimmed[i] is not ('.' or '!' or '?') || trimmed[i + 1] != ' ')
                continue;

            var next = trimmed[i + 2];
            if (!char.IsUpper(next) && !char.IsDigit(next))
                continue;

            return (trimmed[..(i + 1)], trimmed[(i + 2)..].Trim());
        }

        return (trimmed, null);
    }

    /// <summary>
    /// The ways the App and the Worker say that the Worker cannot run commands. A message that says this is never
    /// shown as a callout, toast or corner result: the Worker card in the corner says it (WorkerNoticeService).
    /// </summary>
    private static readonly string[] WorkerUnavailablePhrases =
    [
        "worker not connected",
        "worker is not connected",
        "worker is offline",
        "worker is not running",
        "is the worker running",
        "make sure the worker is running",
    ];

    /// <summary>True when the message says the Worker is not connected (or not running).</summary>
    public static bool IsWorkerUnavailable(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && WorkerUnavailablePhrases.Any(phrase => text.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    /// <summary>The callout classes of a severity, written in full so a search finds every use.</summary>
    public static string CalloutClass(MessageSeverity severity) => severity switch
    {
        MessageSeverity.Error => "gm-callout gm-callout--error",
        MessageSeverity.Warning => "gm-callout gm-callout--warning",
        MessageSeverity.Success => "gm-callout gm-callout--success",
        _ => "gm-callout gm-callout--info"
    };
}
