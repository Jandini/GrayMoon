using GrayMoon.Common;

namespace GrayMoon.Worker.Tests;

/// <summary>One process start a <see cref="PassingCommandLine"/> sees. <paramref name="List"/> is null for the string form.</summary>
internal sealed record CommandLineCall(
    string FileName, string Arguments, IReadOnlyList<string>? List, string? WorkingDirectory, TimeSpan? Timeout, TimeSpan? IdleTimeout);

/// <summary>
/// Base of the recorders in front of the real <see cref="CommandLineService"/>. It passes everything on, the environment
/// that the decorator of the Worker decided too, so a test with a recorder runs git behind the same boundary as without.
/// </summary>
internal abstract class PassingCommandLine(ICommandLineLauncher inner) : ICommandLineService, ICommandLineLauncher
{
    /// <summary>Called for each process instead of starting it; <paramref name="run"/> starts it.</summary>
    protected abstract Task<CommandLineResult> OnRunAsync(CommandLineCall call, Func<CancellationToken, Task<CommandLineResult>> run, CancellationToken cancellationToken);

    public Task<CommandLineResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, string? stdin = null,
        CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        => LaunchAsync(fileName, arguments, null, workingDirectory, stdin, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);

    public Task<CommandLineResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdinBytes = null,
        CancellationToken cancellationToken = default, bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null)
        => LaunchAsync(fileName, arguments, null, workingDirectory, stdinBytes, cancellationToken, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout);

    public Task<CommandLineResult> LaunchAsync(string fileName, string arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory,
        string? stdin, CancellationToken cancellationToken, bool streamStderrAsStdout, bool mirrorFailureOutputAsStderr, TimeSpan? timeout, TimeSpan? idleTimeout)
        => OnRunAsync(
            new CommandLineCall(fileName, arguments, null, workingDirectory, timeout, idleTimeout),
            ct => inner.LaunchAsync(fileName, arguments, environment, workingDirectory, stdin, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout),
            cancellationToken);

    public Task<CommandLineResult> LaunchAsync(string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?>? environment, string? workingDirectory,
        byte[]? stdinBytes, CancellationToken cancellationToken, bool streamStderrAsStdout, bool mirrorFailureOutputAsStderr, TimeSpan? timeout, TimeSpan? idleTimeout)
        => OnRunAsync(
            new CommandLineCall(fileName, string.Join(' ', arguments), [.. arguments], workingDirectory, timeout, idleTimeout),
            ct => inner.LaunchAsync(fileName, arguments, environment, workingDirectory, stdinBytes, ct, streamStderrAsStdout, mirrorFailureOutputAsStderr, timeout, idleTimeout),
            cancellationToken);
}
