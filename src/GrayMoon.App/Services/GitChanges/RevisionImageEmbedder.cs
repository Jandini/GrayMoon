using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// The images of a historical preview. All it can reach is the <see cref="IMarkdownAssetSource"/> it is given: it is static, so
/// there is no Worker and no network it could use in its place.
/// </summary>
internal static partial class RevisionImageEmbedder
{
    /// <summary>These reads share the Worker slots with the reads the App waits for on every hook sync.</summary>
    private const int MaxParallelReads = 2;
    private const int MaxImages = 24;

    /// <summary>The only form of an address with data that is taken from a document. Its type ends up in the page as it is written.</summary>
    [GeneratedRegex(@"^data:(?<type>image/[a-z0-9.+-]+);base64,(?<data>[A-Za-z0-9+/=\s]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageAddress();

    /// <summary>
    /// Prepares one side of a comparison, before the two sides are compared. An image that can be shown becomes a short name
    /// made from its content, and <paramref name="images"/> gets the data URI for it: so an image that changed is a
    /// difference, and the comparison never handles its bytes. Every other image becomes text. A diagram is left as it is:
    /// the viewer draws it where nothing can be loaded (wwwroot/js/diagram-frame.js).
    /// </summary>
    /// <param name="html">Sanitized.</param>
    /// <param name="tokenPrefix">How the short names start. The document must not know it.</param>
    public static async Task<string> EmbedSideAsync(
        string html, string markdownRelativePath, IMarkdownAssetSource source, string tokenPrefix, IDictionary<string, string> images, CancellationToken cancellationToken)
    {
        if (!html.Contains("<img", StringComparison.OrdinalIgnoreCase))
            return html;

        var body = new HtmlParser().ParseDocument("<body>" + html).Body!;
        var elements = body.QuerySelectorAll("img").Select(e => (Element: e, Address: e.GetAttribute("src")?.Trim() ?? string.Empty)).ToList();
        var addresses = elements.Select(e => e.Address).Distinct(StringComparer.Ordinal).ToList();
        using var gate = new SemaphoreSlim(MaxParallelReads);
        var loaded = (await Task.WhenAll(addresses.Take(MaxImages).Select(async address =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    return (Address: address, Result: await LoadAsync(address, markdownRelativePath, source, cancellationToken));
                }
                finally
                {
                    gate.Release();
                }
            }))).ToDictionary(l => l.Address, l => l.Result, StringComparer.Ordinal);

        foreach (var (element, address) in elements)
        {
            var (uri, reason) = loaded.GetValueOrDefault(address, (null, $"Only the first {MaxImages} images are shown."));
            if (uri is not null)
            {
                var token = tokenPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri)));
                images[token] = uri;
                element.SetAttribute("src", token);
                continue;
            }

            var alt = element.GetAttribute("alt");
            var isRemote = IsRemote(address);
            var chip = Chip(element, string.IsNullOrWhiteSpace(alt) ? "image" : alt.Trim(), isRemote ? RemoteReason : reason!, address);
            element.Replace(chip);
            // A badge usually is in a link of its own, and a link cannot hold another one.
            if (!isRemote || chip.Closest("a") is not null)
                continue;
            var link = (IHtmlAnchorElement)body.Owner!.CreateElement("a");
            link.SetAttribute("href", address);
            link.TextContent = address;
            chip.After(body.Owner!.CreateTextNode(" "), link);
        }

        return body.InnerHtml;
    }

    private const string RemoteReason = "a remote image that is not part of the commit";

    private static bool IsRemote(string address) => MarkdownImageData.IsHttpUrl(address) || address.StartsWith("//", StringComparison.Ordinal);

    private static IElement Chip(IElement at, string name, string reason, string address)
    {
        var chip = at.Owner!.CreateElement("span");
        chip.ClassName = "markdown-img-fallback";
        if (address.Length > 0 && !address.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            chip.SetAttribute("title", address);
        chip.TextContent = $"{name}: {reason}";
        return chip;
    }

    private static async Task<(string? DataUri, string? Reason)> LoadAsync(
        string address, string markdownRelativePath, IMarkdownAssetSource source, CancellationToken cancellationToken)
    {
        if (IsRemote(address))
            return (null, RemoteReason);
        if (address.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return (OwnData(address), "The data in the document is not an image that can be shown.");

        var target = MarkdownLinkResolver.Resolve(markdownRelativePath, address);
        if (target.Kind == MarkdownLinkKind.OutsideRepository)
            return (null, "The path points outside the repository.");
        if (target.FilePath is not { } path)
            return (null, "The address is not a file of the repository.");

        var asset = await source.LoadAsync(path, cancellationToken);
        return asset.Image is { } image
            ? (MarkdownImageData.TryBuildDataUri(path, string.IsNullOrWhiteSpace(image.ContentType) ? MarkdownImageData.GuessContentTypeFromPath(path) : image.ContentType, image.Bytes),
                "The file is not an image that can be shown.")
            : (null, asset.Reason ?? "The image could not be read.");
    }

    /// <summary>An image that is written in the document itself, checked and written again like one that is a file.</summary>
    private static string? OwnData(string address)
    {
        if (ImageAddress().Match(address) is not { Success: true } match)
            return null;
        var data = match.Groups["data"].Value;
        var bytes = new byte[data.Length];
        return Convert.TryFromBase64String(data, bytes, out var length)
            ? MarkdownImageData.TryBuildDataUri(string.Empty, match.Groups["type"].Value.ToLowerInvariant(), bytes[..length])
            : null;
    }
}
