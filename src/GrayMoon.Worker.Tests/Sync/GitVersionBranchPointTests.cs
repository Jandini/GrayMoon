using GrayMoon.Worker.Models;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Sync;

/// <summary>The sentences for a GitVersion answer that is not the one asked for say what is known and no more.</summary>
public sealed class GitVersionBranchPointTests
{
    private static readonly string Asked = new('a', 40);
    private static readonly string Answered = new('b', 40);

    [Fact]
    public void The_answer_for_another_commit_names_both_and_the_advice_has_its_condition()
    {
        var result = new GitVersionResult { Sha = Answered };

        Assert.Null(GitVersionBranchPoint.DescribeOtherCommit(new GitVersionResult { Sha = Asked }, "main", Asked));
        Assert.Equal(
            "GitVersion versioned commit bbbbbbb instead of aaaaaaa, so the version is not used.",
            GitVersionBranchPoint.DescribeOtherCommit(result, null, Asked));
        Assert.Equal(
            "GitVersion versioned commit bbbbbbb instead of aaaaaaa, so the version is not used. If the local 'main' branch does not contain it, pull main and try again.",
            GitVersionBranchPoint.DescribeOtherCommit(result, "main", Asked));
    }
}
