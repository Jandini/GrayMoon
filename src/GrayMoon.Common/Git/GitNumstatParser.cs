namespace GrayMoon.Common.Git;

/// <summary>Totals from <c>git diff --numstat</c> (added/deleted columns only).</summary>
public readonly record struct GitNumstatTotals(int Insertions, int Deletions);

/// <summary>
/// Pure parser for <c>git diff --numstat</c> output. Each line is
/// <c>added&lt;tab&gt;deleted&lt;tab&gt;path</c>. Binary rows use <c>-</c> and are skipped.
/// </summary>
public static class GitNumstatParser
{
    public static GitNumstatTotals Parse(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return new GitNumstatTotals(0, 0);
        }

        var totals = new GitNumstatTotals(0, 0);
        var span = output.AsSpan();
        while (!span.IsEmpty)
        {
            var newline = span.IndexOf('\n');
            ReadOnlySpan<char> line;
            if (newline < 0)
            {
                line = span;
                span = [];
            }
            else
            {
                line = span[..newline];
                span = span[(newline + 1)..];
            }

            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            totals = Add(totals, line, out _);
        }

        return totals;
    }

    /// <summary>
    /// The totals of <c>git diff --numstat -z</c>, whose paths are as they are and not quoted, without the files that
    /// <paramref name="counts"/> says no to. The row of a renamed file ends after its counts, and its two paths follow.
    /// </summary>
    public static GitNumstatTotals ParseNulTerminated(string? output, Func<string, bool> counts)
    {
        var totals = new GitNumstatTotals(0, 0);
        var fields = (output ?? string.Empty).Split('\0');
        for (var i = 0; i < fields.Length; i++)
        {
            var with = Add(totals, fields[i], out var path);
            if (path is null)
            {
                continue;
            }

            if (path.Length == 0)
            {
                if (i + 2 >= fields.Length)
                {
                    break;
                }

                i += 2;
                path = fields[i];
            }

            if (counts(path))
            {
                totals = with;
            }
        }

        return totals;
    }

    /// <summary>The totals with one row added. <paramref name="path"/> is null when it is no row.</summary>
    private static GitNumstatTotals Add(GitNumstatTotals totals, ReadOnlySpan<char> line, out string? path)
    {
        path = null;
        var firstTab = line.IndexOf('\t');
        if (firstTab <= 0)
        {
            return totals;
        }

        var rest = line[(firstTab + 1)..];
        var secondTab = rest.IndexOf('\t');
        path = secondTab < 0 ? null : rest[(secondTab + 1)..].ToString();

        // A binary file has "-" for both.
        return int.TryParse(line[..firstTab], out var added) && int.TryParse(secondTab < 0 ? rest : rest[..secondTab], out var deleted)
            ? new GitNumstatTotals(totals.Insertions + added, totals.Deletions + deleted)
            : totals;
    }
}
