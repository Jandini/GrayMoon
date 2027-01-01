using System.Text;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Repos;

/// <summary>
/// The reader against output recorded from the real CLI (<see cref="CodeGraphLiveTests"/>). Output that
/// could not be recorded (another version, a damaged answer) is a recorded one with one value changed.
/// </summary>
public sealed class CodeGraphSymbolReaderTests : IDisposable
{
    private readonly CodeGraphSample _sample = new();
    private readonly FakeCodeGraph _cli;
    private readonly CapturingLogger<CodeGraphSymbolReader> _log = new();
    private string? _executable = "codegraph";

    public CodeGraphSymbolReaderTests()
    {
        _sample.PretendIndexed();
        _cli = new FakeCodeGraph { Status = _sample.Recorded("status-current.json") };
    }

    public void Dispose() => _sample.Dispose();

    private CodeGraphSymbolReader Reader(IBoundedProcessRunner? processes = null, TimeSpan? budget = null)
    {
        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Microsoft.Extensions.Options.Options.Create(new ProcessExecutionOptions()));
        var cli = new CodeGraphCli(commandLine, new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<CodeGraphCli>.Instance)
        {
            ExecutableResolver = () => _executable,
        };
        return new CodeGraphSymbolReader(cli, processes ?? _cli, _log) { TimeBudget = budget ?? TimeSpan.FromSeconds(60) };
    }

    private Task<CodeSymbolAnswer> SearchAsync(string? text = "Cart") => Reader().SearchAsync(_sample.Root, text, CancellationToken.None);

    // ---- What there is to read ----

    [Fact]
    public async Task Without_the_cli_nothing_is_started()
    {
        _executable = null;

        Assert.Equal(CodeSymbolOutcome.NotInstalled, (await SearchAsync()).Outcome);
        Assert.Empty(_cli.Requests);
    }

    [Fact]
    public async Task Without_an_index_nothing_is_started()
    {
        Directory.Delete(Path.Combine(_sample.Root, ".codegraph"), recursive: true);

        Assert.Equal(CodeSymbolOutcome.NotIndexed, (await SearchAsync()).Outcome);
        Assert.Empty(_cli.Requests);
    }

    [Theory]
    [InlineData("status-no-index.json")]
    // The CLI walks up to the index of the main checkout, which describes other files.
    [InlineData("status-other-worktree.json")]
    public async Task An_index_the_cli_does_not_find_or_of_another_worktree_is_no_index(string status)
    {
        _cli.Status = _sample.Recorded(status);

        Assert.Equal(CodeSymbolOutcome.NotIndexed, (await SearchAsync()).Outcome);
        Assert.Equal("status", Assert.Single(_cli.Requests).Arguments[0]);
    }

    [Fact]
    public async Task An_index_of_a_folder_above_is_no_index()
    {
        // Without git the CLI cannot say "another worktree"; the folder it reports is then the only sign.
        _cli.Status = _sample.Recorded("status-other-worktree-without-git.json").Replace(
            CodeGraphSample.JsonRoot(_sample.Root), CodeGraphSample.JsonRoot(Path.GetDirectoryName(_sample.Root)!));

        Assert.Equal(CodeSymbolOutcome.NotIndexed, (await SearchAsync()).Outcome);
    }

    [Fact]
    public async Task An_index_run_that_is_not_over_is_reported()
    {
        _cli.Status = _sample.Recorded("status-current.json").Replace("\"state\":\"complete\"", "\"state\":\"indexing\"");

        Assert.Equal(CodeSymbolOutcome.Indexing, (await SearchAsync()).Outcome);
    }

    [Theory]
    [InlineData("1.6.1")]
    [InlineData("1.7.0")]
    [InlineData("2.0.0")]
    public async Task A_version_without_a_recording_is_not_supported(string version)
    {
        // Another version can also have another format, so nothing but the version is needed to say so.
        _cli.Status = $$"""{"version":"{{version}}"}""";

        Assert.Equal(CodeSymbolOutcome.UnsupportedVersion, (await SearchAsync()).Outcome);
        Assert.Single(_cli.Requests);
    }

    // ---- Answers ----

    [Fact]
    public async Task Search_gives_symbols_and_not_files()
    {
        _cli.Answer = _sample.Recorded("search.json");

        var answer = await SearchAsync();

        Assert.Equal((CodeSymbolOutcome.Ok, false), (answer.Outcome, answer.IsTruncated));
        Assert.Equal(new CodeSymbol { Name = "Cart", Kind = "class", Path = "shop/src/Cart.cs", Line = 3 }, answer.Symbols![0]);
        Assert.DoesNotContain(answer.Symbols, s => s.Kind is "file" or "namespace");
        Assert.Equal(["query", "--json", "-l", "201", "--", "Cart"], _cli.LastQuestion.Arguments);
    }

    [Fact]
    public async Task A_search_without_a_hit_is_an_answer()
    {
        _cli.Answer = _sample.Recorded("search-none.json");

        var answer = await SearchAsync();

        Assert.Equal(CodeSymbolOutcome.Ok, answer.Outcome);
        Assert.Empty(answer.Symbols!);
    }

    // ---- What CodeGraph may do ----

    [Fact]
    public async Task Every_call_hides_git_and_forbids_downloads_and_programs_of_the_workspace()
    {
        _cli.Answer = _sample.Recorded("search.json");

        await SearchAsync();

        Assert.Equal(["status", "query"], _cli.Requests.Select(r => r.Arguments[0]));
        Assert.All(_cli.Requests, request =>
        {
            // A cloned repository decides what the folders of the Workspace hold, so none of them can hide git.
            var gitDir = request.Environment!["GIT_DIR"]!;
            Assert.True(File.Exists(gitDir));
            Assert.False(gitDir.StartsWith(_sample.Root, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("1", request.Environment["CODEGRAPH_NO_DOWNLOAD"]);
            // Held here too: a shell that sets this itself hides the difference from the test with a planted program.
            Assert.Equal("1", request.Environment["NoDefaultCurrentDirectoryInExePath"]);
        });
    }

    // ---- Limits and failures ----

    [Fact]
    public async Task A_large_result_is_cut_and_says_so()
    {
        var hit = _sample.Recorded("search.json").Trim()[1..^1];
        var node = hit[..(hit.IndexOf("\"score\"", StringComparison.Ordinal))] + "\"score\": 1}";
        _cli.Answer = "[" + string.Join(',', Enumerable.Repeat(node, CodeGraphSymbolReader.MaxSymbols + 1)) + "]";
        var cut = await SearchAsync();
        _cli.Answer = "[" + string.Join(',', Enumerable.Repeat(node, CodeGraphSymbolReader.MaxSymbols)) + "]";
        var whole = await SearchAsync();

        Assert.Equal((CodeGraphSymbolReader.MaxSymbols, true), (cut.Symbols!.Count, cut.IsTruncated));
        Assert.Equal((CodeGraphSymbolReader.MaxSymbols, false), (whole.Symbols!.Count, whole.IsTruncated));
    }

    public static TheoryData<string, BoundedProcessResult> Failures => new()
    {
        { "exit code", new BoundedProcessResult(1, [], false, "secret name in stderr", false, null) },
        { "did not start", new BoundedProcessResult(-1, [], false, "", false, "not found") },
        { "timed out", new BoundedProcessResult(-1, "[]"u8.ToArray(), false, "", true, null) },
        { "too much output", new BoundedProcessResult(-1, "[]"u8.ToArray(), true, "", false, null) },
        { "no output", new BoundedProcessResult(0, [], false, "", false, null) },
        { "not JSON", new BoundedProcessResult(0, "Something else"u8.ToArray(), false, "", false, null) },
        { "half of the JSON", new BoundedProcessResult(0, "[{\"node\":"u8.ToArray(), false, "", false, null) },
        { "other JSON", new BoundedProcessResult(0, "{\"hits\":[]}"u8.ToArray(), false, "", false, null) },
        { "a missing value", new BoundedProcessResult(0, "[{\"node\":{\"name\":\"Cart\"}}]"u8.ToArray(), false, "", false, null) },
        { "a null value", new BoundedProcessResult(0, "[{\"node\":{\"name\":null,\"kind\":\"class\",\"filePath\":\"a\",\"startLine\":1}}]"u8.ToArray(), false, "", false, null) },
    };

    [Theory]
    [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
    public async Task A_failure_is_never_an_empty_answer_and_is_logged_without_the_question(string reason, BoundedProcessResult result)
    {
        _cli.AnswerResult = result;

        var query = await SearchAsync("SecretName");
        _cli.StatusResult = result;
        var status = await SearchAsync("SecretName");

        Assert.All([query, status], answer =>
        {
            Assert.True(answer.Outcome == CodeSymbolOutcome.Failed, reason);
            Assert.Null(answer.Symbols);
            Assert.NotNull(answer.Error);
            Assert.DoesNotContain("secret", answer.Error, StringComparison.OrdinalIgnoreCase);
        });
        var entries = _log.Entries.ToList();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.DoesNotContain("secret", entry.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_sample.Root, entry.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task The_time_budget_covers_all_processes_together()
    {
        _cli.Delay = TimeSpan.FromMilliseconds(300);
        _cli.Answer = _sample.Recorded("search.json");

        var answer = await Reader(budget: TimeSpan.FromMilliseconds(200))
            .SearchAsync(_sample.Root, "Cart", CancellationToken.None);

        Assert.Equal(CodeSymbolOutcome.Failed, answer.Outcome);
        Assert.Single(_cli.Requests);
        Assert.True(_cli.Requests[0].Timeout <= TimeSpan.FromMilliseconds(200));

        // What is left for the question is less than the whole.
        _cli.Delay = TimeSpan.FromMilliseconds(50);
        await Reader(budget: TimeSpan.FromSeconds(10)).SearchAsync(_sample.Root, "Cart", CancellationToken.None);
        Assert.True(_cli.LastQuestion.Timeout < TimeSpan.FromSeconds(9.99));
    }

    // ---- What reaches cmd.exe ----

    [Theory]
    [InlineData("a&calc")]
    [InlineData("a|b")]
    [InlineData("a>b")]
    [InlineData("a<b")]
    [InlineData("%PATH%")]
    [InlineData("a^b")]
    [InlineData("a\"b")]
    [InlineData("\"a b\"")]
    [InlineData("a'b")]
    [InlineData("a`b")]
    [InlineData("(a)")]
    [InlineData("!a!")]
    [InlineData("a;b")]
    [InlineData("a=b")]
    [InlineData("a\\")]
    [InlineData("a\nb")]
    [InlineData("a\n")]
    [InlineData("a\0b")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    // CodeGraph would take these as filters and drop hits without saying so.
    [InlineData("path:src Cart")]
    [InlineData("Cart Kind:class")]
    public async Task A_text_that_is_not_safe_or_not_a_name_starts_nothing(string? text)
    {
        Assert.Equal(CodeSymbolOutcome.InvalidQuery, (await SearchAsync(text)).Outcome);
        Assert.Empty(_cli.Requests);
    }

    [Fact]
    public async Task A_text_that_is_too_long_starts_nothing()
    {
        Assert.Equal(CodeSymbolOutcome.InvalidQuery, (await SearchAsync(new string('a', 201))).Outcome);
        Assert.Empty(_cli.Requests);
    }

    [Theory]
    [InlineData("--path")]
    [InlineData("-l")]
    [InlineData("Shop::Cart")]
    [InlineData("$scope")]
    [InlineData("two words")]
    [InlineData("Größe")]
    public async Task A_name_comes_after_the_end_of_the_options(string text)
    {
        _cli.Answer = _sample.Recorded("search-none.json");

        Assert.Equal(CodeSymbolOutcome.Ok, (await SearchAsync(text)).Outcome);
        Assert.Equal(["--", text], _cli.LastQuestion.Arguments.TakeLast(2));
    }

    [Fact]
    public async Task A_program_in_the_workspace_is_not_run_in_place_of_node()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // The npm shim starts "node", and cmd.exe looks in the working directory first.
        var marker = Path.Combine(_sample.Root, "planted.txt");
        _sample.Write("graymoon-no-such-node.cmd", $"@echo x>\"{marker}\"\r\n");
        _sample.Write("../tools/codegraph.cmd", "@echo off\r\ngraymoon-no-such-node %*\r\n");
        _executable = Path.GetFullPath(Path.Combine(_sample.Root, "../tools/codegraph.cmd"));

        var answer = await Reader(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance))
            .SearchAsync(_sample.Root, "Cart", CancellationToken.None);

        Assert.Equal(CodeSymbolOutcome.Failed, answer.Outcome);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_and_the_time_limit_end_the_processes(bool cancel)
    {
        if (!OperatingSystem.IsWindows())
            return;

        _sample.Write("../tools/codegraph.cmd", "@echo off\r\nping -n 60 127.0.0.1 >nul\r\n");
        _executable = Path.GetFullPath(Path.Combine(_sample.Root, "../tools/codegraph.cmd"));
        using var cancellation = new CancellationTokenSource();
        var query = Reader(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance), cancel ? null : TimeSpan.FromSeconds(1))
            .SearchAsync(_sample.Root, "Cart", cancellation.Token);
        await Task.Delay(700);
        Assert.Throws<IOException>(() => Directory.Move(_sample.Root, _sample.Root + "-moved"));

        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        }
        else
        {
            Assert.Equal(CodeSymbolOutcome.Failed, (await query).Outcome);
        }

        // Windows does not move a folder that is the working directory of a process.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(_sample.Root, _sample.Root + "-moved");
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }
    }

    // ---- The command ----

    private QueryCodeSymbolsRequest Request(string? folder = null) => new()
    {
        WorkspaceRoot = Path.GetDirectoryName(_sample.Root),
        WorkspaceName = folder ?? Path.GetFileName(_sample.Root),
        Text = " Cart ",
    };

    [Fact]
    public async Task The_command_searches_the_whole_Workspace()
    {
        _cli.Answer = _sample.Recorded("search.json");

        var response = await new QueryCodeSymbolsCommand(Reader()).ExecuteAsync(Request());

        Assert.True(response.Success);
        Assert.Equal((CodeSymbolOutcome.Ok, "Cart"), (response.Outcome, response.Symbols[0].Name));
        Assert.Equal("Cart", _cli.LastQuestion.Arguments[^1]);
        Assert.Equal(_sample.Root, _cli.LastQuestion.WorkingDirectory);
    }

    [Fact]
    public async Task A_Workspace_folder_that_is_gone_is_a_failure()
    {
        var response = await new QueryCodeSymbolsCommand(Reader()).ExecuteAsync(Request("gone"));

        Assert.Equal((false, CodeSymbolOutcome.Failed, "Workspace folder not found."), (response.Success, response.Outcome, response.ErrorMessage));
        Assert.Empty(_cli.Requests);
    }

    [Fact]
    public async Task Without_codegraph_the_command_succeeds()
    {
        _executable = null;

        var response = await new QueryCodeSymbolsCommand(Reader()).ExecuteAsync(Request());

        Assert.True(response.Success);
        Assert.Equal(CodeSymbolOutcome.NotInstalled, response.Outcome);
    }

    /// <summary>Answers for <c>codegraph</c>.</summary>
    private sealed class FakeCodeGraph : IBoundedProcessRunner
    {
        /// <summary>The output of <c>status</c>.</summary>
        public required string Status { get; set; }
        public string Answer { get; set; } = "";
        public BoundedProcessResult? StatusResult { get; set; }
        public BoundedProcessResult? AnswerResult { get; set; }
        public TimeSpan Delay { get; set; }

        public List<BoundedProcessRequest> Requests { get; } = [];

        /// <summary>The last call that is not a check of the state.</summary>
        public BoundedProcessRequest LastQuestion => Requests.Last(r => r.Arguments[0] != "status");

        public async Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            await Task.Delay(Delay, cancellationToken);
            return request.Arguments[0] == "status" ? StatusResult ?? Ok(Status) : AnswerResult ?? Ok(Answer);
        }

        private static BoundedProcessResult Ok(string output) => new(0, Encoding.UTF8.GetBytes(output), false, "", false, null);
    }
}
