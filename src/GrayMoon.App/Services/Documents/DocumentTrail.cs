namespace GrayMoon.App.Services.Documents;

/// <summary>What showing a document does to the <see cref="DocumentTrail{T}"/>.</summary>
public enum DocumentTrailStep
{
    /// <summary>A new choice: it follows the current entry, and what was ahead of it is dropped (as in a browser).</summary>
    Push,

    /// <summary>The same document again (reload, the other side of its change): the current entry is updated.</summary>
    Replace,

    /// <summary>Back or Forward: the entries stay, the position moves.</summary>
    Jump,
}

/// <summary>
/// The documents read in one session of the Documents page, in the order they were opened, and the position among
/// them: what the Back and Forward buttons move along. The position is the document on screen, or the one last
/// read while the list is shown; returning to the list does not change it.
/// </summary>
/// <param name="capacity">The most entries kept; the oldest is dropped first.</param>
/// <param name="isSameDocument">True when two entries are the same document (opening it again is not a new step).</param>
public sealed class DocumentTrail<T>(int capacity, Func<T, T, bool> isSameDocument)
{
    private readonly List<T> _entries = [];

    public int Count => _entries.Count;

    /// <summary>The position among the entries; -1 when nothing was read yet.</summary>
    public int Index { get; private set; } = -1;

    public T this[int index] => _entries[index];

    /// <summary>From the list, Back returns to the document that was being read; from a document, to the one before it.</summary>
    public bool CanGoBack(bool isReading) => isReading ? Index > 0 : Index >= 0;

    public bool CanGoForward => Index < _entries.Count - 1;

    /// <summary>The entry Back (-1) or Forward (+1) shows; out of range when there is none.</summary>
    public int TargetIndex(int direction, bool isReading) =>
        direction < 0 && !isReading ? Index : Index + direction;

    /// <summary>Records a document that was read and is now on screen.</summary>
    public void Record(T shown, DocumentTrailStep step, int jumpIndex = -1)
    {
        var hasPosition = Index >= 0 && Index < _entries.Count;
        switch (step)
        {
            case DocumentTrailStep.Jump when jumpIndex >= 0 && jumpIndex < _entries.Count:
                Index = jumpIndex;
                _entries[jumpIndex] = shown;
                return;
            case DocumentTrailStep.Replace when hasPosition:
                _entries[Index] = shown;
                return;
            // Opening the document that is already the current entry (from the list, again) is not a new step.
            case DocumentTrailStep.Push when hasPosition && isSameDocument(_entries[Index], shown):
                _entries[Index] = shown;
                return;
        }

        if (Index < _entries.Count - 1)
            _entries.RemoveRange(Index + 1, _entries.Count - Index - 1);
        _entries.Add(shown);
        if (_entries.Count > capacity)
            _entries.RemoveAt(0);
        Index = _entries.Count - 1;
    }

    /// <summary>Takes out an entry whose document is gone. The position keeps pointing at the same document.</summary>
    public void RemoveAt(int index)
    {
        _entries.RemoveAt(index);
        if (index <= Index)
            Index--;
    }

    public void Clear()
    {
        _entries.Clear();
        Index = -1;
    }
}
