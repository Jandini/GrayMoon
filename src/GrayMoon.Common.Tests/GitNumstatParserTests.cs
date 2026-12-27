using GrayMoon.Common.Git;

namespace GrayMoon.Common.Tests;

public class GitNumstatParserTests
{
    [Fact]
    public void Empty_or_null_output_is_zero()
    {
        Assert.Equal(new GitNumstatTotals(0, 0), GitNumstatParser.Parse(null));
        Assert.Equal(new GitNumstatTotals(0, 0), GitNumstatParser.Parse(""));
        Assert.Equal(new GitNumstatTotals(0, 0), GitNumstatParser.Parse("\n"));
    }

    [Fact]
    public void Sums_added_and_deleted_columns()
    {
        var output = "10\t2\tsrc/a.cs\n3\t0\tsrc/b.cs\n";

        var totals = GitNumstatParser.Parse(output);

        Assert.Equal(13, totals.Insertions);
        Assert.Equal(2, totals.Deletions);
    }

    [Fact]
    public void Skips_binary_dash_rows()
    {
        var output = "1\t1\tfile.cs\n-\t-\timage.png\n";

        var totals = GitNumstatParser.Parse(output);

        Assert.Equal(1, totals.Insertions);
        Assert.Equal(1, totals.Deletions);
    }

    [Fact]
    public void Accepts_rename_paths()
    {
        var output = "4\t1\told.cs => new.cs\n";

        var totals = GitNumstatParser.Parse(output);

        Assert.Equal(4, totals.Insertions);
        Assert.Equal(1, totals.Deletions);
    }

    [Fact]
    public void Skips_malformed_lines()
    {
        var output = "not a numstat line\n5\t2\tok.cs\n";

        var totals = GitNumstatParser.Parse(output);

        Assert.Equal(5, totals.Insertions);
        Assert.Equal(2, totals.Deletions);
    }

    [Fact]
    public void Accepts_crlf_lines()
    {
        var output = "2\t3\ta.txt\r\n1\t0\tb.txt\r\n";

        var totals = GitNumstatParser.Parse(output);

        Assert.Equal(3, totals.Insertions);
        Assert.Equal(3, totals.Deletions);
    }

    [Fact]
    public void Nul_terminated_rows_are_counted_when_the_path_is_wanted()
    {
        // A tab in a name, a binary file, a renamed file (its two paths follow the counts) and a file that is not wanted.
        const string output = "1\t2\ta b\tc.txt\0-\t-\tx.bin\03\t4\t\0old/n.txt\0new/n.txt\0100\t200\tlink/s.txt\0";
        var asked = new List<string>();

        var totals = GitNumstatParser.ParseNulTerminated(output, path =>
        {
            asked.Add(path);
            return !path.StartsWith("link/", StringComparison.Ordinal);
        });

        Assert.Equal(new GitNumstatTotals(4, 6), totals);
        Assert.Equal(["a b\tc.txt", "x.bin", "new/n.txt", "link/s.txt"], asked);
        Assert.Equal(new GitNumstatTotals(0, 0), GitNumstatParser.ParseNulTerminated(null, _ => true));
        Assert.Equal(new GitNumstatTotals(0, 0), GitNumstatParser.ParseNulTerminated("1\t2\t\0cut", _ => true));
    }
}
