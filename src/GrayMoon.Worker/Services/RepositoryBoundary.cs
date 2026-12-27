namespace GrayMoon.Worker.Services;

/// <summary>What <see cref="RepositoryBoundary"/> decided for one process: how its environment differs, or why it is not started.</summary>
/// <param name="Environment">A value sets the variable, null removes it.</param>
/// <param name="Refusal">The message for the person; null when the process may start.</param>
internal sealed record BoundaryDecision(IReadOnlyDictionary<string, string?> Environment, string? Refusal = null);

/// <summary>
/// Keeps every process of the Worker inside the repository it was started in. Without a usable <c>.git</c> of its own, a
/// repository inside another one (each repository of a Workspace) would be answered for by that one: git searches upwards.
/// Git applies <c>GIT_CEILING_DIRECTORIES</c> in the process that acts, so there is no moment between a check and the
/// action, and a program that starts git hands the variable on. Both process decorators call this for every process
/// (<see cref="RepositoryAccessCommandLineService"/>, <see cref="RepositoryAccessBoundedProcessRunner"/>).
/// </summary>
/// <remarks>
/// The start folder has to be the root of a working tree: in a folder below it git finds nothing. GitVersion does not know
/// the variable; <see cref="GitService"/> looks at the commit before and after it runs.
/// </remarks>
internal static class RepositoryBoundary
{
    private const string Ceiling = "GIT_CEILING_DIRECTORIES";

    /// <summary>
    /// Variables that name a repository. Inherited by the Worker (from a git hook, a prepared terminal), they would send
    /// every repository to one place, past any ceiling. Removed, never empty: git fails on an empty <c>GIT_DIR</c>.
    /// </summary>
    private static readonly string[] RepositoryVariables =
        ["GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES"];

    private static readonly StringComparer VariableNames =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>For a process whose arguments are one string. A folder in it cannot be read reliably, so git gets none.</summary>
    public static BoundaryDecision Decide(string fileName, string? arguments, string? workingDirectory) =>
        GitAccessClassifier.IsGit(fileName) && GitAccessClassifier.Tokenize(arguments).Contains("-C", StringComparer.Ordinal)
            ? Refuse("GrayMoon did not start git: an option that names a folder is only accepted in an argument list.")
            : Decide(fileName, workingDirectory, requested: null);

    /// <param name="requested">What the caller set for this process; it is applied on top.</param>
    public static BoundaryDecision Decide(
        string fileName, IReadOnlyList<string> arguments, string? workingDirectory, IReadOnlyDictionary<string, string?>? requested = null)
    {
        // Git goes to the folder of each -C in front of the subcommand before it looks for the repository. Behind the
        // subcommand -C is an option of its own (copy detection), and for another program it is that program's.
        if (GitAccessClassifier.IsGit(fileName))
        {
            foreach (var folder in GitAccessClassifier.FolderOptions(arguments))
                workingDirectory = Path.Combine(string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory, folder);
        }

        return Decide(fileName, workingDirectory, requested);
    }

    private static BoundaryDecision Decide(string fileName, string? startFolder, IReadOnlyDictionary<string, string?>? requested)
    {
        var environment = new Dictionary<string, string?>(VariableNames);
        foreach (var name in RepositoryVariables)
            environment[name] = null;
        foreach (var (name, value) in requested ?? new Dictionary<string, string?>())
            environment[name] = value;
        if (string.IsNullOrWhiteSpace(startFolder))
            return new BoundaryDecision(environment);

        var start = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startFolder));
        var program = Path.GetFileNameWithoutExtension(fileName);
        string? targetParent;
        try
        {
            // Git compares with the real path of the folder it is in.
            targetParent = Directory.Exists(start) && Directory.ResolveLinkTarget(start, returnFinalTarget: true) is { } target
                ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(target.FullName))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse($"GrayMoon did not start {program}: {start} is a link that could not be followed. {ex.Message}");
        }

        List<string> parents = [.. new[] { Path.GetDirectoryName(start), targetParent }.OfType<string>()];

        // A root has nothing above it.
        if (parents.Count == 0)
            return new BoundaryDecision(environment);

        // The variable is a list and git knows no way to write its separator inside an entry.
        if (parents.Any(parent => parent.Contains(Path.PathSeparator)))
        {
            return Refuse($"GrayMoon did not start {program} in {start}: the path above this folder contains '{Path.PathSeparator}', "
                + "and Git cannot be kept inside a repository there. Move the Workspace to a path without it.");
        }

        // Git resolves the entries before an empty one and takes those after it as they are: a mapped drive can resolve
        // to its server path while git stays on the drive letter. Ours stands in front of the inherited value, so an empty
        // entry in there does not change how it is read.
        var inherited = environment.TryGetValue(Ceiling, out var own) ? own : Environment.GetEnvironmentVariable(Ceiling);
        environment[Ceiling] = string.Join(Path.PathSeparator,
        [
            .. parents,
            .. string.IsNullOrEmpty(inherited) ? Array.Empty<string>() : [inherited],
            "",
            OperatingSystem.IsWindows() ? parents[0].Replace('\\', '/') : parents[0],
        ]);
        return new BoundaryDecision(environment);
    }

    private static BoundaryDecision Refuse(string message) => new(new Dictionary<string, string?>(), message);
}
