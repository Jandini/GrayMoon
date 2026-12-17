using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The strict input schema of a tool, written by hand: an object with <c>additionalProperties: false</c> and typed,
/// bounded properties. The same definition produces the JSON Schema 2020-12 the client sees and validates the
/// arguments of every call, so the two can never differ. Arguments that fail are a protocol error (nothing ran).
/// </summary>
public sealed class McpSchema
{
    private readonly IReadOnlyList<McpProperty> _properties;
    private readonly IReadOnlyList<McpProperty> _legacy;

    private McpSchema(IReadOnlyList<McpProperty> properties, IReadOnlyList<McpProperty>? legacy = null)
    {
        _properties = properties;
        _legacy = legacy ?? [];
        Json = BuildJson(properties);
    }

    /// <summary>The schema a tool with no arguments declares.</summary>
    public static McpSchema Empty { get; } = new([]);

    public static McpSchema Object(params McpProperty[] properties) => new(properties);

    public JsonElement Json { get; }

    public IReadOnlyList<McpProperty> Properties => _properties;

    /// <summary>
    /// The same schema, also accepting arguments of an earlier release of the tool. They are validated like any other
    /// argument but not advertised, so a client that still holds an older tool list keeps working and a new client
    /// pays no tokens for them.
    /// </summary>
    public McpSchema AcceptingLegacy(params McpProperty[] legacy) => new(_properties, legacy);

    /// <summary>Validates <paramref name="arguments"/>; returns the error text, or null when they are valid.</summary>
    public string? Validate(IDictionary<string, JsonElement>? arguments)
    {
        arguments ??= new Dictionary<string, JsonElement>();
        foreach (var name in arguments.Keys)
        {
            if (!_properties.Any(p => p.Name == name) && !_legacy.Any(p => p.Name == name))
                return $"Unknown argument '{name}'.";
        }

        foreach (var property in _properties.Concat(_legacy))
        {
            if (!arguments.TryGetValue(property.Name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                if (property.Required)
                    return $"Missing required argument '{property.Name}'.";
                continue;
            }

            var error = property.Validate(value);
            if (error is not null)
                return $"Argument '{property.Name}' {error}";
        }

        return null;
    }

    private static JsonElement BuildJson(IReadOnlyList<McpProperty> properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var property in properties)
        {
            props[property.Name] = property.ToJson();
            if (property.Required)
                required.Add(property.Name);
        }

        var schema = new JsonObject { ["type"] = "object" };
        if (properties.Count > 0)
            schema["properties"] = props;
        if (required.Count > 0)
            schema["required"] = required;
        schema["additionalProperties"] = false;
        return JsonSerializer.SerializeToElement(schema);
    }
}

/// <summary>One property of a <see cref="McpSchema"/>. Build with the static factories.</summary>
public sealed class McpProperty
{
    private enum Kind { Integer, String, Boolean, IntegerArray, StringArray, ObjectArray }

    private readonly Kind _kind;
    private readonly long _minimum;
    private readonly long _maximum;
    private readonly int _maxLength;
    private readonly int _maxItems;
    private readonly IReadOnlyList<string>? _enum;
    private readonly McpSchema? _item;

    private McpProperty(string name, string description, bool required, Kind kind, long minimum = 0, long maximum = 0,
        int maxLength = 0, int maxItems = 0, IReadOnlyList<string>? values = null, McpSchema? item = null)
    {
        _item = item;
        Name = name;
        Description = description;
        Required = required;
        _kind = kind;
        _minimum = minimum;
        _maximum = maximum;
        _maxLength = maxLength;
        _maxItems = maxItems;
        _enum = values;
    }

    public string Name { get; }
    public string Description { get; }
    public bool Required { get; }

    public static McpProperty Integer(string name, string description, bool required = false, long minimum = 1, long maximum = int.MaxValue) =>
        new(name, description, required, Kind.Integer, minimum, maximum);

    public static McpProperty String(string name, string description, bool required = false, int maxLength = 200) =>
        new(name, description, required, Kind.String, maxLength: maxLength);

    public static McpProperty Enum(string name, string description, IReadOnlyList<string> values, bool required = false) =>
        new(name, description, required, Kind.String, maxLength: 64, values: values);

