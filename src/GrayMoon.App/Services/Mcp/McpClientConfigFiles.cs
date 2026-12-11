using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrayMoon.App.Desktop;

namespace GrayMoon.App.Services.Mcp;

/// <summary>One project MCP file GrayMoon keeps for one AI client, relative to the Workspace repository root.</summary>
public sealed record McpClientConfigFile(string ClientId, string Path, McpClientConfigFormat Format);

public enum McpClientConfigFormat
{
    /// <summary><c>mcpServers.graymoon</c> with <c>type</c>, <c>url</c> and a header (Claude Code).</summary>
    ClaudeJson,

    /// <summary><c>mcpServers.graymoon</c> with <c>url</c> and an <c>${env:...}</c> header (Cursor).</summary>
    CursorJson,

    /// <summary><c>mcpServers.graymoon</c> with <c>httpUrl</c> and a header (Gemini CLI).</summary>
    GeminiJson,

    /// <summary>The <c>[mcp_servers.graymoon]</c> table (Codex).</summary>
    CodexToml,
}

/// <summary>
/// Builds the content of the project MCP files: only the <c>graymoon</c> entry is GrayMoon's, everything else in a file
/// is kept as it is. The entry holds the fixed loopback URL and the name of the per-user environment variable that
/// holds the token; never a token. A file GrayMoon cannot read safely (not JSON, JSON with comments, a TOML layout it
/// does not own) is never rewritten: the caller reports it so the user can add the entry by hand.
/// </summary>
public static class McpClientConfigFiles
{
    /// <summary>The Desktop App's fixed loopback address; the same for every teammate and every checkout.</summary>
    public static readonly string ServerUrl = $"http://127.0.0.1:{DesktopHostingExtensions.DesktopPort}{McpHosting.Path}";

    public static IReadOnlyList<McpClientConfigFile> All { get; } =
    [
        new("claude", ".mcp.json", McpClientConfigFormat.ClaudeJson),
        new("codex", ".codex/config.toml", McpClientConfigFormat.CodexToml),
        new("cursor", ".cursor/mcp.json", McpClientConfigFormat.CursorJson),
        new("gemini", ".gemini/settings.json", McpClientConfigFormat.GeminiJson),
    ];

    private const string CodexHeader = "[mcp_servers.graymoon]";

    /// <summary>The result of one merge: the content to write (null when nothing is to be written) or why the file was left alone.</summary>
    public sealed record Merge(string? Content, string? Error)
    {
        public static Merge Unchanged { get; } = new(null, null);
    }

    /// <summary>
    /// The new content of <paramref name="file"/> given its current <paramref name="existing"/> content (null when it
    /// does not exist): with the <c>graymoon</c> entry when <paramref name="enabled"/>, without it otherwise. A missing
    /// file is created only when enabling; it is never deleted.
    /// </summary>
    public static Merge Apply(McpClientConfigFile file, string? existing, bool enabled)
    {
        if (existing is null && !enabled)
            return Merge.Unchanged;

        var result = file.Format == McpClientConfigFormat.CodexToml
            ? ApplyToml(existing ?? string.Empty, enabled, TokenVariable(file.ClientId))
            : ApplyJson(file, existing, enabled);
        if (result.Content is not null && existing is not null && result.Content == existing)
            return Merge.Unchanged;
        return result;
    }

    /// <summary>True when the file already has the entry GrayMoon would write (the "configured" column of the status row).</summary>
    public static bool IsCurrent(McpClientConfigFile file, string? existing) =>
        existing is not null && Apply(file, existing, enabled: true) is { Error: null, Content: null };

    private static string TokenVariable(string clientId) =>
        McpClients.Find(clientId)?.TokenVariable ?? throw new InvalidOperationException($"Unknown MCP client {clientId}.");

    private static JsonObject Entry(McpClientConfigFile file)
    {
        var variable = TokenVariable(file.ClientId);
        return file.Format switch
        {
            McpClientConfigFormat.ClaudeJson => new JsonObject
            {
                ["type"] = "http",
                ["url"] = ServerUrl,
                ["headers"] = new JsonObject { ["Authorization"] = $"Bearer ${{{variable}}}" },
            },
            McpClientConfigFormat.CursorJson => new JsonObject
            {
                ["url"] = ServerUrl,
                ["headers"] = new JsonObject { ["Authorization"] = $"Bearer ${{env:{variable}}}" },
            },
            McpClientConfigFormat.GeminiJson => new JsonObject
            {
                ["httpUrl"] = ServerUrl,
                ["headers"] = new JsonObject { ["Authorization"] = $"Bearer ${{{variable}}}" },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(file)),
        };
    }

