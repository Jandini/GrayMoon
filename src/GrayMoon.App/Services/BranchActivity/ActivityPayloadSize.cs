using System.Buffers;
using System.Text.Json;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>
/// How many bytes a value has in the JSON the endpoints write, so that a piece is cut where its limit is without writing
/// it first.
/// </summary>
internal static class ActivityPayloadSize
{
    /// <summary>What the default encoder of System.Text.Json writes as it is. Everything else goes through the encoder.</summary>
    private static readonly SearchValues<char> Plain = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 !#$%()*,-./:;=?@[]^_{|}~");

    /// <summary>With its quotes.</summary>
    public static int Of(string text) =>
        2 + (text.AsSpan().ContainsAnyExcept(Plain) ? JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length : text.Length);

    public static int Of(long number)
    {
        var size = number < 0 ? 2 : 1;
        for (number /= 10; number != 0; number /= 10)
            size++;
        return size;
    }

    public static int Of(long? number) => number is { } value ? Of(value) : 4;
}
