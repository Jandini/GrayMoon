using System.Collections;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Tests;

/// <summary>
/// The components an activator created, in order. The renderer adds on its own thread while a test reads, so a read goes over a copy:
/// a plain list fails with "Collection was modified" when a component is created during the read.
/// </summary>
internal sealed class CreatedComponents : IEnumerable<IComponent>
{
    private readonly Lock _lock = new();
    private readonly List<IComponent> _components = [];

    public void Add(IComponent component)
    {
        lock (_lock)
            _components.Add(component);
    }

    public IEnumerator<IComponent> GetEnumerator()
    {
        lock (_lock)
            return _components.ToList().GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