    private static Merge ApplyJson(McpClientConfigFile file, string? existing, bool enabled)
    {
        JsonObject root;
        if (string.IsNullOrWhiteSpace(existing))
        {
            root = new JsonObject();
        }
        else
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow });
            }
            catch (JsonException)
            {
                return new Merge(null, $"{file.Path} is not plain JSON (or has comments), so GrayMoon left it alone. Add the graymoon entry by hand.");
            }

            if (parsed is not JsonObject obj)
                return new Merge(null, $"{file.Path} is not a JSON object, so GrayMoon left it alone.");
            root = obj;
        }

        var servers = root["mcpServers"];
        if (servers is not null and not JsonObject)
            return new Merge(null, $"mcpServers in {file.Path} is not an object, so GrayMoon left it alone.");

        if (enabled)
        {
            var serverObject = (JsonObject?)servers ?? new JsonObject();
            if (servers is null)
                root["mcpServers"] = serverObject;
            var desired = Entry(file);
            if (serverObject["graymoon"] is JsonNode current && JsonNode.DeepEquals(current, desired))
                return Merge.Unchanged;
            serverObject["graymoon"] = desired;
        }
        else
        {
            if (servers is not JsonObject serverObject || !serverObject.Remove("graymoon"))
                return Merge.Unchanged;
        }

        var lineEnding = existing is not null && existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 })
            .Replace("\r\n", "\n").Replace("\n", lineEnding) + lineEnding;
        return new Merge(text, null);
    }

    /// <summary>
    /// Replaces or removes only the <c>[mcp_servers.graymoon]</c> table, up to the next table header. A file that names
    /// <c>mcp_servers.graymoon</c> any other way (a dotted key, an inline table, a sub-table) is left alone.
    /// </summary>
    internal static Merge ApplyToml(string existing, bool enabled, string tokenVariable)
    {
        var lineEnding = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var start = -1;
        var inServersTable = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = StripComment(lines[i]).Trim();
            if (trimmed.StartsWith('['))
            {
                var header = trimmed.Replace(" ", string.Empty);
                inServersTable = header == "[mcp_servers]";
                if (header == CodexHeader)
                {
                    if (start >= 0)
                        return new Merge(null, ".codex/config.toml has [mcp_servers.graymoon] twice, so GrayMoon left it alone.");
                    start = i;
                }
                else if (header.StartsWith("[mcp_servers.graymoon.", StringComparison.Ordinal) || header.StartsWith("[[mcp_servers", StringComparison.Ordinal))
                {
                    return new Merge(null, ".codex/config.toml has its own graymoon sub-tables, so GrayMoon left it alone.");
                }

                continue;
            }

            var key = trimmed.Split('=')[0].Replace(" ", string.Empty).Replace("\"", string.Empty);
            if (key.StartsWith("mcp_servers.graymoon", StringComparison.Ordinal) || (inServersTable && key == "graymoon"))
                return new Merge(null, ".codex/config.toml defines graymoon without its own table, so GrayMoon left it alone.");
        }

        var end = lines.Count;
        if (start >= 0)
        {
            for (var i = start + 1; i < lines.Count; i++)
            {
                if (StripComment(lines[i]).TrimStart().StartsWith('['))
                {
                    end = i;
                    break;
                }
            }

            // Blank lines before the next table belong to the gap, not to the entry.
            while (end > start + 1 && lines[end - 1].Trim().Length == 0)
                end--;
        }

        List<string> table = [CodexHeader, $"url = \"{ServerUrl}\"", $"bearer_token_env_var = \"{tokenVariable}\""];
        if (enabled)
        {
            if (start >= 0)
            {
                if (lines.Skip(start).Take(end - start).SequenceEqual(table))
                    return Merge.Unchanged;
                lines.RemoveRange(start, end - start);
                lines.InsertRange(start, table);
            }
            else
            {
                if (lines.Count > 0 && lines[^1].Trim().Length > 0)
                    lines.Add(string.Empty);
                lines.AddRange(table);
            }
        }
        else
        {
            if (start < 0)
                return Merge.Unchanged;
            lines.RemoveRange(start, end - start);
            // Drop one blank line left between the previous content and the gap.
            if (start > 0 && start <= lines.Count && lines[start - 1].Trim().Length == 0 && (start == lines.Count || lines[start].Trim().Length == 0))
                lines.RemoveAt(start - 1);
        }

        var builder = new StringBuilder();
        foreach (var line in lines)
            builder.Append(line).Append(lineEnding);
        return new Merge(builder.ToString(), null);
    }

    private static string StripComment(string line)
    {
        var inString = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
                inString = !inString;
            else if (line[i] == '#' && !inString)
                return line[..i];
        }

        return line;
    }
}