    public static McpProperty Boolean(string name, string description, bool required = false) =>
        new(name, description, required, Kind.Boolean);

    /// <summary>An array of positive ids; <paramref name="maxItems"/> 0 means no limit (as the UI has none).</summary>
    public static McpProperty IntegerArray(string name, string description, int maxItems, bool required = false) =>
        new(name, description, required, Kind.IntegerArray, 1, int.MaxValue, maxItems: maxItems);

    public static McpProperty StringArray(string name, string description, int maxItems, int maxLength = 200, bool required = false) =>
        new(name, description, required, Kind.StringArray, maxLength: maxLength, maxItems: maxItems);

    /// <summary>An array of objects, each validated against <paramref name="item"/>: the per-repository part of a batch.</summary>
    public static McpProperty ObjectArray(string name, string description, int maxItems, McpSchema item, bool required = false) =>
        new(name, description, required, Kind.ObjectArray, maxItems: maxItems, item: item);

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        switch (_kind)
        {
            case Kind.Integer:
                json["type"] = "integer";
                json["minimum"] = _minimum;
                // The implicit bound of an id is not advertised (it costs every id tokens in every tool list);
                // Validate still enforces it.
                if (_maximum is not int.MaxValue and not long.MaxValue)
                    json["maximum"] = _maximum;
                break;
            case Kind.String:
                json["type"] = "string";
                if (_enum is not null)
                    json["enum"] = new JsonArray(_enum.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
                else
                    json["maxLength"] = _maxLength;
                break;
            case Kind.Boolean:
                json["type"] = "boolean";
                break;
            case Kind.IntegerArray:
                json["type"] = "array";
                json["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 };
                if (_maxItems > 0)
                    json["maxItems"] = _maxItems;
                break;
            case Kind.StringArray:
                json["type"] = "array";
                json["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = _maxLength };
                json["maxItems"] = _maxItems;
                break;
            case Kind.ObjectArray:
                json["type"] = "array";
                json["items"] = JsonNode.Parse(_item!.Json.GetRawText());
                json["maxItems"] = _maxItems;
                break;
        }

        json["description"] = Description;
        return json;
    }

    internal string? Validate(JsonElement value)
    {
        switch (_kind)
        {
            case Kind.Integer:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                    return "must be an integer.";
                return number < _minimum || number > _maximum
                    ? string.Create(CultureInfo.InvariantCulture, $"must be between {_minimum} and {_maximum}.")
                    : null;
            case Kind.String:
                if (value.ValueKind != JsonValueKind.String)
                    return "must be a string.";
                var text = value.GetString()!;
                if (_enum is not null)
                    return _enum.Contains(text, StringComparer.Ordinal) ? null : $"must be one of: {string.Join(", ", _enum)}.";
                return text.Length > _maxLength
                    ? string.Create(CultureInfo.InvariantCulture, $"must be at most {_maxLength} characters.")
                    : null;
            case Kind.Boolean:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "must be true or false.";
            case Kind.IntegerArray:
            case Kind.StringArray:
                if (value.ValueKind != JsonValueKind.Array)
                    return "must be an array.";
                if (_maxItems > 0 && value.GetArrayLength() > _maxItems)
                    return string.Create(CultureInfo.InvariantCulture, $"must have at most {_maxItems} items.");
                foreach (var item in value.EnumerateArray())
                {
                    if (_kind == Kind.IntegerArray)
                    {
                        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var id) || id < 1 || id > int.MaxValue)
                            return "must hold positive integers.";
                    }
                    else if (item.ValueKind != JsonValueKind.String || item.GetString()!.Length > _maxLength)
                    {
                        return string.Create(CultureInfo.InvariantCulture, $"must hold strings of at most {_maxLength} characters.");
                    }
                }

                return null;
            case Kind.ObjectArray:
                if (value.ValueKind != JsonValueKind.Array)
                    return "must be an array.";
                if (value.GetArrayLength() > _maxItems)
                    return string.Create(CultureInfo.InvariantCulture, $"must have at most {_maxItems} items.");
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        return "must hold objects.";
                    if (_item!.Validate(item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value)) is { } itemError)
                        return "has an invalid item: " + itemError;
                }

                return null;
            default:
                return "has an unsupported type.";
        }
    }
}
