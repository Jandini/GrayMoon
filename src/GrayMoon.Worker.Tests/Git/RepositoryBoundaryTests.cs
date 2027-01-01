using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Git;

/// <summary>What <see cref="RepositoryBoundary"/> decides from the arguments alone. <see cref="GitBoundarySpellingTests"/> has real git.</summary>
public sealed class RepositoryBoundaryTests
{
    private const string Ceiling = "GIT_CEILING_DIRECTORIES";
    private static readonly string Root = Path.GetPathRoot(Path.GetFullPath(AppContext.BaseDirectory))!;

    private static string At(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string? First(BoundaryDecision decision) =>
        decision.Environment.GetValueOrDefault(Ceiling)?.Split(Path.PathSeparator)[0];

    [Fact]
    public void A_drive_root_has_no_boundary_and_a_folder_below_it_has_the_root()
    {
        Assert.False(RepositoryBoundary.Decide("git", ["status"], Root).Environment.ContainsKey(Ceiling));

        var value = RepositoryBoundary.Decide("git", ["status"], At("no-such-repo")).Environment[Ceiling]!;
        Assert.StartsWith(Root + Path.PathSeparator, value);
        Assert.EndsWith(Path.PathSeparator + "" + Path.PathSeparator + Root.Replace('\\', '/'), value);
    }

    [Fact]
    public void Each_folder_option_in_front_of_the_subcommand_moves_it()
    {
        string[] options = ["-C", "one", "-c", "-C=x", "--no-optional-locks", "-C", "two", "log", "-C", "three"];

        Assert.Equal(At("a", "one"), First(RepositoryBoundary.Decide("git", options, At("a"))));
        Assert.Equal(At("one"), First(RepositoryBoundary.Decide("git", ["-C", At("one", "two"), "log"], workingDirectory: null)));
        Assert.Equal(At("a"), First(RepositoryBoundary.Decide("codex", options, At("a", "b"))));
    }

    [Fact]
    public void A_boundary_the_caller_set_stays_behind_the_own_one()
    {
        var other = At("other");

        var value = RepositoryBoundary.Decide("node", [], At("a", "b"), new Dictionary<string, string?> { [Ceiling] = other }).Environment[Ceiling]!;

        Assert.Equal([At("a"), other], value.Split(Path.PathSeparator)[..2]);
    }

    [Fact]
    public void A_refusal_names_the_program_the_folder_and_the_reason()
    {
        var folder = At("a" + Path.PathSeparator + "b", "ws", "repo");

        var refusal = RepositoryBoundary.Decide("git", "status", folder).Refusal;

        Assert.StartsWith($"GrayMoon did not start git in {folder}: the path above this folder contains '{Path.PathSeparator}'", refusal);
        Assert.Null(RepositoryBoundary.Decide("git", "status", At("ws", "re" + Path.PathSeparator + "po")).Refusal);
    }
}
