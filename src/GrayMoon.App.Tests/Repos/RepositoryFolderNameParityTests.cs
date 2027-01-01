using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Worker.Services;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// The App and the Worker each have the rule for a repository name that is one folder. The Worker's own source is compiled
/// into this project, so a change of only one of them fails here.
/// </summary>
public sealed class RepositoryFolderNameParityTests
{
    private static readonly string[] Names =
    [
        "Api", "GrayMoon.Desktop", "my-repo_1", ".github", "Repo With Space", "[abc]", "B\u00fccher", "a..b",
        ".", "..", "...", "../Other", "..\\Other", "Org/Repo", "/etc", "\\\\server\\share", "C:", "C:\\Windows", "Repo.", "Repo ", " Repo", ". ",
    ];

    [Fact]
    public void The_App_and_the_Worker_refuse_the_same_names()
    {
        // Every ASCII and Latin-1 character at the start, in the middle and at the end, besides the names above.
        var names = Enumerable.Range(0, 256)
            .SelectMany(code => new[] { $"{(char)code}Repo", $"Re{(char)code}po", $"Repo{(char)code}" })
            .Concat(Names)
            .ToList();

        var different = names.Where(name => IsRefusedByTheApp(name) != IsRefusedByTheWorker(name)).ToList();

        Assert.Empty(different);
        Assert.Contains(names, IsRefusedByTheWorker);
        Assert.Contains(names, name => !IsRefusedByTheWorker(name));
    }

    /// <summary>The one intended difference: the Worker refuses a blank name, and the App leaves it out of the files.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void A_blank_name_is_refused_by_the_Worker_and_not_reported_by_the_App(string name) =>
        Assert.Equal((true, false), (IsRefusedByTheWorker(name), IsRefusedByTheApp(name)));

    private static bool IsRefusedByTheApp(string name) => WorkspaceDefinitionMerge.NameThatIsNoFolder([name]) is not null;

    private static bool IsRefusedByTheWorker(string name) => WorkerRepositoryPaths.GetRepositoryNameRejection(name) is not null;
}
