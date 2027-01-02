using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using Microsoft.Extensions.Options;

namespace GrayMoon.Worker.Tests.Changes;

/// <summary>
/// <c>git ls-files -z</c> and <c>git ls-tree -r -z</c> name every file of a repository, separated by NUL characters: data for a parser. In the terminal and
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
    [InlineData("ls-files", true, false)]
    [InlineData("ls-files", false, false)]
    [InlineData("ls-files", true, true)]
    [InlineData("ls-files", false, true)]
    [InlineData("ls-tree", true, false)]
    [InlineData("ls-tree", false, false)]
    [InlineData("ls-tree", true, true)]
    [InlineData("ls-tree", false, true)]
    public async Task Only_a_listing_for_a_parser_stays_out_of_the_terminal_and_the_log(string listing, bool forParser, bool joined)
    {
        string[] arguments = ["--no-optional-locks", listing, .. forParser ? ["-z"] : Array.Empty<string>(), .. listing == "ls-tree" ? ["-r", "HEAD"] : Array.Empty<string>()];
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
        Assert.Contains(shown, e => e.Text.Contains(listing, StringComparison.Ordinal)); // That it ran is still shown.
        Assert.Equal(!forParser, shown.Any(e => e.Text.Contains("README.md", StringComparison.Ordinal)));
        Assert.Equal(!forParser, _logger.Entries.Any(e => e.Message.Contains("README.md", StringComparison.Ordinal)));
    }

    /// <summary>The terminal drew each NUL as a small box. It is one event all the same: the terminal keeps only so many, and so many characters of each.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_terminal_shows_a_record_per_line_and_the_parser_gets_the_nul_characters(bool joined)
    {
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "one\n");
        File.WriteAllText(Path.Combine(_repo, "z.txt"), "one\n");
        GitConfigTestSupport.Git(_repo, "mv README.md moved.md");
        GitConfigTestSupport.Git(_repo, "add .");

        var (result, shown) = await RunAsync(["diff", "--cached", "--numstat", "-M", "-z"], joined);

        Assert.Equal("1\t0\ta.txt\0" + "0\t0\t\0README.md\0moved.md\0" + "1\t0\tz.txt\0", result.Stdout!.TrimEnd('\r', '\n'));
        Assert.Equal("1\t0\ta.txt\n0\t0\tREADME.md => moved.md\n1\t0\tz.txt", Assert.Single(shown, e => e.Kind == WorkerCommandStreamKind.Stdout).Text);
    }

    [Fact]
    public async Task The_debug_log_has_no_nul_characters_either()
    {
        var (result, shown) = await RunAsync(["config", "--local", "--name-only", "-z", "--list"], joined: false);

        Assert.Contains("user.name\0", result.Stdout);
        Assert.Contains(_logger.Entries, e => e.Message.Contains("user.name", StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains('\0'));
        Assert.DoesNotContain(shown, e => e.Text.Contains('\0'));
    }

    /// <summary>What a failed command wrote is shown again, as an error.</summary>
    [Fact]
    public void The_output_of_a_failed_command_is_shown_without_nul_characters()
    {
        var shown = new List<CommandLineStreamEvent>();
        using (new CommandLineStreamScope(shown.Add))
            CommandLineService.MirrorCombinedOutputAsStderr("-\t-\t\0old.bin\0new.bin\0" + "a\0b\0", null);

        Assert.Equal("-\t-\told.bin => new.bin\na\nb", Assert.Single(shown).Text);
    }

    private async Task<(CommandLineResult Result, List<CommandLineStreamEvent> Shown)> RunAsync(string[] arguments, bool joined)
    {
        var shown = new List<CommandLineStreamEvent>();
        using var scope = new CommandLineStreamScope(e =>
        {
            lock (shown)
                shown.Add(e);
        });
        var result = joined
            ? await _commandLine.RunAsync("git", string.Join(' ', arguments), _repo)
            : await _commandLine.RunAsync("git", arguments, _repo);
        Assert.Equal(0, result.ExitCode);
        return (result, shown);
    }
}
