using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Marks the differences between two rendered markdown documents with <c>ins</c> and <c>del</c>.
/// It works on the parsed documents, so the result is always well formed. Blocks (paragraphs, headings, list items,
/// table rows) are aligned first, and words are compared only inside two blocks of the same kind that share enough of
/// them; any other block is shown whole, as deleted or as inserted, so text of unrelated blocks is never mixed.
/// A <c>pre</c> block (code, Mermaid) is never compared word by word.
/// </summary>
internal static partial class MarkdownHtmlDiff
{
    /// <summary>Two blocks are the same block edited when they share at least this part of their words.</summary>
    private const double MinSimilarity = 0.35;

    /// <summary>Above this many word comparisons in one block, the block is shown as replaced.</summary>
    private const long MaxWordComparisons = 4_000_000;

    private const string InlineRun = "#inline";

    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "caption", "center", "col", "colgroup", "dd", "details", "dialog",
        "div", "dl", "dt", "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "li",
        "main", "nav", "ol", "p", "pre", "section", "summary", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul",
    };

    public static string Diff(string oldHtml, string newHtml)
    {
        var parser = new HtmlParser();
        var oldBody = parser.ParseDocument("<body>" + oldHtml).Body!;
        var target = parser.ParseDocument("<body></body>");
        var newBody = parser.ParseDocument("<body>" + newHtml).Body!;
        DiffChildren(oldBody, newBody, target.Body!);
        return target.Body!.InnerHtml;
    }

    /// <summary>A block element, or a run of inline nodes that stands between blocks.</summary>
    private sealed class Unit(string name, IReadOnlyList<INode> nodes)
    {
        public string Name { get; } = name;
        public IReadOnlyList<INode> Nodes { get; } = nodes;
        public IElement? Element => Name == InlineRun ? null : (IElement)Nodes[0];
        public string Html { get; } = string.Concat(nodes.Select(n => n is IElement e ? e.OuterHtml : n.TextContent));
        public IReadOnlyDictionary<string, int> Words { get; } = CountWords(nodes);
    }

    private static void DiffChildren(IElement oldParent, IElement newParent, IElement target)
    {
        if (!HasBlockChild(oldParent) && !HasBlockChild(newParent))
        {
            DiffInline(oldParent.ChildNodes.ToList(), newParent.ChildNodes.ToList(), target);
            return;
        }

        var oldUnits = SplitIntoUnits(oldParent);
        var newUnits = SplitIntoUnits(newParent);

        // Cells of a row that kept its column count are compared column by column, so the table keeps its shape.
        var byPosition = newParent.LocalName == "tr" && oldUnits.Count == newUnits.Count;
        var pairs = byPosition
            ? Enumerable.Range(0, oldUnits.Count).Select(i => (Old: i, New: i)).ToList()
            : Align(oldUnits, newUnits);

        var nextOld = 0;
        var nextNew = 0;
        foreach (var (oldIndex, newIndex) in pairs.Append((Old: oldUnits.Count, New: newUnits.Count)))
        {
            var replaced = oldIndex > nextOld && newIndex > nextNew;
            for (; nextOld < oldIndex; nextOld++)
                AppendMarked(oldUnits[nextOld], target, "del", replaced ? "diffmod" : "diffdel");
            for (; nextNew < newIndex; nextNew++)
                AppendMarked(newUnits[nextNew], target, "ins", replaced ? "diffmod" : "diffins");

            if (oldIndex == oldUnits.Count)
                break;

            AppendPair(oldUnits[oldIndex], newUnits[newIndex], target);
            nextOld = oldIndex + 1;
            nextNew = newIndex + 1;
        }
    }

    private static void AppendPair(Unit oldUnit, Unit newUnit, IElement target)
    {
        if (oldUnit.Html == newUnit.Html)
        {
            foreach (var node in newUnit.Nodes)
                Append(target, node, deep: true);
            return;
        }

        if (newUnit.Element is not { } newElement)
        {
            DiffInline(oldUnit.Nodes, newUnit.Nodes, target);
            return;
        }

        if (newElement.LocalName == "pre" || oldUnit.Element!.LocalName != newElement.LocalName)
        {
            AppendMarked(oldUnit, target, "del", "diffmod");
            AppendMarked(newUnit, target, "ins", "diffmod");
            return;
        }

        var copy = (IElement)Append(target, newElement, deep: false);
        DiffChildren(oldUnit.Element, newElement, copy);
    }

    /// <summary>
    /// The pairs of units that are the same block, unchanged or edited, in document order: the order-preserving
    /// pairing with the most shared words.
    /// </summary>
    private static List<(int Old, int New)> Align(IReadOnlyList<Unit> oldUnits, IReadOnlyList<Unit> newUnits)
    {
        var scores = new double[oldUnits.Count, newUnits.Count];
        var best = new double[oldUnits.Count + 1, newUnits.Count + 1];
        for (var i = oldUnits.Count - 1; i >= 0; i--)
        {
            for (var j = newUnits.Count - 1; j >= 0; j--)
            {
                scores[i, j] = Score(oldUnits[i], newUnits[j]);
                var value = Math.Max(best[i + 1, j], best[i, j + 1]);
                if (scores[i, j] > 0)
                    value = Math.Max(value, best[i + 1, j + 1] + scores[i, j]);
                best[i, j] = value;
            }
        }

        var pairs = new List<(int, int)>();
        for (int i = 0, j = 0; i < oldUnits.Count && j < newUnits.Count;)
        {
            if (scores[i, j] > 0 && best[i, j] == best[i + 1, j + 1] + scores[i, j])
                pairs.Add((i++, j++));
            else if (best[i, j] == best[i + 1, j])
                i++;
            else
                j++;
        }

        return pairs;
    }

    private static double Score(Unit oldUnit, Unit newUnit)
    {
        if (oldUnit.Name != newUnit.Name)
            return 0;

        var words = newUnit.Words.Values.Sum();
        // An unchanged block outweighs an edited one of the same size.
        if (oldUnit.Html == newUnit.Html)
            return 2 * (words + 1);

        var total = words + oldUnit.Words.Values.Sum();
        if (total == 0)
            return 0;

        var shared = oldUnit.Words.Sum(w => Math.Min(w.Value, newUnit.Words.GetValueOrDefault(w.Key)));
        var similarity = 2.0 * shared / total;
        return similarity >= MinSimilarity ? similarity * (words + 1) : 0;
    }

    private static List<Unit> SplitIntoUnits(IElement parent)
    {
        var units = new List<Unit>();
        var run = new List<INode>();
        foreach (var node in parent.ChildNodes)
        {
            if (node is IElement element && BlockTags.Contains(element.LocalName))
            {
                Flush();
                units.Add(new Unit(element.LocalName, [element]));
            }
            else if (node is not IComment)
            {
                run.Add(node);
            }
        }

        Flush();
        return units;

        void Flush()
        {
            // White space between two blocks is layout, not content.
            if (run.Any(n => n is IElement || !string.IsNullOrWhiteSpace(n.TextContent)))
                units.Add(new Unit(InlineRun, run.ToList()));
            run.Clear();
        }
    }

    private static bool HasBlockChild(IElement element)
        => element.Children.Any(c => BlockTags.Contains(c.LocalName));

    /// <summary>Appends a unit that exists on one side only, with all of its text inside <paramref name="tag"/>.</summary>
    private static void AppendMarked(Unit unit, IElement target, string tag, string cssClass)
    {
        if (unit.Element is not { } element)
        {
            var wrapper = CreateMark(target, tag, cssClass);
            foreach (var node in unit.Nodes)
                Append(wrapper, node, deep: true);
            return;
        }

        // A code block, a rule and column definitions are marked from outside; they have no text of their own to mark.
        if (element.LocalName is "pre" or "hr")
        {
            Append(CreateMark(target, tag, cssClass), element, deep: true);
            return;
        }

        if (element.LocalName is "colgroup" or "col")
        {
            if (tag == "ins")
                Append(target, element, deep: true);
            return;
        }

        var copy = (IElement)Append(target, element, deep: false);
        if (HasBlockChild(element))
        {
            foreach (var child in SplitIntoUnits(element))
                AppendMarked(child, copy, tag, cssClass);
        }
        else if (element.HasChildNodes)
        {
            var wrapper = CreateMark(copy, tag, cssClass);
            foreach (var node in element.ChildNodes)
                Append(wrapper, node, deep: true);
        }
    }

    private static IElement CreateMark(IElement parent, string tag, string cssClass)
    {
        var mark = parent.Owner!.CreateElement(tag);
        mark.ClassName = cssClass;
        parent.AppendChild(mark);
        return mark;
    }

    private static INode Append(IElement parent, INode node, bool deep)
    {
        var copy = parent.Owner!.Import(node, deep);
        parent.AppendChild(copy);
        return copy;
    }

    /// <summary>A word, a space, a punctuation mark or a childless element, with the elements it stands in.</summary>
    private sealed record Token(string Text, INode? Atom, IReadOnlyList<IElement> Path, string Key)
    {
        public bool IsSpace => Atom == null && string.IsNullOrWhiteSpace(Text);
    }

    private enum Change
    {
        None,
        Deleted,
        Inserted,
    }

    private static void DiffInline(IReadOnlyList<INode> oldNodes, IReadOnlyList<INode> newNodes, IElement target)
    {
        var oldTokens = Tokenize(oldNodes);
        var newTokens = Tokenize(newNodes);
        Write(CompareTokens(oldTokens, newTokens), target);
    }

    private static List<(Change Change, Token Token)> CompareTokens(List<Token> oldTokens, List<Token> newTokens)
    {
        var result = new List<(Change, Token)>();
        var start = 0;
        while (start < oldTokens.Count && start < newTokens.Count && oldTokens[start].Key == newTokens[start].Key)
            start++;

        var end = 0;
        while (end < oldTokens.Count - start && end < newTokens.Count - start
               && oldTokens[^(end + 1)].Key == newTokens[^(end + 1)].Key)
            end++;

        for (var k = 0; k < start; k++)
            result.Add((Change.None, newTokens[k]));

        var n = oldTokens.Count - start - end;
        var m = newTokens.Count - start - end;
        var common = new List<(int Old, int New)>();
        if (n > 0 && m > 0 && (long)n * m <= MaxWordComparisons)
        {
            var length = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
            {
                for (var j = m - 1; j >= 0; j--)
                {
                    length[i, j] = oldTokens[start + i].Key == newTokens[start + j].Key
                        ? length[i + 1, j + 1] + 1
                        : Math.Max(length[i + 1, j], length[i, j + 1]);
                }
            }

            for (int i = 0, j = 0; i < n && j < m;)
            {
                if (oldTokens[start + i].Key == newTokens[start + j].Key)
                    common.Add((i++, j++));
                else if (length[i + 1, j] >= length[i, j + 1])
                    i++;
                else
                    j++;
            }

            // A space that two rewritten passages happen to share would cut each of them into single words.
            common.RemoveAll(pair => newTokens[start + pair.New].IsSpace
                && !(IsCommon(pair.Old - 1, pair.New - 1) && IsCommon(pair.Old + 1, pair.New + 1)));

            bool IsCommon(int i, int j)
                => (i < 0 && j < 0) || (i >= n && j >= m)
                    || (i >= 0 && j >= 0 && i < n && j < m && oldTokens[start + i].Key == newTokens[start + j].Key);
        }

        var nextOld = 0;
        var nextNew = 0;
        foreach (var (i, j) in common.Append((n, m)))
        {
            for (; nextOld < i; nextOld++)
                result.Add((Change.Deleted, oldTokens[start + nextOld]));
            for (; nextNew < j; nextNew++)
                result.Add((Change.Inserted, newTokens[start + nextNew]));

            if (i == n)
                break;

            result.Add((Change.None, newTokens[start + j]));
            nextOld = i + 1;
            nextNew = j + 1;
        }

        for (var k = newTokens.Count - end; k < newTokens.Count; k++)
            result.Add((Change.None, newTokens[k]));

        return result;
    }

    /// <summary>Rebuilds the formatting around the tokens, with <c>del</c> and <c>ins</c> inside it.</summary>
    private static void Write(List<(Change Change, Token Token)> tokens, IElement target)
    {
        var open = new List<(string Signature, IElement Element)>();
        IElement? mark = null;
        var markChange = Change.None;

        for (var index = 0; index < tokens.Count; index++)
        {
            var (change, token) = tokens[index];
            var depth = 0;
            while (depth < open.Count && depth < token.Path.Count && open[depth].Signature == Signature(token.Path[depth]))
                depth++;

            if (depth < open.Count || depth < token.Path.Count)
            {
                open.RemoveRange(depth, open.Count - depth);
                mark = null;
                for (; depth < token.Path.Count; depth++)
                {
                    var parent = open.Count == 0 ? target : open[^1].Element;
                    open.Add((Signature(token.Path[depth]), (IElement)Append(parent, token.Path[depth], deep: false)));
                }
            }

            var container = open.Count == 0 ? target : open[^1].Element;
            if (change == Change.None)
            {
                mark = null;
            }
            else if (mark == null || markChange != change)
            {
                var tag = change == Change.Deleted ? "del" : "ins";
                mark = CreateMark(container, tag, IsReplacement(tokens, index) ? "diffmod" : "diff" + tag);
                markChange = change;
            }

            var into = mark ?? container;
            if (token.Atom != null)
                Append(into, token.Atom, deep: true);
            else if (into.LastChild is IText text)
                text.TextContent += token.Text;
            else
                into.AppendChild(into.Owner!.CreateTextNode(token.Text));
        }
    }

    /// <summary>True when the run of changes around <paramref name="index"/> both removes and adds.</summary>
    private static bool IsReplacement(List<(Change Change, Token Token)> tokens, int index)
    {
        var other = tokens[index].Change == Change.Deleted ? Change.Inserted : Change.Deleted;
        for (var i = index; i >= 0 && tokens[i].Change != Change.None; i--)
        {
            if (tokens[i].Change == other)
                return true;
        }

        for (var i = index; i < tokens.Count && tokens[i].Change != Change.None; i++)
        {
            if (tokens[i].Change == other)
                return true;
        }

        return false;
    }

    private static List<Token> Tokenize(IReadOnlyList<INode> nodes)
    {
        var tokens = new List<Token>();
        foreach (var node in nodes)
            Visit(node, []);
        return tokens;

        void Visit(INode node, IReadOnlyList<IElement> path)
        {
            var formatting = string.Concat(path.Select(Signature));
            if (node is IText text)
            {
                foreach (Match match in TokenRegex().Matches(text.Data))
                    tokens.Add(new Token(match.Value, null, path, match.Value + "\u0001" + formatting));
            }
            else if (node is IElement element)
            {
                if (element.LocalName == "pre" || !element.HasChildNodes)
                {
                    tokens.Add(new Token("", element, path, element.OuterHtml + "\u0001" + formatting));
                    return;
                }

                var inner = path.Append(element).ToList();
                foreach (var child in element.ChildNodes)
                    Visit(child, inner);
            }
        }
    }

    /// <summary>The element's tag and attributes: what two pieces of text must share to sit in one element.</summary>
    private static string Signature(IElement element)
        => "<" + element.LocalName + string.Concat(element.Attributes.Select(a => $" {a.Name}=\"{a.Value}\"")) + ">";

    private static Dictionary<string, int> CountWords(IReadOnlyList<INode> nodes)
    {
        var words = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            foreach (Match match in WordRegex().Matches(node.TextContent))
                words[match.Value] = words.GetValueOrDefault(match.Value) + 1;
        }

        return words;
    }

    [GeneratedRegex(@"\s+|\w+|[^\s\w]")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordRegex();
}
