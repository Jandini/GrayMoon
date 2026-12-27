using System.Text;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Reads a text file of a repository, changes a part of it and writes it back without touching any other byte: the
/// encoding, the byte order mark and the line ends stay. The new content goes to a temporary file next to the target that
/// is then moved over it. A write can be cancelled at any moment (a removal claims the repository), and the file must then
/// be the old one, not half of the new one.
/// </summary>
internal sealed class TextFileRewrite
{
    private const string TempSuffix = ".graymoon-tmp";

    private static readonly Encoding[] MarkedEncodings =
    [
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
        // Before UTF-16 LE: its mark starts with the one of UTF-16 LE.
        new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
    ];

    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _path;
    private readonly Encoding _encoding;

    private TextFileRewrite(string path, Encoding encoding, string content)
    {
        _path = path;
        _encoding = encoding;
        Content = content;
    }

    /// <summary>The text without the byte order mark.</summary>
    public string Content { get; }

    /// <summary>
    /// Reads the file. Bytes that are not valid in the encoding of its mark, or in UTF-8 when it has none, are read as
    /// Latin-1, which has a character for every byte: the ASCII parts can be changed and everything else is written back
    /// as it was.
    /// </summary>
    public static async Task<TextFileRewrite> ReadAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var encoding = Array.Find(MarkedEncodings, e => bytes.AsSpan().StartsWith(e.GetPreamble())) ?? Utf8;
        try
        {
            return new TextFileRewrite(path, encoding, encoding.GetString(bytes.AsSpan(encoding.GetPreamble().Length)));
        }
        catch (DecoderFallbackException)
        {
            return new TextFileRewrite(path, Encoding.Latin1, Encoding.Latin1.GetString(bytes));
        }
    }

    public Task WriteAsync(string content, ILogger? logger, CancellationToken ct)
        => ReplaceAsync(_path, [.. _encoding.GetPreamble(), .. _encoding.GetBytes(content)], logger, ct);

    /// <summary>
    /// Writes the whole file or nothing. The temporary file is deleted when it is cancelled or fails; one that cannot
    /// be deleted is logged, because git then shows it as an untracked file. An existing file is replaced with its attributes and permissions kept. On Windows that is not possible while another program has it open
    /// without sharing deletion; then the file stays as it is and the error names it. It is not written in place instead,
    /// because that is what can leave half a file.
    /// </summary>
    public static async Task ReplaceAsync(string path, byte[] bytes, ILogger? logger, CancellationToken ct)
    {
        // A link stays a link: the file it names is replaced.
        var target = File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path : path;
        var temp = $"{target}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            Swap(temp, target);
        }
        catch (Exception ex)
        {
            // Only when Windows took the old file away and could not put the new one there: the temporary file is then the
            // only copy.
            if (ex is not ReplacementStrandedException)
                DeleteTemporaryFile(temp, logger);

            if (ex is not (IOException or UnauthorizedAccessException) || ex is ReplacementStrandedException)
                throw;
            throw new IOException(
                IsSharingViolation(ex)
                    ? $"'{target}' was not changed, because another program has it open and does not let it be replaced. Close it there and try again."
                    : $"'{target}' was not changed. {ex.Message}",
                ex);
        }
    }

    /// <summary>Never throws for a file that cannot be deleted: the error of the write is the one the caller has to see.</summary>
    private static void DeleteTemporaryFile(string temp, ILogger? logger)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Could not delete the temporary file {TemporaryFile} of a write that did not finish. It stays in the repository as an untracked file.", temp);
        }
    }

    private static void Swap(string temp, string target)
    {
        if (!File.Exists(target))
        {
            File.Move(temp, target);
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            // The executable bit is part of what git tracks.
            File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
            File.Move(temp, target, overwrite: true);
            return;
        }

        try
        {
            // Unlike a move it keeps the attributes, the permissions and the named streams of the file, and it works while a
            // reader that shares deletion (most editors) has the file open.
            File.Replace(temp, target, destinationBackupFileName: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !File.Exists(target) && File.Exists(temp))
        {
            // ReplaceFile documents one failure (ERROR_UNABLE_TO_MOVE_REPLACEMENT) after which the old file is gone and the new
            // one still has its temporary name. The new content is complete, so the last step is done here.
            try
            {
                File.Move(temp, target);
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
                throw new ReplacementStrandedException($"'{target}' could not be put in place. Its new content is in '{temp}'. {move.Message}", move);
            }
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION.</summary>
    private static bool IsSharingViolation(Exception ex) => OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x80070020);

    private sealed class ReplacementStrandedException(string message, Exception inner) : IOException(message, inner);
}
