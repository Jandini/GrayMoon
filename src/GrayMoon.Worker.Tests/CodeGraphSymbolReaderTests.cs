using System.Text;
using System.Text.RegularExpressions;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// The reader against output recorded from the real CLI (<see cref="CodeGraphLiveTests"/>) and real git. Output that
/// could not be recorded (another version, a damaged answer) is a recorded one with one value changed.
/// </summary>
public sealed class CodeGraphSymbolReaderTests : IDisposable
{
    private const string CartFile = "src/Cart.cs";

    private readonly CodeGraphSample _sample = new();
    private readonly FakeCodeGraph _cli;
    private readonly CapturingLogger<CodeGraphSymbolReader> _log = new();
    private string? _executable = "codegraph";

    public CodeGraphSymbolReaderTests()
    {
        _sample.PretendIndexed();
        _cli = new FakeCodeGraph { Status = _ => _sample.Recorded("status-current.json"), Files = _sample.Recorded("files.json") };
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

    private Task<CodeSymbolAnswer> AskAsync(CodeSymbolQueryKind kind, string? text, string? path = null, string? sha = null) =>
        Reader().QueryAsync(_sample.Root, _sample.Shop, kind, text, path, sha, CancellationToken.None);

    private Task<CodeSymbolAnswer> SearchAsync() => AskAsync(CodeSymbolQueryKind.Search, "Cart");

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
        _cli.Status = _ => _sample.Recorded(status);

        Assert.Equal(CodeSymbolOutcome.NotIndexed, (await SearchAsync()).Outcome);
        Assert.Equal("status", Assert.Single(_cli.Requests).Arguments[0]);
    }

    [Fact]
    public async Task An_index_of_a_folder_above_is_no_index()
    {
        // Without git the CLI cannot say "another worktree"; the folder it reports is then the only sign.
        _cli.Status = _ => _sample.Recorded("status-other-worktree-without-git.json").Replace(
            CodeGraphSample.JsonRoot(_sample.Root), CodeGraphSample.JsonRoot(Path.GetDirectoryName(_sample.Root)!));

        Assert.Equal(CodeSymbolOutcome.NotIndexed, (await SearchAsync()).Outcome);
    }

    [Fact]
    public async Task An_index_run_that_is_not_over_is_reported()
    {
        _cli.Status = _ => _sample.Recorded("status-current.json").Replace("\"state\":\"complete\"", "\"state\":\"indexing\"");

        Assert.Equal(CodeSymbolOutcome.Indexing, (await SearchAsync()).Outcome);
    }

    [Theory]
    [InlineData("1.6.1")]
    [InlineData("1.7.0")]
    [InlineData("2.0.0")]
    public async Task A_version_without_a_recording_is_not_supported(string version)
    {
        // Another version can also have another format, so nothing but the version is needed to say so.
        _cli.Status = _ => $$"""{"version":"{{version}}"}""";

        Assert.Equal(CodeSymbolOutcome.UnsupportedVersion, (await SearchAsync()).Outcome);
        Assert.Single(_cli.Requests);
    }

    // ---- Answers ----

