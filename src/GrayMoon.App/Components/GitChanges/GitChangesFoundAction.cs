namespace GrayMoon.App.Components.GitChanges;

/// <summary>A button of a section, a repository or a folder, which takes what is below the row.</summary>
public enum GitChangesRowAction
{
    /// <summary>Stage, or Unstage of what is staged.</summary>
    Stage,
    Undo,
    CopyPaths,
}

/// <summary>What such a button takes while there is a text in the search.</summary>
/// <param name="Count">How many found files. Null while not all of them are known: no action takes a part of them.</param>
/// <param name="FoldersLeftOut">Found untracked folders that Git does not list file by file. Only their paths are copied.</param>
public readonly record struct GitChangesFoundAction(int? Count, int FoldersLeftOut = 0)
{
    /// <param name="verb">For example "Stage".</param>
    /// <param name="noun">What is counted, one of them.</param>
    public string TitleOf(string verb, string noun = "file")
    {
        if (Count is not { } count)
            return $"{verb}: the search is not complete";
        var title = $"{verb} {count} found {noun}{(count == 1 ? "" : "s")}";
        return FoldersLeftOut switch
        {
            0 => title,
            1 => $"{title}, 1 untracked folder is left out",
            _ => $"{title}, {FoldersLeftOut} untracked folders are left out",
        };
    }
}
