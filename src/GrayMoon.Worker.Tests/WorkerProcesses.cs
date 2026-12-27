using System.Collections.Concurrent;
using System.Text.Json;
using GrayMoon.Common;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// The two process runners of the Worker as <c>RunCommandHandler</c> registers them: both behind their
/// <see cref="IRepositoryAccess"/> decorator. A recorder sits right in front of the real runner, so it sees each
/// process as it is started, and has git itself write down which working tree it opened.
/// </summary>
internal sealed class WorkerProcesses : IDisposable
{
    private readonly string _traces = TestDirectory.Create("trace");
    private readonly ConcurrentQueue<ProcessStart> _starts = new();

    public WorkerProcesses(IRepositoryAccess? access = null)
    {
        Access = access ?? new RepositoryAccess(NullLogger<RepositoryAccess>.Instance);
        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
        CommandLine = new RepositoryAccessCommandLineService(new RecordingCommandLine(commandLine, this), Access);
        Bounded = new RepositoryAccessBoundedProcessRunner(
            new RecordingBoundedRunner(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance), this), Access);
    }

    public IRepositoryAccess Access { get; }

    public ICommandLineService CommandLine { get; }

    public IBoundedProcessRunner Bounded { get; }

    /// <summary>Every process started so far, in start order.</summary>
    public IReadOnlyList<ProcessStart> Starts => [.. _starts];

    /// <summary>Runs before each process is started, with its arguments.</summary>
    public Action<ProcessStart>? BeforeStart { get; set; }

    /// <summary>
    /// Answers a process instead of starting it, for a failure real git cannot be made to give (a timeout). Null starts it.
    /// </summary>
    public Func<ProcessStart, CommandLineResult?>? AnswerInstead { get; set; }

    /// <summary>The processes that opened the working tree <paramref name="repository"/>, by git's own account.</summary>
    public IReadOnlyList<string> Opened(string repository)
        => [.. _starts
            .Where(start => Opened(start, repository))
            .Select(start => $"{Path.GetFileNameWithoutExtension(start.FileName)} {start.Arguments}")];

    /// <summary>True when <paramref name="start"/>, or a git it started, opened <paramref name="repository"/>.</summary>
    public static bool Opened(ProcessStart start, string repository)
    {
        var wanted = Normalize(repository);
        return Worktrees(start.TraceFolder).Any(tree => SamePath(Normalize(tree), wanted));
    }

    public void Dispose() => TestDirectory.Delete(_traces);

    private static bool SamePath(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Replace('\\', '/');
        // The administrative share of this computer is the same folder as the drive.
        const string local = "//localhost/";
        return full.StartsWith(local, StringComparison.OrdinalIgnoreCase) && full.Length > local.Length + 2 && full[local.Length + 1] == '$'
            ? full[local.Length] + ":" + full[(local.Length + 2)..]
            : full;
    }

    /// <summary>A program that git started can still have its trace open when the command has its answer.</summary>
    private static IEnumerable<string> ReadLines(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    /// <summary>Git writes one <c>def_repo</c> event with the working tree for every repository a command opens.</summary>
    private static IEnumerable<string> Worktrees(string folder)
    {
        foreach (var line in Directory.EnumerateFiles(folder).SelectMany(ReadLines))
        {
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.GetProperty("event").GetString() == "def_repo"
                && json.RootElement.TryGetProperty("worktree", out var worktree))
            {
                yield return worktree.GetString()!;
            }
        }
    }

    private ProcessStart Record(string fileName, IReadOnlyList<string> arguments, string? workingDirectory)
    {
        var trace = Path.Combine(_traces, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(trace);
        var start = new ProcessStart(fileName, string.Join(' ', arguments), workingDirectory, trace);
        _starts.Enqueue(start);
        BeforeStart?.Invoke(start);
        return start;
    }

    /// <summary>One process start. <paramref name="TraceFolder"/> holds what git and its child processes reported.</summary>
    internal sealed record ProcessStart(string FileName, string Arguments, string? WorkingDirectory, string TraceFolder);

    private sealed class RecordingCommandLine(ICommandLineLauncher inner, WorkerProcesses owner) : PassingCommandLine(inner)
    {
        protected override async Task<CommandLineResult> OnRunAsync(CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken)
        {
            var start = owner.Record(call.FileName, [call.Arguments], call.WorkingDirectory);
            if (owner.AnswerInstead?.Invoke(start) is { } answer)
                return answer;
            using var trace = Trace(start);
            return await run(cancellationToken);
        }

        /// <summary>Adds the trace to the variables the product set, and never replaces one of them.</summary>
        private static GitProcessEnvironmentScope Trace(ProcessStart start) =>
            new(new Dictionary<string, string>(GitProcessEnvironmentAmbient.Current.Value ?? new Dictionary<string, string>())
            {
                ["GIT_TRACE2_EVENT"] = start.TraceFolder,
            });
    }

    private sealed class RecordingBoundedRunner(IBoundedProcessRunner inner, WorkerProcesses owner) : IBoundedProcessRunner
    {
        public Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        {
            var start = owner.Record(request.FileName, request.Arguments, request.WorkingDirectory);
            var environment = new Dictionary<string, string?>(request.Environment ?? new Dictionary<string, string?>())
            {
                ["GIT_TRACE2_EVENT"] = start.TraceFolder,
            };
            return inner.RunAsync(request with { Environment = environment }, cancellationToken);
        }
    }
}
