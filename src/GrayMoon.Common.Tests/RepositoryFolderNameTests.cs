using GrayMoon.Common.Git;

namespace GrayMoon.Common.Tests;

/// <summary>The rule that the Worker and the App share for a repository name that is used as a folder.</summary>
public sealed class RepositoryFolderNameTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../Other")]
    [InlineData("..\\Other")]
    [InlineData("/etc")]
    [InlineData("C:")]
    [InlineData("Repo.")]
    [InlineData("Repo ")]
    [InlineData(" Repo")]
    [InlineData("Re\npo")]
    [InlineData("Re*po")]
    public void A_name_that_is_not_one_folder_is_rejected(string? name) => Assert.NotNull(RepositoryFolderName.GetRejection(name));

    [Theory]
    [InlineData("GrayMoon.Desktop")]
    [InlineData("my-repo_1")]
    [InlineData(".github")]
    [InlineData("Repo With Space")]
    public void An_ordinary_name_is_accepted(string name) => Assert.Null(RepositoryFolderName.GetRejection(name));
}
