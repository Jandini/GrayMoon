namespace GrayMoon.App.Services.Ui;

/// <summary>
/// An operation result in the bottom-right corner (for example "Push stopped" with the failed repositories). It
/// stays until the user closes it. <see cref="Key"/> identifies it: posting the same key again replaces it.
/// </summary>
public sealed record CornerResult(
    string Key,
    MessageSeverity Severity,
    string Title,
    string? Text,
    IReadOnlyList<CornerLine> Lines,
    DateTime AtUtc,
    Action? OnClose = null,
    IReadOnlyList<CornerAction>? Actions = null)
{
    /// <summary>The text of a result about a branch: "feature/a in Feature login", or only the Feature or Workspace.</summary>
    public static string AboutBranch(string? branch, string? contextName) =>
        string.Join(" in ", new[] { branch, contextName }.Where(part => !string.IsNullOrWhiteSpace(part)));
}

/// <summary>
/// A button on a corner result: a link to <see cref="Href"/>, or <see cref="OnClick"/>. A click on either closes the
/// result. Used where the person must choose (for example the AI conflict card: view Agents or abort).
/// </summary>
public sealed record CornerAction(string Label, string? Href = null, Func<Task>? OnClick = null, bool Danger = false);

/// <summary>
/// One line of a corner result or of the rename notice in the repositories dialog, shown without a bullet:
/// <see cref="Name"/> in the title colour, then <see cref="Detail"/> in gray. A rename shows the old name in gray,
/// an arrow and <see cref="RenamedTo"/>; <see cref="Owner"/> (an organization or user) goes in small gray text in front.
/// </summary>
public sealed record CornerLine(string Name, string? Detail = null, string? Owner = null, string? RenamedTo = null)
{
    /// <summary>"name: detail" becomes a name and a detail; text without ": " is all name.</summary>
    public static CornerLine Parse(string text)
    {
        var separator = text.IndexOf(": ", StringComparison.Ordinal);
        return separator > 0
            ? new CornerLine(text[..separator], text[(separator + 2)..].Trim())
            : new CornerLine(text);
    }

    /// <summary>The line of a renamed repository. A blank owner counts as none.</summary>
    public static CornerLine Rename(string? owner, string oldName, string newName) =>
        new(oldName, Owner: string.IsNullOrWhiteSpace(owner) ? null : owner, RenamedTo: newName);

    /// <summary>The line as plain text (tooltips, logs, the Worker check).</summary>
    public override string ToString() =>
        (Owner is null ? "" : Owner + " / ")
        + Name
        + (RenamedTo is null ? "" : " to " + RenamedTo)
        + (Detail is null ? "" : ": " + Detail);
}

/// <summary>
/// The bottom-right message corner of one circuit (browser tab): operation results, and how many items the other
/// parts of the corner show (Workspace action cards, the Worker card). Toasts live in <see cref="IToastService"/>.
/// At most <see cref="MaxVisible"/> items show; older toasts and results fold into an "N more" line, the Worker card
/// and the action cards never fold. Scoped; may be called from any thread.
/// </summary>
public sealed class MessageCornerService
{
    /// <summary>Items the corner shows at once before older ones fold.</summary>
    public const int MaxVisible = 3;

    private readonly object _gate = new();
    private readonly List<CornerResult> _results = [];
    private readonly Dictionary<string, int> _fixedCounts = new(StringComparer.Ordinal);
    private bool _expanded;

    public event Action? Changed;

    public IReadOnlyList<CornerResult> Results
    {
        get
        {
            lock (_gate)
                return _results.ToArray();
        }
    }

    /// <summary>Items of the other parts that always show (action cards, the Worker card).</summary>
    public int FixedCount
    {
        get
        {
            lock (_gate)
                return _fixedCounts.Values.Sum();
        }
    }

    /// <summary>True after the user opened the "N more" line; every item shows until the folded ones are gone.</summary>
    public bool IsExpanded
    {
        get
        {
            lock (_gate)
                return _expanded;
        }
    }

    /// <summary>
    /// Shows a result, or replaces the one with the same key (it moves to the newest place). Posting a result equal to
    /// the one shown (same key, severity, title, text, lines and time) changes nothing, so a page may post on every render.
    /// </summary>
    public void Post(CornerResult result)
    {
        // A result that only says the Worker is not connected is not shown: the Worker card says it.
        if (SaysOnlyWorkerUnavailable(result))
            return;

        lock (_gate)
        {
            var shown = _results.FirstOrDefault(r => r.Key == result.Key);
            if (shown is not null && SameContent(shown, result))
                return;

            _results.RemoveAll(r => r.Key == result.Key);
            _results.Add(result);
        }

        Changed?.Invoke();
    }

    private static bool SameContent(CornerResult a, CornerResult b) =>
        a.Severity == b.Severity
        && a.Title == b.Title
        && a.Text == b.Text
        && a.AtUtc == b.AtUtc
        && a.Lines.SequenceEqual(b.Lines);

    /// <summary>The title or text says the Worker is not connected, or every listed line does.</summary>
    internal static bool SaysOnlyWorkerUnavailable(CornerResult result) =>
        MessageText.IsWorkerUnavailable(result.Title)
        || MessageText.IsWorkerUnavailable(result.Text)
        || (result.Lines.Count > 0 && result.Lines.All(line => MessageText.IsWorkerUnavailable(line.ToString())));

    /// <summary>Takes a result away without running its close action (its cause went away).</summary>
    public void Remove(string key)
    {
        bool removed;
        lock (_gate)
            removed = _results.RemoveAll(r => r.Key == key) > 0;

        if (removed)
            Changed?.Invoke();
    }

    /// <summary>The user closed the result: it goes, and its close action runs.</summary>
    public void Close(string key)
    {
        CornerResult? closed;
        lock (_gate)
        {
            closed = _results.FirstOrDefault(r => r.Key == key);
            if (closed is not null)
                _results.Remove(closed);
        }

        if (closed is null)
            return;

        closed.OnClose?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>A part of the corner reports how many items it shows that never fold.</summary>
    public void SetFixedCount(string part, int count)
    {
        lock (_gate)
        {
            if (_fixedCounts.TryGetValue(part, out var current) && current == count)
                return;
            _fixedCounts[part] = count;
        }

        Changed?.Invoke();
    }

    public void Expand()
    {
        lock (_gate)
            _expanded = true;
        Changed?.Invoke();
    }

    /// <summary>Called when nothing is folded any more, so the next overflow folds again.</summary>
    public void Collapse()
    {
        lock (_gate)
        {
            if (!_expanded)
                return;
            _expanded = false;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// How many of <paramref name="foldable"/> items (toasts and results) show, given <paramref name="fixedCount"/>
    /// items that always show. The rest, the oldest, fold into the "N more" line.
    /// </summary>
    public static int VisibleFoldable(int foldable, int fixedCount, bool expanded) =>
        expanded ? foldable : Math.Clamp(MaxVisible - fixedCount, 0, foldable);
}
