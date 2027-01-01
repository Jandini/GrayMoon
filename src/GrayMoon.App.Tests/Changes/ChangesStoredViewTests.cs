using GrayMoon.App.Components.Changes;

namespace GrayMoon.App.Tests.Changes;

/// <summary>S-11: what the browser keeps of one context, so that a reload shows it again.</summary>
public sealed class ChangesStoredViewTests
{
    [Theory]
    [InlineData(null, "0123abc", true, true)]
    [InlineData("4567def", null, false, false)]
    public void What_was_written_is_read_again(string? sha, string? readAt, bool isStaged, bool isShown)
    {
        var view = new ChangesStoredView(new ViewerFile(7, "src/\"a\".md", "old/a.md", isStaged, sha), readAt, isShown);

        Assert.Equal(view, ChangesStoredView.Parse(view.Serialize()));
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
