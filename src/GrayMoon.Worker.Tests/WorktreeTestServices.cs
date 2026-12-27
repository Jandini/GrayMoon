using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// The worktree services on real git, wired as in the Worker: every process runs behind the same folder leases a
/// removal claims. With a bare <see cref="CommandLineService"/> a process the removal starts inside the folder it has
/// claimed would work in a test and be refused in the Worker, so every test builds <see cref="GitWorktreeService"/>
/// here (<c>WorktreeServiceWiringConventionTests</c>).
/// </summary>
internal sealed class WorktreeTestServices
{
    /// <param name="inner">What starts the processes, for a recorder; it sees only the processes the leases allowed.</param>
    public WorktreeTestServices(ICommandLineLauncher? inner = null, ILogger<GitWorktreeService>? logger = null)
    {
        var commandLine = new RepositoryAccessCommandLineService(inner ?? NewCommandLine(), Access);
        CommandLine = commandLine;
        Runner = new GitProcessRunner(commandLine, Options.Create(new GitProcessOptions()), NullLogger<GitProcessRunner>.Instance);
        Reader = new GitCliRepositoryReader(Runner, NullLogger<GitCliRepositoryReader>.Instance);
        Worktrees = new GitWorktreeService(Runner, Reader, logger ?? NullLogger<GitWorktreeService>.Instance, Access);
    }

    public RepositoryAccess Access { get; } = new(NullLogger<RepositoryAccess>.Instance);

    public ICommandLineService CommandLine { get; }

    public GitProcessRunner Runner { get; }

    public GitCliRepositoryReader Reader { get; }

    public GitWorktreeService Worktrees { get; }

    public static CommandLineService NewCommandLine()
        => new(NullLogger<CommandLineService>.Instance, Options.Create(new ProcessExecutionOptions()));
}
