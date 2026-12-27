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
    {
        var wanted = Normalize(repository);
        return [.. _starts
            .Where(start => start.TraceFolder is not null && Worktrees(start.TraceFolder).Any(tree => SamePath(Normalize(tree), wanted)))
            .Select(start => $"{Path.GetFileNameWithoutExtension(start.FileName)} {start.Arguments}")];
    }

    public void Dispose() => TestDirectory.Delete(_traces);

    private static bool SamePath(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Replace('\\', '/');

    /// <summary>Git writes one <c>def_repo</c> event with the working tree for every repository a command opens.</summary>
    private static IEnumerable<string> Worktrees(string folder)
    {
        foreach (var line in Directory.EnumerateFiles(folder).SelectMany(File.ReadLines))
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
    internal sealed record ProcessStart(string FileName, string Arguments, string? WorkingDirectory, string? TraceFolder);

    private sealed class RecordingCommandLine(ICommandLineService inner, WorkerProcesses owner) : ICommandLineService
    {
        public async Task<CommandLineResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, string? stdin = null,
            CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            var start = owner.Record(fileName, [arguments], workingDirectory);
            if (owner.AnswerInstead?.Invoke(start) is { } answer)
                return answer;
            using var trace = Trace(start);
            return await inner.RunAsync(fileName, arguments, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
        }

        public async Task<CommandLineResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdinBytes = null,
            CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
            TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        {
            var start = owner.Record(fileName, arguments, workingDirectory);
            if (owner.AnswerInstead?.Invoke(start) is { } answer)
                return answer;
            using var trace = Trace(start);
            return await inner.RunAsync(fileName, arguments, workingDirectory, stdinBytes, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);
        }

        /// <summary>Adds the trace to the variables the product set, and never replaces one of them.</summary>
        private static GitProcessEnvironmentScope Trace(ProcessStart start) =>
            new(new Dictionary<string, string>(GitProcessEnvironmentAmbient.Current.Value ?? new Dictionary<string, string>())
            {
                ["GIT_TRACE2_EVENT"] = start.TraceFolder!,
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
