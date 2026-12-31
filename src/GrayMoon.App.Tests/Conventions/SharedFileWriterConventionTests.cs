namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// The shared files change together through <c>WriteSharedFilesAsync</c>, so the three never list different repositories.
/// Writing one dependent file alone is right only where the definition does not change; those places are listed here.
/// </summary>
public sealed class SharedFileWriterConventionTests
{
    /// <summary>File name and method, and why the file is written alone.</summary>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["WorkspaceRepositoryOperations.cs WriteManagedGitIgnoreAsync"] = "Restore and Import: the definition is the one that was cloned.",
        ["WorkspaceIncomingRepositories.cs WriteManagedGitIgnoreAsync"] = "Sync adds what the definition lists already.",
        ["WorkspaceCodeGraphActivation.cs WriteCodeGraphBuildOutputAsync"] = "A save for this computer changes the build output patterns only; the definition and the list of repositories stay.",
        ["FeatureCodeGraphService.cs WriteCodeGraphConfigAsync"] = "The CodeGraph index of a Feature needs codegraph.json before it starts.",
    };

    [Fact]
    public void One_dependent_file_is_written_alone_only_in_the_listed_places()
    {
        var calls = Directory.EnumerateFiles(ConventionSource.AppDirectory, "*.*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) is ".cs" or ".razor")
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(file => new[] { "WriteManagedGitIgnoreAsync", "WriteCodeGraphConfigAsync", "WriteCodeGraphBuildOutputAsync" }
                .SelectMany(method => Enumerable.Repeat(
                    $"{Path.GetFileName(file)} {method}",
                    File.ReadAllText(file).Split($".{method}(").Length - 1)))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(Allowed.Keys.Order(StringComparer.Ordinal), calls);
    }
}
