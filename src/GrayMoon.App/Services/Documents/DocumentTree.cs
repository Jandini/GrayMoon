namespace GrayMoon.App.Services.Documents;

/// <summary>One visible line of the documents tree.</summary>
/// <param name="IsRepository">The folder of a repository, or a line that such a folder is joined into.</param>
public sealed record DocumentTreeRow(
    string Key,
    bool IsFolder,
    int Depth,
    string Label,
    string Path,
    bool IsExpanded,
    int DocumentCount,
    DocumentRow? Document,
    bool IsRepository = false);

/// <summary>
/// The folders that lead to a document, built in memory from the grid rows. Folders come before files, both by
/// name without regard to case, as in the Changes tree. A folder with one sub-folder and no file is shown joined
/// with it (<c>docs/architecture</c>). Building reads nothing from disk; expanding reads nothing at all.
/// </summary>
public sealed class DocumentTree
{
    private readonly Node _root = new(string.Empty, string.Empty);

    public static DocumentTree Empty { get; } = new();

    public int DocumentCount => _root.DocumentCount;

    public static DocumentTree Build(IReadOnlyList<DocumentRow> rows)
    {
        var tree = new DocumentTree();
        foreach (var row in rows)
        {
            var node = tree._root;
            node.DocumentCount++;
            if (row.Directory.Length > 0)
            {
                var start = 0;
                while (start <= row.Directory.Length)
                {
                    var slash = row.Directory.IndexOf('/', start);
                    var end = slash < 0 ? row.Directory.Length : slash;
                    var name = row.Directory[start..end];
                    node.Folders ??= new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
                    if (!node.Folders.TryGetValue(name, out var child))
                    {
                        child = new Node(name, row.Directory[..end]);
                        node.Folders.Add(name, child);
                    }

                    // The repository owns the file, so its folder is the one on the way that is as deep.
                    child.IsRepository |= row.Repository?.RelativePrefix.Length == end;
                    child.DocumentCount++;
                    node = child;
                    start = end + 1;
                }
            }

            (node.Files ??= []).Add(row);
        }

        tree._root.Sort();
        return tree;
    }

    /// <summary>The visible lines: every folder whose path is in <paramref name="expanded"/> shows its content.</summary>
    public List<DocumentTreeRow> Flatten(IReadOnlySet<string> expanded)
    {
        var rows = new List<DocumentTreeRow>();
        Append(_root, 0, expanded, rows);
        return rows;
    }

    /// <summary>The line of the document <paramref name="relativePath"/> in <paramref name="rows"/>, or -1 when it is not visible.</summary>
    public static int IndexOfDocument(IReadOnlyList<DocumentTreeRow> rows, string relativePath)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].IsFolder && string.Equals(rows[i].Path, relativePath, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// The line that shows the folder <paramref name="folderPath"/> in <paramref name="rows"/>, or -1 when it is not
    /// visible. A folder that is joined with its only sub-folder has no line of its own: its line is the joined one
    /// (<c>src</c> is shown by <c>src/app/docs</c>).
    /// </summary>
    public static int IndexOfFolder(IReadOnlyList<DocumentTreeRow> rows, string folderPath)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.IsFolder
                && row.Path.StartsWith(folderPath, StringComparison.OrdinalIgnoreCase)
                && (row.Path.Length == folderPath.Length || row.Path[folderPath.Length] == '/'))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The folder paths to expand so that <paramref name="relativePath"/> is visible.</summary>
    public static IEnumerable<string> AncestorsOf(string relativePath)
    {
        for (var slash = relativePath.IndexOf('/'); slash >= 0; slash = relativePath.IndexOf('/', slash + 1))
        {
            yield return relativePath[..slash];
        }
    }

    private static void Append(Node parent, int depth, IReadOnlySet<string> expanded, List<DocumentTreeRow> rows)
    {
        if (parent.SortedFolders is { } folders)
        {
            foreach (var folder in folders)
            {
                // Join a chain of folders that hold nothing but the next folder.
                var last = folder;
                var label = folder.Name;
                var isRepository = folder.IsRepository;
                while (last.Files is null && last.SortedFolders is { Count: 1 } only)
                {
                    last = only[0];
                    label = $"{label}/{last.Name}";
                    isRepository |= last.IsRepository;
                }

                var isExpanded = expanded.Contains(last.Path);
                rows.Add(new DocumentTreeRow($"d:{last.Path}", true, depth, label, last.Path, isExpanded, last.DocumentCount, null, isRepository));
                if (isExpanded)
                    Append(last, depth + 1, expanded, rows);
            }
        }

        if (parent.Files is { } files)
        {
            foreach (var file in files)
            {
                rows.Add(new DocumentTreeRow($"f:{file.RelativePath}", false, depth, file.Name, file.RelativePath, false, 1, file));
            }
        }
    }

    private sealed class Node(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public int DocumentCount { get; set; }
        public bool IsRepository { get; set; }
        public Dictionary<string, Node>? Folders { get; set; }
        public List<Node>? SortedFolders { get; private set; }
        public List<DocumentRow>? Files { get; set; }

        public void Sort()
        {
            // Iterative: a deep folder chain must not overflow the stack.
            var pending = new Stack<Node>();
            pending.Push(this);
            while (pending.TryPop(out var node))
            {
                node.Files?.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                if (node.Folders is null)
                    continue;
                node.SortedFolders = [.. node.Folders.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];
                foreach (var child in node.SortedFolders)
                {
                    pending.Push(child);
                }
            }
        }
    }
}
