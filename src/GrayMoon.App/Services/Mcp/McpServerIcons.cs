using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The GrayMoon moon a client shows beside the server (<c>serverInfo.icons</c>, protocol 2025-11-25). The PNGs travel
/// as data URIs: a client never has to fetch them from the loopback endpoint, which would need the grant token.
/// The light gray moon reads on both light and dark themes, so the icons carry no theme.
/// </summary>
public static class McpServerIcons
{
    private static readonly (string Resource, string Size)[] Sizes = [("Mcp/moon-32.png", "32x32"), ("Mcp/moon-64.png", "64x64")];

    public static IList<Icon> All { get; } = Load();

    private static List<Icon> Load()
    {
        var assembly = typeof(McpServerIcons).Assembly;
        return Sizes.Select(s =>
        {
            using var stream = assembly.GetManifestResourceStream(s.Resource)
                ?? throw new InvalidOperationException($"The embedded MCP icon '{s.Resource}' is missing.");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return new Icon
            {
                Source = "data:image/png;base64," + Convert.ToBase64String(buffer.ToArray()),
                MimeType = "image/png",
                Sizes = [s.Size],
            };
        }).ToList();
    }
}
