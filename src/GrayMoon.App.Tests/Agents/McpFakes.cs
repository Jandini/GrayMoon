using System.Reflection;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// A fake of a wide interface for tests that need one or two of its members: each named method answers through its
/// handler, and any other call throws, so a test notices a call it did not expect.
/// </summary>
public class McpFake<T> : DispatchProxy where T : class
{
    private Dictionary<string, Func<object?[], object?>> _handlers = [];

    public List<string> Calls { get; } = [];

    public static (T Instance, McpFake<T> Fake) Create(Dictionary<string, Func<object?[], object?>> handlers)
    {
        var instance = Create<T, McpFake<T>>();
        var fake = (McpFake<T>)(object)instance;
        fake._handlers = handlers;
        return (instance, fake);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        lock (Calls)
            Calls.Add(name);
        return _handlers.TryGetValue(name, out var handler)
            ? handler(args ?? [])
            : throw new NotSupportedException($"{typeof(T).Name}.{name} was not expected in this test.");
    }
}
