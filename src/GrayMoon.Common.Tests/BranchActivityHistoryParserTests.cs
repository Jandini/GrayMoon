using GrayMoon.Common.Git;

namespace GrayMoon.Common.Tests;

public class BranchActivityHistoryParserTests
{
    private static readonly string Base = new('1', 40), First = new('2', 40), Second = new('3', 40), Old = new('4', 40), New = new('5', 40), Zero = new('0', 40);
    private static string Header(string sha, string? parent, string subject) => $"\0{sha}\0{parent}\0{1735689630}\0Fixture\0{subject}\0";
    [Fact]
    public void Parses_nul_paths_rename_and_empty_commit()
    {
        var raw = Header(First, Base, "rename") + $"\n:100644 100644 {Old} {Old} R100\0src/old\nname.cs\0src/new\tname.cs\0" + Header(Second, First, "");
        var result = BranchActivityHistoryParser.Parse("r", "Repo", Base, Second, raw);
        Assert.Equal(2, result.Commits.Length);
        Assert.Empty(result.Commits[1].Changes);
        var change = Assert.Single(result.Commits[0].Changes);
        Assert.Equal("src/old\nname.cs", change.OldPath);
        Assert.Equal("src/new\tname.cs", change.Path);
        Assert.Equal("src/old\nname.cs", Assert.Single(result.Baseline).Path);
    }
    [Fact]
    public void Empty_tree_root_derives_no_baseline_paths()
    {
        var raw = Header(First, null, "root") + $"\n:000000 100644 {Zero} {New} A\0root.cs\0";
        var result = BranchActivityHistoryParser.Parse("r", "Repo", null, First, raw);
        Assert.Empty(result.Baseline);
        Assert.Null(result.Commits[0].Parent);
    }
    [Fact]
    public void Rejects_discontinuous_history_and_truncated_stream()
    {
        Assert.Throws<InvalidDataException>(() => BranchActivityHistoryParser.Parse("r", "Repo", Base, Second, Header(First, Base, "first") + Header(Second, Base, "second")));
        Assert.Throws<InvalidDataException>(() => BranchActivityHistoryParser.Parse("r", "Repo", Base, First, Header(First, Base, "first")[..^1]));
        Assert.Throws<InvalidDataException>(() => BranchActivityHistoryParser.Parse("r", "Repo", Base, Second, Header(First, Base, "first")));
    }
    [Fact]
    public void Zero_commit_range_requires_matching_revision()
    {
        Assert.Empty(BranchActivityHistoryParser.Parse("r", "Repo", Base, Base, "").Commits);
        Assert.Throws<InvalidDataException>(() => BranchActivityHistoryParser.Parse("r", "Repo", Base, First, ""));
    }
}
