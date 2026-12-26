using System.Text;
using System.Text.RegularExpressions;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>The rules for the bytes of an image in a rendered markdown file, the same in every preview. It reads nothing itself.</summary>
internal static class MarkdownImageData
{
    private const long MaxSvgBytes = 256 * 1024;

    private static readonly Regex SvgDangerous = new(
        @"<script[\s>]|javascript:|\bon[a-z]+\s*=",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? TryBuildDataUri(string sourceHint, string? contentType, byte[] bytes)
    {
        var resolvedType = ResolveImageContentType(sourceHint, contentType, bytes);
        if (resolvedType is null)
        {
            return null;
        }

        if (resolvedType.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            if (bytes.Length > MaxSvgBytes || !IsSafeSvg(bytes))
            {
                return null;
            }
        }

        return $"data:{resolvedType};base64,{Convert.ToBase64String(bytes)}";
    }

    private static string? ResolveImageContentType(string sourceHint, string? contentType, byte[] bytes)
    {
        var type = contentType?.Split(';')[0].Trim();
        if (!string.IsNullOrWhiteSpace(type)
            && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !type.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            return type;
        }

        if ((!string.IsNullOrWhiteSpace(type) && type.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
            || sourceHint.Contains(".svg", StringComparison.OrdinalIgnoreCase)
            || LooksLikeSvg(bytes))
        {
            return "image/svg+xml";
        }

        if (!string.IsNullOrWhiteSpace(type) && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return type;
        }

        return GuessContentTypeFromPath(sourceHint) is { } guessed && guessed.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? guessed
            : null;
    }

    private static bool LooksLikeSvg(byte[] bytes)
    {
        var probeLen = Math.Min(bytes.Length, 256);
        var probe = Encoding.UTF8.GetString(bytes, 0, probeLen);
        return probe.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeSvg(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        if (!text.Contains("<svg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !SvgDangerous.IsMatch(text);
    }

    public static string GuessContentTypeFromPath(string pathOrUrl)
    {
        var path = pathOrUrl;
        var q = path.IndexOf('?', StringComparison.Ordinal);
        if (q >= 0)
        {
            path = path[..q];
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            _ => "application/octet-stream",
        };
    }

    public static bool IsHttpUrl(string src) =>
        src.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
