using GrayMoon.Common;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// <c>git ls-files -z</c> names every file of a repository, separated by NUL characters: data for a parser. In the terminal and
/// the debug log it was one endless line.
/// </summary>
public sealed class GitListingOutputTests : IDisposable
{
    private readonly string _repo = TestDirectory.Create("listing-output");
    private readonly CapturingLogger<CommandLineService> _logger = new();
    private readonly CommandLineService _commandLine;

    public GitListingOutputTests()
    {
        GitScenarios.CommittedRepository(_repo);
        _commandLine = new CommandLineService(_logger, Options.Create(new ProcessExecutionOptions()));
    }

    public void Dispose() => TestDirectory.Delete(_repo);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Only_a_listing_for_a_parser_stays_out_of_the_terminal_and_the_log(bool forParser, bool joined)
    {
        string[] arguments = ["--no-optional-locks", "ls-files", .. forParser ? ["-z"] : Array.Empty<string>()];
        var shown = new List<CommandLineStreamEvent>();
        CommandLineStreamAmbient.Current.Value = e =>
        {
            lock (shown)
                shown.Add(e);
        };
        CommandLineResult result;
        try
        {
            result = joined
                ? await _commandLine.RunAsync("git", string.Join(' ', arguments), _repo)
                : await _commandLine.RunAsync("git", arguments, _repo);
        }
        finally
        {
            CommandLineStreamAmbient.Current.Value = null;
        }

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("README.md", result.Stdout);
        Assert.Contains(shown, e => e.Text.Contains("ls-files", StringComparison.Ordinal)); // That it ran is still shown.
        Assert.Equal(!forParser, shown.Any(e => e.Text.Contains("README.md", StringComparison.Ordinal)));
        Assert.Equal(!forParser, _logger.Entries.Any(e => e.Message.Contains("README.md", StringComparison.Ordinal)));
    }
}
