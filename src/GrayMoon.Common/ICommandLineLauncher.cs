namespace GrayMoon.Common;

/// <summary>
/// <see cref="ICommandLineService"/> with changes to the environment of one process. Only a decorator of that service uses
/// it: it decides about the environment of every process, and no caller sees the choice or can leave it out.
/// </summary>
public interface ICommandLineLauncher
{
    /// <summary>Like the overload of <see cref="ICommandLineService"/> with one argument string.</summary>
    /// <param name="environment">
    /// A value sets the variable, null removes it, for every program. The variables <see cref="CommandLineService"/> and
    /// <see cref="GitProcessEnvironmentAmbient"/> set for git come after it.
    /// </param>
    Task<CommandLineResult> LaunchAsync(
        string fileName,
        string arguments,
        IReadOnlyDictionary<string, string?>? environment,
        string? workingDirectory,
        string? stdin,
        CancellationToken cancellationToken,
        bool streamStderrAsStdout,
        bool mirrorFailureOutputAsStderr,
        TimeSpan? timeout,
        TimeSpan? idleTimeout);

    /// <summary>Like the overload of <see cref="ICommandLineService"/> with an argument list.</summary>
    /// <param name="environment">See the other overload.</param>
    Task<CommandLineResult> LaunchAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment,
        string? workingDirectory,
        byte[]? stdinBytes,
        CancellationToken cancellationToken,
        bool streamStderrAsStdout,
        bool mirrorFailureOutputAsStderr,
        TimeSpan? timeout,
        TimeSpan? idleTimeout);
}
