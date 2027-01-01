using GrayMoon.App.Components.Changes;

namespace GrayMoon.App.Tests.Changes;

/// <summary>S-11: what the browser keeps of one context, so that a reload shows it again.</summary>
public sealed class ChangesStoredViewTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Theory]
    [InlineData(null, Commit, true, true)]
    [InlineData(null, "", true, true)] // there was no commit yet
    [InlineData(Commit, null, false, false)]
    public void What_was_written_is_read_again(string? sha, string? readAt, bool isStaged, bool isShown)
    {
        var view = new ChangesStoredView(new ViewerFile(7, "src/\"a\".md", "old/a.md", isStaged, sha), readAt, isShown);

        Assert.Equal(view, ChangesStoredView.Parse(view.Serialize()));
    }

    /// <summary>Nobody checks these two later: the paths are checked by the Worker. The file opens, and nothing is said that is not known.</summary>
    [Theory]
    [InlineData("4567def")]
    [InlineData("--all")]
    [InlineData(" " + Commit)]
    [InlineData("g123456789012345678901234567890123456789")]
    public void A_damaged_commit_id_is_left_out_and_the_file_stays(string id)
    {
        var file = new ViewerFile(7, "src/a.md", null, false, Commit);

        Assert.Equal(new(file, null, true), ChangesStoredView.Parse(new ChangesStoredView(file, id, true).Serialize()));
        Assert.Equal(new(file with { Sha = null }, Commit, true), ChangesStoredView.Parse(new ChangesStoredView(file with { Sha = id }, Commit, true).Serialize()));
        Assert.Null(ChangesStoredView.Parse(new ChangesStoredView(file with { Sha = "" }, null, true).Serialize()).File!.Sha);
    }

    [Fact]
    public void Without_a_file_the_map_is_shown()
    {
        Assert.Equal(ChangesStoredView.Map, ChangesStoredView.Parse(ChangesStoredView.Map.Serialize()));
        Assert.Equal(ChangesStoredView.Map, ChangesStoredView.Parse("{\"isFileShown\":true}"));
    }

    /// <summary>Another version or another program wrote it.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nothing")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"file\":{\"repositoryId\":7},\"isFileShown\":true}")]
    [InlineData("{\"file\":{\"repositoryId\":0,\"path\":\"a\"},\"isFileShown\":true}")]
    [InlineData("{\"file\":\"a\"}")]
    public void What_cannot_be_read_is_the_map(string? raw) => Assert.Equal(ChangesStoredView.Map, ChangesStoredView.Parse(raw));
}
