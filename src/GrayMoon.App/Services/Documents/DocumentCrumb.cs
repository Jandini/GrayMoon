namespace GrayMoon.App.Services.Documents;

/// <summary>
/// One part of the breadcrumb of an open document: a folder of its path, or (the last one) the document itself.
/// </summary>
/// <param name="Label">The folder or file name.</param>
/// <param name="Path">The path from the context root down to this part, with <c>/</c> separators.</param>
/// <param name="IsDocument">True for the last part, the document.</param>
public sealed record DocumentCrumb(string Label, string Path, bool IsDocument)
{
    /// <summary>The breadcrumb of the document at <paramref name="relativePath"/>, from the context root down.</summary>
    public static IReadOnlyList<DocumentCrumb> Of(string relativePath)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var crumbs = new List<DocumentCrumb>(segments.Length);
        for (var i = 0; i < segments.Length; i++)
        {
            crumbs.Add(new DocumentCrumb(segments[i], string.Join('/', segments, 0, i + 1), i == segments.Length - 1));
        }

        return crumbs;
    }
}
