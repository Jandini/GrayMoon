namespace GrayMoon.App.Components.Shared;

/// <summary>
/// The rows of a file tree: Changes, the review, Documents and the Outline of Branch Activity. Their look is
/// <c>.git-changes-tree__row</c> and its parts in <c>wwwroot/css/git-changes.css</c>.
/// </summary>
internal static class FileTree
{
    /// <summary>The height of <c>.git-changes-tree__row</c> in the CSS, for <c>Virtualize</c> and for a script that scrolls to a row that is not rendered.</summary>
    public const float RowHeightPx = 26f;

    /// <summary>Deeper rows are not moved further to the right: their names would have no room.</summary>
    private const int DeepestIndent = 12;

    /// <summary>The style of a row at <paramref name="depth"/>.</summary>
    public static string Indent(int depth) => $"padding-left: {Math.Min(depth, DeepestIndent)}rem";
}
