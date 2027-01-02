using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>The files of one side of the moment. A file that is not in it is missing; nothing else is tried.</summary>
/// <param name="document">The document the images belong to, on its side of the comparison.</param>
public sealed class RevisionAssetSource(IReviewSource reader, HistoricalMoment moment, HistoricalSide document) : IMarkdownAssetSource
{
    public async Task<MarkdownAsset> LoadAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var answer = await reader.GetFileAsync(moment, document with { Path = repositoryPath }, cancellationToken);
        if (answer.Value is not { } file)
            // Why the Worker cannot be asked is said by its card alone.
            return new MarkdownAsset(null, answer.Outcome == HistoricalOutcome.WorkerUnavailable ? "The image was not read yet." : answer.Error);
        return IsLfsPointer(file.Bytes)
            ? new MarkdownAsset(null, "The file is kept in Git LFS, and the commit has only a pointer to it.")
            : new MarkdownAsset(new MarkdownLocalImage(file.Bytes, file.ContentType));
    }

    internal const string LfsPointerStart = "version https://git-lfs.github.com/spec/";

    internal static bool IsLfsPointer(byte[] content) => content.AsSpan().StartsWith(System.Text.Encoding.ASCII.GetBytes(LfsPointerStart));
}
