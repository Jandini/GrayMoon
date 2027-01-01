using System.Collections;

namespace GrayMoon.App.Tests;

/// <summary>
/// What a fake was asked, in order. The code under test adds on its own threads while a test reads, so every read goes over a copy:
/// a plain list fails with "Collection was modified" when a call comes during the read.
/// </summary>
public sealed class Recorded<T> : IReadOnlyList<T>
{
    private readonly Lock _lock = new();
    private readonly List<T> _items = [];

    public int Count
    {
        get
        {
            lock (_lock)
                return _items.Count;
        }
    }

    public T this[int index]
    {
        get
        {
            lock (_lock)
                return _items[index];
        }
    }

    public void Add(T item)
    {
        lock (_lock)
            _items.Add(item);
    }

    public void Clear()
    {
        lock (_lock)
            _items.Clear();
    }

    public IEnumerator<T> GetEnumerator()
    {
        lock (_lock)
            return _items.ToList().GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