    [Fact]
    public async Task Search_gives_symbols_and_not_files()
    {
        _cli.Answer = _sample.Recorded("search.json");

        var answer = await SearchAsync();

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.Current, false), (answer.Outcome, answer.Freshness, answer.IsTruncated));
        Assert.Equal(new CodeSymbol { Name = "Cart", Kind = "class", Path = "shop/src/Cart.cs", Line = 3 }, answer.Symbols![0]);
        Assert.DoesNotContain(answer.Symbols, s => s.Kind is "file" or "namespace");
    }

    [Fact]
    public async Task A_search_without_a_hit_is_an_answer()
    {
        _cli.Answer = _sample.Recorded("search-none.json");

        var answer = await SearchAsync();

        Assert.Equal(CodeSymbolOutcome.Ok, answer.Outcome);
        Assert.Empty(answer.Symbols!);
    }

    [Fact]
    public async Task The_symbols_of_a_file_come_in_the_order_of_the_file()
    {
        _cli.Answer = _sample.Recorded("file.json");

        var answer = await AskAsync(CodeSymbolQueryKind.File, null, CartFile);

        Assert.Equal(CodeSymbolFreshness.Current, answer.Freshness);
        Assert.Equal(["Cart", "Total", "Price"], answer.Symbols!.Select(s => s.Name));
    }

    /// <summary>With a smaller limit CodeGraph answers with an empty list (<c>file-small-limit.json</c>), which would read as "no symbols".</summary>
    [Fact]
    public async Task The_symbols_of_a_file_are_asked_for_with_a_limit_of_the_whole_index()
    {
        _cli.Answer = _sample.Recorded("file.json");

        await AskAsync(CodeSymbolQueryKind.File, null, CartFile);

        Assert.Equal(["query", "--json", "-l", "16", "--", "path:shop/src/Cart.cs"], _cli.Requests[2].Arguments);
        Assert.Equal(["files", "--json", "--filter=shop/src/Cart.cs"], _cli.Requests[1].Arguments);
    }

    [Fact]
    public async Task A_file_without_symbols_differs_from_a_file_that_is_not_indexed()
    {
        _cli.Answer = _sample.Recorded("file-without-symbols.json");
        var empty = await AskAsync(CodeSymbolQueryKind.File, null, "src/Empty.cs", _sample.FirstCommit);
        _cli.Files = _sample.Recorded("files-none.txt");
        var unknown = await AskAsync(CodeSymbolQueryKind.File, null, "docs/notes.md", _sample.FirstCommit);

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.VerifiedForCommit, 0), (empty.Outcome, empty.Freshness, empty.Symbols!.Count));
        Assert.Equal((CodeSymbolOutcome.NotInIndex, CodeSymbolFreshness.NotVerified), (unknown.Outcome, unknown.Freshness));
    }

    /// <summary>CodeGraph keeps no node at all for some languages (yaml), and still tracks the content of the file.</summary>
    [Fact]
    public async Task A_file_without_any_node_is_a_file_without_symbols()
    {
        _cli.Files = _sample.Recorded("files.json").Replace("\"nodeCount\": 1,", "\"nodeCount\": 0,");
        _cli.Answer = _sample.Recorded("file-not-indexed.json");

        var answer = await AskAsync(CodeSymbolQueryKind.File, null, "src/Empty.cs", _sample.FirstCommit);

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.VerifiedForCommit, 0, false), (answer.Outcome, answer.Freshness, answer.Symbols!.Count, answer.IsTruncated));
    }

    /// <summary>What a limit in the CLI would look like: fewer nodes than the index has for the file, or none.</summary>
    [Theory]
    [InlineData("file.json", 3)]
    [InlineData("file-small-limit.json", 0)]
    public async Task An_answer_with_fewer_nodes_than_the_file_has_is_cut_and_proves_nothing(string recorded, int symbols)
    {
        _cli.Files = _sample.Recorded("files.json").Replace("\"nodeCount\": 5,", "\"nodeCount\": 6,");
        _cli.Answer = _sample.Recorded(recorded);

        foreach (var sha in new[] { null, _sample.FirstCommit })
        {
            var answer = await AskAsync(CodeSymbolQueryKind.File, null, CartFile, sha);

            Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified, true), (answer.Outcome, answer.Freshness, answer.IsTruncated));
            Assert.Equal(symbols, answer.Symbols!.Count);
        }
    }

    [Fact]
    public async Task Symbols_of_a_file_with_a_longer_path_are_left_out()
    {
        _cli.Answer = _sample.Recorded("file.json").Replace("\"shop/src/Cart.cs\"", "\"shop/src/Cart.cs.generated.cs\"");
        Assert.Empty((await AskAsync(CodeSymbolQueryKind.File, null, CartFile)).Symbols!);

        _cli.Files = _sample.Recorded("files.json").Replace("\"shop/src/Cart.cs\"", "\"shop/src/Cart.cs.generated.cs\"");
        Assert.Equal(CodeSymbolOutcome.NotInIndex, (await AskAsync(CodeSymbolQueryKind.File, null, CartFile)).Outcome);
    }

    [Fact]
    public async Task Callers_and_callees_are_read()
    {
        _cli.Answer = _sample.Recorded("callers.json");
        var callers = await AskAsync(CodeSymbolQueryKind.Callers, "Total", CartFile);
        _cli.Answer = _sample.Recorded("callees.json");
        var callees = await AskAsync(CodeSymbolQueryKind.Callees, "Total", CartFile);

        Assert.Equal((CodeSymbolFreshness.Current, "Pay"), (callers.Freshness, Assert.Single(callers.Symbols!).Name));
        Assert.Equal((CodeSymbolFreshness.Current, "Price"), (callees.Freshness, Assert.Single(callees.Symbols!).Name));
        Assert.Equal(["callees", "--json", "-l", "200", "--file=shop/src/Cart.cs", "--", "Total"], _cli.LastQuestion.Arguments);
    }

    [Fact]
    public async Task Callers_of_the_same_name_in_another_file_are_not_given()
    {
        // CodeGraph answers for shop/src/Cart.cs when the file asked for does not define the symbol.
        _cli.Answer = _sample.Recorded("callers-of-other-file.json");
        var other = await AskAsync(CodeSymbolQueryKind.Callers, "Total", "src/Order.cs");
        _cli.Answer = _sample.Recorded("callers-unknown-symbol.txt");
        var unknown = await AskAsync(CodeSymbolQueryKind.Callers, "Nothing", CartFile);

        Assert.Equal(CodeSymbolOutcome.NotInIndex, other.Outcome);
        Assert.Equal(CodeSymbolOutcome.NotInIndex, unknown.Outcome);
    }

    // ---- What an answer proves ----

    [Fact]
    public async Task Equal_content_verifies_the_symbols_of_the_file_but_never_a_relation()
    {
        // Another file changes: the content of Cart.cs is the same in both commits, its callers are not.
        _sample.Write("shop/src/Order.cs", "namespace Shop;\n\npublic class Order { }\n");
        var second = CodeGraphSample.Commit(_sample.Shop);

        foreach (var sha in new[] { _sample.FirstCommit, second })
        {
            _cli.Answer = _sample.Recorded("file.json");
            var file = await AskAsync(CodeSymbolQueryKind.File, null, CartFile, sha);
            _cli.Answer = _sample.Recorded("callers.json");
            var callers = await AskAsync(CodeSymbolQueryKind.Callers, "Total", CartFile, sha);
            _cli.Answer = _sample.Recorded("callees.json");
            var callees = await AskAsync(CodeSymbolQueryKind.Callees, "Total", CartFile, sha);
            _cli.Answer = _sample.Recorded("search.json");
            var search = await AskAsync(CodeSymbolQueryKind.Search, "Cart", null, sha);

            Assert.Equal(CodeSymbolFreshness.VerifiedForCommit, file.Freshness);
            Assert.All([callers, callees, search], a => Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (a.Outcome, a.Freshness)));
        }
    }

    [Fact]
    public async Task Other_content_than_in_the_commit_is_not_verified()
    {
        _sample.Write("shop/src/Cart.cs", CodeGraphSample.ChangedCart);
        var second = CodeGraphSample.Commit(_sample.Shop);
        _cli.Answer = _sample.Recorded("file.json");

        Assert.Equal(CodeSymbolFreshness.NotVerified, (await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit)).Freshness);
        Assert.Equal(CodeSymbolFreshness.VerifiedForCommit, (await AskAsync(CodeSymbolQueryKind.File, null, CartFile, second)).Freshness);
    }

    [Fact]
    public async Task Other_line_endings_on_disk_are_still_the_content_of_the_commit()
    {
        HistoryRepository.GitIn(_sample.Shop, "config", "core.autocrlf", "true");
        _sample.Write("shop/src/Cart.cs", CodeGraphSample.Cart.Replace("\n", "\r\n"));
        _cli.Answer = _sample.Recorded("file.json");

        Assert.Equal(CodeSymbolFreshness.VerifiedForCommit, (await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit)).Freshness);
    }

    [Fact]
    public async Task A_path_the_commit_does_not_have_is_not_verified()
    {
        _sample.Write("shop/src/New.cs", CodeGraphSample.Cart);
        _cli.Answer = _sample.Recorded("file.json").Replace("shop/src/Cart.cs", "shop/src/New.cs");
        _cli.Files = _sample.Recorded("files.json").Replace("shop/src/Cart.cs", "shop/src/New.cs");

        Assert.Equal(CodeSymbolFreshness.NotVerified, (await AskAsync(CodeSymbolQueryKind.File, null, "src/New.cs", _sample.FirstCommit)).Freshness);
    }

    [Theory]
    [InlineData("status-changed-file.json", "", "")]
    [InlineData("status-current.json", "\"state\":\"complete\"", "\"state\":\"partial\"")]
    [InlineData("status-current.json", "\"state\":\"complete\"", "\"state\":null")]
    [InlineData("status-current.json", "\"added\":0", "\"added\":1")]
    [InlineData("status-current.json", "\"removed\":0", "\"removed\":1")]
    public async Task An_index_that_is_behind_or_incomplete_proves_nothing(string status, string value, string changed)
    {
        _cli.Status = _ => value.Length == 0 ? _sample.Recorded(status) : _sample.Recorded(status).Replace(value, changed);
        _cli.Answer = _sample.Recorded("file.json");

        var forCommit = await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit);
        var current = await AskAsync(CodeSymbolQueryKind.File, null, CartFile);

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (forCommit.Outcome, forCommit.Freshness));
        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (current.Outcome, current.Freshness));
    }

    [Fact]
    public async Task References_that_are_not_resolved_make_relations_incomplete_but_not_symbols()
    {
        _cli.Status = _ => _sample.Recorded("status-current.json").Replace("\"pendingRefs\":0", "\"pendingRefs\":3");
        _cli.Answer = _sample.Recorded("callers.json");
        var callers = await AskAsync(CodeSymbolQueryKind.Callers, "Total", CartFile);
        _cli.Answer = _sample.Recorded("file.json");
        var file = await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit);

        Assert.Equal(CodeSymbolFreshness.NotVerified, callers.Freshness);
        Assert.Equal(CodeSymbolFreshness.VerifiedForCommit, file.Freshness);
    }

    [Fact]
    public async Task An_index_that_changes_during_the_read_proves_nothing()
    {
        var current = _sample.Recorded("status-current.json");
        foreach (var later in new[]
                 {
                     Regex.Replace(current, "\"lastIndexed\":\"[^\"]*\"", "\"lastIndexed\":\"2099-01-01T00:00:00.000Z\""),
                     // An edit that is not indexed yet.
                     _sample.Recorded("status-changed-file.json"),
                 })
        {
            Assert.NotEqual(current, later);
            _cli.Status = call => call % 2 == 1 ? current : later;

            _cli.Answer = _sample.Recorded("file.json");
            var verified = await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit);
            var file = await AskAsync(CodeSymbolQueryKind.File, null, CartFile);
            _cli.Answer = _sample.Recorded("search.json");
            var search = await SearchAsync();
            _cli.Answer = _sample.Recorded("callers.json");
            var callers = await AskAsync(CodeSymbolQueryKind.Callers, "Total", CartFile);

            Assert.All([verified, file, search, callers], a => Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (a.Outcome, a.Freshness)));
        }
    }

    /// <summary>The Worker can have inherited these; git would then read the commit from another repository.</summary>
    [Fact]
    public async Task Git_is_asked_about_the_repository_and_not_about_one_from_the_environment()
    {
        _cli.Answer = _sample.Recorded("file.json");

        await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit);

        var known = HistoryRepository.GitIn(_sample.Shop, "rev-parse", "--local-env-vars").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("GIT_DIR", known);
        Assert.Equal(2, _cli.GitRequests.Count);
        Assert.All(_cli.GitRequests, request => Assert.All(known, name =>
            Assert.True(request.Environment!.TryGetValue(name, out var value) && value is null, name)));
        Assert.All(_cli.Requests, request => Assert.All(known.Where(name => name != "GIT_DIR"), name =>
            Assert.True(request.Environment!.TryGetValue(name, out var value) && value is null, name)));
    }

    /// <summary>
    /// With git, CodeGraph 1.6.2 reports nothing pending for a changed file in a repository below the root
    /// (<c>status-changed-file-with-git.json</c>), so every read hides git from it.
    /// </summary>
    [Fact]
    public async Task Every_call_hides_git_and_forbids_downloads_and_programs_of_the_workspace()
    {
        _cli.Answer = _sample.Recorded("file.json");

        await AskAsync(CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit);

        Assert.Equal(["status", "files", "query", "status"], _cli.Requests.Select(r => r.Arguments[0]));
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
        _cli.Answer = _sample.Recorded("callers.json").Replace("\"truncated\": false", "\"truncated\": true");
        var callers = await AskAsync(CodeSymbolQueryKind.Callers, "Total", CartFile);

        Assert.Equal((CodeGraphSymbolReader.MaxSymbols, true), (cut.Symbols!.Count, cut.IsTruncated));
        Assert.Equal((CodeGraphSymbolReader.MaxSymbols, false), (whole.Symbols!.Count, whole.IsTruncated));
        Assert.True(callers.IsTruncated);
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

        var query = await AskAsync(CodeSymbolQueryKind.Search, "SecretName");
        _cli.StatusResult = result;
        var status = await AskAsync(CodeSymbolQueryKind.File, null, "src/SecretName.cs");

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
            .QueryAsync(_sample.Root, _sample.Shop, CodeSymbolQueryKind.Search, "Cart", null, null, CancellationToken.None);

        Assert.Equal(CodeSymbolOutcome.Failed, answer.Outcome);
        Assert.Single(_cli.Requests);
        Assert.True(_cli.Requests[0].Timeout <= TimeSpan.FromMilliseconds(200));

        _cli.Delay = TimeSpan.Zero;
        _cli.Answer = _sample.Recorded("file.json");
        await Reader(budget: TimeSpan.FromSeconds(10))
            .QueryAsync(_sample.Root, _sample.Shop, CodeSymbolQueryKind.File, null, CartFile, _sample.FirstCommit, CancellationToken.None);
        Assert.NotEmpty(_cli.GitRequests);
        Assert.All(_cli.GitRequests, request => Assert.True(request.Timeout < TimeSpan.FromSeconds(10)));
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
        Assert.Equal(CodeSymbolOutcome.InvalidQuery, (await AskAsync(CodeSymbolQueryKind.Search, text)).Outcome);
        Assert.Empty(_cli.Requests);
    }

    [Fact]
    public async Task A_text_that_is_too_long_or_a_commit_that_is_no_id_starts_nothing()
    {
        Assert.Equal(CodeSymbolOutcome.InvalidQuery, (await AskAsync(CodeSymbolQueryKind.Search, new string('a', 201))).Outcome);
        Assert.Equal(CodeSymbolOutcome.InvalidQuery, (await AskAsync(CodeSymbolQueryKind.File, null, CartFile, "HEAD")).Outcome);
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

        Assert.Equal(CodeSymbolOutcome.Ok, (await AskAsync(CodeSymbolQueryKind.Search, text)).Outcome);
        Assert.Equal(["--", text], _cli.LastQuestion.Arguments.TakeLast(2));
    }

    [Theory]
    [InlineData("src/a&calc.exe&.cs")]
    [InlineData("src/100%PATH%/x.cs")]
    [InlineData("src/a^b.cs")]
    [InlineData("src/it's (1).cs")]
    [InlineData("-l/--path.cs")]
    [InlineData(CodeGraphSample.OddFile)]
    public async Task Only_a_safe_part_of_a_path_becomes_an_argument(string path)
    {
        _cli.Answer = _sample.Recorded("file-odd-name.json");
        var file = await AskAsync(CodeSymbolQueryKind.File, null, path);
        _cli.Answer = _sample.Recorded("callers.json");
        await AskAsync(CodeSymbolQueryKind.Callers, "Go", path);

        // The exact path decides afterwards, so a part that also fits other files gives no wrong symbols.
        Assert.Equal(path == CodeGraphSample.OddFile ? CodeSymbolOutcome.Ok : CodeSymbolOutcome.NotInIndex, file.Outcome);
        Assert.Equal(["callers", "files"], _cli.Requests.Select(r => r.Arguments[0]).Except(["status", "query"]).Order());
        Assert.All(_cli.Requests.SelectMany(r => r.Arguments), argument =>
        {
            Assert.Matches(new Regex(@"^[\p{L}\p{Nd}_$.:#+@~,/=-]+$"), argument);
            Assert.DoesNotContain(_sample.Root, argument);
        });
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
            .QueryAsync(_sample.Root, _sample.Shop, CodeSymbolQueryKind.Search, "Cart", null, null, CancellationToken.None);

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
            .QueryAsync(_sample.Root, _sample.Shop, CodeSymbolQueryKind.Search, "Cart", null, null, cancellation.Token);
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

    private QueryCodeSymbolsRequest Request(CodeSymbolQueryKind kind) => new()
    {
        WorkspaceRoot = Path.GetDirectoryName(_sample.Root),
        WorkspaceName = Path.GetFileName(_sample.Root),
        Kind = kind,
    };

    [Fact]
    public async Task A_search_needs_no_repository()
    {
        _cli.Answer = _sample.Recorded("search.json");
        var request = Request(CodeSymbolQueryKind.Search);
        request.Text = " Cart ";

        var response = await new QueryCodeSymbolsCommand(Reader()).ExecuteAsync(request);

        Assert.True(response.Success);
        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.Current), (response.Outcome, response.Freshness));
        Assert.Equal("Cart", _cli.LastQuestion.Arguments[^1]);
        Assert.Equal(_sample.Root, _cli.LastQuestion.WorkingDirectory);
    }

    [Theory]
    [InlineData("../outside.cs")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("src/../../x.cs")]
    [InlineData("")]
    public async Task A_path_that_leaves_the_repository_is_refused(string path)
    {
        var request = Request(CodeSymbolQueryKind.File);
        request.RepositoryName = "shop";
        request.FilePath = path;

        var response = await new QueryCodeSymbolsCommand(Reader()).ExecuteAsync(request);

        Assert.False(response.Success);
        Assert.Equal((CodeSymbolOutcome.Failed, CodeSymbolFreshness.NotVerified), (response.Outcome, response.Freshness));
        Assert.Empty(_cli.Requests);
    }

    [Fact]
    public async Task Without_codegraph_the_command_succeeds()
    {
        _executable = null;
        var request = Request(CodeSymbolQueryKind.File);
        request.RepositoryName = "shop";
        request.FilePath = CartFile;

        var response = await new QueryCodeSymbolsCommand(Reader()).ExecuteAsync(request);

        Assert.True(response.Success);
        Assert.Equal((CodeSymbolOutcome.NotInstalled, CodeSymbolFreshness.NotVerified), (response.Outcome, response.Freshness));
    }

    /// <summary>Answers for <c>codegraph</c>; git runs for real.</summary>
    private sealed class FakeCodeGraph : IBoundedProcessRunner
    {
        private readonly BoundedProcessRunner _real = new(NullLogger<BoundedProcessRunner>.Instance);
        private int _statusCalls;

        /// <summary>The output of <c>status</c> by the number of the call, from 1.</summary>
        public required Func<int, string> Status { get; set; }
        public string Answer { get; set; } = "";

        /// <summary>The output of <c>files</c>, without the filter of the call.</summary>
        public required string Files { get; set; }
        public BoundedProcessResult? StatusResult { get; set; }
        public BoundedProcessResult? AnswerResult { get; set; }
        public TimeSpan Delay { get; set; }

        /// <summary>The calls of <c>codegraph</c>.</summary>
        public List<BoundedProcessRequest> Requests { get; } = [];

        /// <summary>The last call that is not a check of the state.</summary>
        public BoundedProcessRequest LastQuestion => Requests.Last(r => r.Arguments[0] != "status");

        /// <summary>The calls of git.</summary>
        public List<BoundedProcessRequest> GitRequests { get; } = [];

        public async Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        {
            if (request.FileName == "git")
            {
                GitRequests.Add(request);
                return await _real.RunAsync(request, cancellationToken);
            }

            Requests.Add(request);
            await Task.Delay(Delay, cancellationToken);
            return request.Arguments[0] switch
            {
                "status" => StatusResult ?? Ok(Status(++_statusCalls)),
                "files" => Ok(Files),
                _ => AnswerResult ?? Ok(Answer),
            };
        }

        private static BoundedProcessResult Ok(string output) => new(0, Encoding.UTF8.GetBytes(output), false, "", false, null);
    }
}
