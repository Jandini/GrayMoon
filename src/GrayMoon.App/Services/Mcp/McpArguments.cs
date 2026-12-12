using System.Text.Json;

namespace GrayMoon.App.Services.Mcp;

/// <summary>Typed access to arguments already validated against the tool's <see cref="McpSchema"/>.</summary>
public sealed class McpArguments(IDictionary<string, JsonElement>? values)
{
    private readonly IDictionary<string, JsonElement> _values = values ?? new Dictionary<string, JsonElement>();

    /// <summary>The arguments as the client sent them, for the idempotency fingerprint.</summary>
    public IDictionary<string, JsonElement> Raw => _values;

    public bool Has(string name) => _values.TryGetValue(name, out var v) && v.ValueKind != JsonValueKind.Null;

    public int Int(string name) => _values[name].GetInt32();

    public int? IntOrNull(string name) => Has(name) ? _values[name].GetInt32() : null;

    public long? LongOrNull(string name) => Has(name) ? _values[name].GetInt64() : null;

    public string? StringOrNull(string name) => Has(name) ? _values[name].GetString() : null;

    public bool? BoolOrNull(string name) => Has(name) ? _values[name].GetBoolean() : null;

    /// <summary>Null when the argument is absent; an empty list when the caller sent <c>[]</c>. The two never mean the same.</summary>
    public IReadOnlyList<int>? IntListOrNull(string name) =>
        Has(name) ? _values[name].EnumerateArray().Select(e => e.GetInt32()).Distinct().ToList() : null;

    public IReadOnlyList<string>? StringListOrNull(string name) =>
        Has(name) ? _values[name].EnumerateArray().Select(e => e.GetString()!).ToList() : null;

    /// <summary>The items of an object array, each read like a set of arguments. Null when the argument is absent.</summary>
    public IReadOnlyList<McpArguments>? ObjectListOrNull(string name) =>
        Has(name)
            ? _values[name].EnumerateArray()
                .Select(e => new McpArguments(e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value)))
                .ToList()
            : null;
}
