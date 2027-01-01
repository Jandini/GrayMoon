using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Ai;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.Ai;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests.Agents;

/// <summary>
/// The CLI gateway against fake provider executables (a <c>.cmd</c> on Windows, a shell script elsewhere), so the tests
/// never call a real model: argument shape, stdin, isolation folder, output interpretation and failure handling.
/// </summary>
/// <remarks>
/// On Linux and macOS the file that is executed is never one this process wrote (see <see cref="FakeCli"/>): Linux
/// refuses to start a file that is still open for writing anywhere, and a child forked by a parallel test
/// holds a copy of such a handle until it reaches its own exec (issue 580).
/// </remarks>
public sealed class AiCliRunnerTests : IDisposable
{
    private readonly string _bin = Directory.CreateTempSubdirectory("graymoon-fake-ai-cli-").FullName;
    private readonly RecordingRunner _runner = new(new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance));
    private readonly FakeLocator _locator = new();

    /// <summary>The file each fake CLI's commands were written to, by CLI name.</summary>
    private readonly Dictionary<string, string> _scriptFiles = new(StringComparer.Ordinal);

    private static readonly AiCliRequest Request = new("System rules", "<evidence>\nchange\n</evidence>", AiOutputSchemas.Commit, null);

    public void Dispose()
    {
        TestDirectory.Delete(_bin);
    }

    private AiCliRunner Runner() => new(
        [new ClaudeCliAdapter(), new CodexCliAdapter(), new CursorCliAdapter()],
        _locator,
        _runner,
        NullLogger<AiCliRunner>.Instance);

    /// <summary>
    /// A fake CLI that runs <paramref name="windows"/> (cmd) or <paramref name="unix"/> (sh) in the isolated folder.
    /// Elsewhere than Windows the executable is a symlink to the checked-in launcher <c>TestAssets/fake-ai-cli.sh</c>,
    /// which hands <c>&lt;name&gt;.body</c> to <c>/bin/sh</c>: the written file is only read, never executed.
    /// </summary>
    private void FakeCli(string name, string windows, string unix)
    {
        string path;
        string script;
        if (OperatingSystem.IsWindows())
        {
            path = script = Path.Combine(_bin, name + ".cmd");
            File.WriteAllText(script, "@echo off\r\n" + windows.Replace("\n", "\r\n") + "\r\n");
        }
        else
        {
            path = Path.Combine(_bin, name);
            script = path + ".body";
            File.WriteAllText(script, unix + "\n");
            if (!File.Exists(path))
                File.CreateSymbolicLink(path, UnixLauncher.Value);
        }

        _scriptFiles[name] = script;
        _locator.Paths[name] = path;
    }

    /// <summary>The checked-in launcher, made executable once. Changing the mode does not open the file.</summary>
    internal static readonly Lazy<string> UnixLauncher = new(() =>
    {
        var launcher = Path.Combine(AppContext.BaseDirectory, "TestAssets", "fake-ai-cli.sh");
        Assert.True(File.Exists(launcher), $"The fake CLI launcher is missing: {launcher}");
        var mode = File.GetUnixFileMode(launcher);
        if ((mode & UnixFileMode.UserExecute) == 0)
            File.SetUnixFileMode(launcher, mode | UnixFileMode.UserExecute);
        return launcher;
    });

    private const string ClaudeSuccessJson = """{"type":"result","is_error":false,"result":"done","structured_output":{"subject":"Add the thing","body":"Why it matters."}}""";

    [Fact]
    public async Task Claude_runs_without_tools_in_an_empty_folder_and_returns_the_structured_output()
    {
        FakeCli("claude", $"echo {ClaudeSuccessJson}", $"cat >/dev/null; echo '{ClaudeSuccessJson}'");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request with { Model = "sonnet" }, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.None, outcome.Error);
        Assert.True(AiGeneratedTextParser.TryParseCommit(outcome.Json, out var message, out _));
        Assert.Equal("Add the thing\n\nWhy it matters.", message!.Message);

        var call = Assert.Single(_runner.Requests);
        var args = call.Arguments.ToList();
        Assert.Equal("", args[args.IndexOf("--tools") + 1]);
        Assert.Contains("--safe-mode", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.Equal("sonnet", args[args.IndexOf("--model") + 1]);
        Assert.Equal(AiOutputSchemas.Commit, args[args.IndexOf("--json-schema") + 1]);
        // No argument spans lines: the system prompt is a file and the evidence goes through stdin.
        Assert.DoesNotContain(args, a => a.Contains('\n'));
        Assert.Equal(Request.UserPrompt, Encoding.UTF8.GetString(call.Stdin!));
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "graymoon-ai"), call.WorkingDirectory);
        Assert.False(Directory.Exists(call.WorkingDirectory), "the isolated folder is deleted afterwards");
    }

    [Fact]
    public async Task No_model_flag_is_sent_when_the_model_is_the_default()
    {
        FakeCli("claude", $"echo {ClaudeSuccessJson}", $"cat >/dev/null; echo '{ClaudeSuccessJson}'");

        await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.DoesNotContain("--model", Assert.Single(_runner.Requests).Arguments);
    }

    [Fact]
    public async Task Claude_error_result_about_the_model_is_classified()
    {
        const string json = """{"type":"result","is_error":true,"result":"There's an issue with the selected model (nope). It may not exist or you may not have access to it."}""";
        // The apostrophe in "There's" would end the single-quoted sh string, so it is written as '\''.
        FakeCli("claude", $"echo {json}", $"cat >/dev/null; echo '{json.Replace("'", @"'\''")}'");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.UnsupportedModel, outcome.Error);
        Assert.Contains("graymoon.json", outcome.Message);
    }

    [Fact]
    public async Task Not_signed_in_is_classified()
    {
        FakeCli("claude", "echo Not logged in. Please run /login 1>&2\nexit /b 1", "cat >/dev/null; echo 'Not logged in. Please run /login' >&2; exit 1");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.NotAuthenticated, outcome.Error);
    }

    /// <summary>
    /// Issue 580. A child that a parallel test forked can still hold the script open for writing when the fake CLI
    /// starts. The open handle here stands for that child: starting a file that is open for writing fails on Linux
    /// with "Text file busy", which the runner reports as "CLI could not be started".
    /// </summary>
    [ForkedWriterFact]
    public async Task A_fake_cli_starts_while_its_script_is_still_open_for_writing()
    {
        FakeCli("claude", "echo Not logged in. Please run /login 1>&2\nexit /b 1", "cat >/dev/null; echo 'Not logged in. Please run /login' >&2; exit 1");

        AiCliOutcome outcome;
        using (new FileStream(_scriptFiles["claude"], FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Null(_runner.Results.Single().StartFailure);
        Assert.Equal(AiGenerationErrorKind.NotAuthenticated, outcome.Error);
    }

    [Fact]
    public async Task The_cli_call_and_its_outcome_stream_to_the_overlay_without_the_prompt()
    {
        FakeCli("claude", $"echo {ClaudeSuccessJson}", $"cat >/dev/null; echo '{ClaudeSuccessJson}'");
        var lines = new List<CommandLineStreamEvent>();

        using (new CommandLineStreamScope(lines.Add))
            await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(2, lines.Count);
        Assert.Equal(WorkerCommandStreamKind.CommandLine, lines[0].Kind);
        Assert.StartsWith($"$ {Path.GetFileName(_locator.Paths["claude"])} -p --output-format json --tools \"\" ", lines[0].Text);
        Assert.Equal(WorkerCommandStreamKind.Stdout, lines[1].Kind);
        Assert.StartsWith("Claude answered in ", lines[1].Text);
        Assert.DoesNotContain(lines, l => l.Text.Contains("System rules") || l.Text.Contains("<evidence>"));
    }

    [Fact]
    public async Task A_failed_cli_call_streams_the_reason_as_stderr()
    {
        FakeCli("claude", "echo Not logged in. Please run /login 1>&2\nexit /b 1", "cat >/dev/null; echo 'Not logged in. Please run /login' >&2; exit 1");
        var lines = new List<CommandLineStreamEvent>();

        using (new CommandLineStreamScope(lines.Add))
            await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        var outcome = lines[^1];
        Assert.Equal(WorkerCommandStreamKind.Stderr, outcome.Kind);
        Assert.StartsWith("Claude failed after ", outcome.Text);
        Assert.Contains("not signed in", outcome.Text);
    }

    [Theory]
    [InlineData(new[] { "-p", "--tools", "" }, "-p --tools \"\"")]
    [InlineData(new[] { "--workspace", @"C:\Temp\my folder" }, @"--workspace ""C:\Temp\my folder""")]
    [InlineData(new[] { "--json-schema", """{"type":"object"}""" }, "--json-schema \"{\\\"type\\\":\\\"object\\\"}\"")]
    public void Echoed_arguments_read_as_typed(string[] arguments, string expected)
    {
        Assert.Equal(expected, AiCliRunner.FormatArguments(arguments));
    }

    [Fact]
    public async Task Text_that_is_not_the_expected_json_is_invalid_output()
    {
        FakeCli("claude", "echo Sure! Here is your commit message.", "cat >/dev/null; echo 'Sure! Here is your commit message.'");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.NotEqual(AiGenerationErrorKind.None, outcome.Error);
        Assert.Null(outcome.Json);
    }

    [Theory]
    [InlineData("{\"title\":\"t\",\"description\":\"d\"}", true)]
    [InlineData("I'll read `request.md` and return only the JSON.{\"title\":\"t\",\"description\":\"d\"}", true)]
    [InlineData("Narration {not json} first.\n{\"title\":\"t\"}", true)]
    [InlineData("{\"title\":\"t\"} and then more words", false)]
    [InlineData("No JSON here", false)]
    public void Cursor_narration_before_the_json_object_is_dropped(string text, bool expected)
    {
        Assert.Equal(expected, CursorCliAdapter.ExtractAnswer(text) is not null);
    }

    [Fact]
    public async Task A_slow_cli_is_killed_at_the_timeout()
    {
        FakeCli("claude", "ping -n 30 127.0.0.1 >nul", "sleep 30");
        var watch = Stopwatch.StartNew();

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.Timeout, outcome.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Huge_output_is_capped_and_rejected()
    {
        FakeCli("claude",
            "for /L %%i in (1,1,20000) do echo aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "cat >/dev/null; yes aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa | head -n 20000");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.InvalidOutput, outcome.Error);
        Assert.True(_runner.Results.Single().Stdout.Length <= AiCliRunner.MaxAnswerBytes);
    }

    [Fact]
    public async Task Missing_cli_is_not_installed()
    {
        var outcome = await Runner().GenerateAsync(AiProviderIds.Codex, Request, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.NotInstalled, outcome.Error);
        Assert.Empty(_runner.Requests);
    }

    [Theory]
    [InlineData("sonnet & calc")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("a b")]
    [InlineData("m\"x")]
    public async Task A_model_that_could_inject_options_or_commands_never_reaches_a_process(string model)
    {
        FakeCli("claude", $"echo {ClaudeSuccessJson}", $"echo '{ClaudeSuccessJson}'");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Claude, Request with { Model = model }, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.Configuration, outcome.Error);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Codex_reads_the_answer_file_and_runs_read_only_without_user_config_or_shell_tools()
    {
        const string answer = """{"subject":"Fix the race","body":""}""";
        FakeCli("codex", $"echo {answer}> answer.json", $"cat >/dev/null; echo '{answer}' > answer.json");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Codex, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.None, outcome.Error);
        Assert.True(AiGeneratedTextParser.TryParseCommit(outcome.Json, out var message, out _));
        Assert.Equal("Fix the race", message!.Message);

        var args = Assert.Single(_runner.Requests).Arguments.ToList();
        Assert.Equal("exec", args[0]);
        Assert.Contains("--ignore-user-config", args);
        Assert.Contains("--ephemeral", args);
        Assert.Equal("read-only", args[args.IndexOf("--sandbox") + 1]);
        Assert.Contains("shell_tool", args);
        Assert.Contains("unified_exec", args);
        Assert.Equal("-", args[^1]);
    }

    [Fact]
    public async Task Cursor_agent_runs_in_ask_mode_and_reads_the_request_file()
    {
        const string json = """{"type":"result","subtype":"success","is_error":false,"result":"{\"title\":\"Add X\",\"description\":\"Adds X.\"}"}""";
        FakeCli("agent", $"echo {json}", $"echo '{json}'");

        var outcome = await Runner().GenerateAsync(AiProviderIds.Cursor,
            Request with { JsonSchema = AiOutputSchemas.PullRequest }, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(AiGenerationErrorKind.None, outcome.Error);
        Assert.Null(outcome.Warning);
        Assert.True(AiGeneratedTextParser.TryParsePullRequest(outcome.Json, out var text, out _));
        Assert.Equal("Add X", text!.Title);
        var args = Assert.Single(_runner.Requests).Arguments.ToList();
        Assert.Equal("ask", args[args.IndexOf("--mode") + 1]);
        if (CursorCliAdapter.SupportsSandbox)
            Assert.Equal("enabled", args[args.IndexOf("--sandbox") + 1]);
        else
            Assert.DoesNotContain("--sandbox", args);
        Assert.DoesNotContain("--force", args);
        Assert.DoesNotContain("--approve-mcps", args);
        Assert.Equal(CursorCliAdapter.Instruction, args[^1]);
        Assert.Null(_runner.Requests.Single().Stdin);
        Assert.DoesNotContain(args, a => a.Contains('\n'));
    }

    [Fact]
    public async Task Grok_is_found_by_its_own_name_when_no_agent_command_exists()
    {
        FakeCli("grok", "echo grok 2.0.25 (d45bc0d81417) [unified]", "echo 'grok 2.0.25 (d45bc0d81417) [unified]'");

        var probe = await Runner().ProbeAsync(refresh: true, CancellationToken.None);

        var cursor = Assert.Single(probe, p => p.ProviderId == AiProviderIds.Cursor);
        Assert.True(cursor.IsInstalled);
        Assert.Equal("grok 2.0.25 (d45bc0d81417) [unified]", cursor.Version);
        Assert.False(cursor.HasNoTools);
    }

    private const string CursorAnswer = """{"type":"result","subtype":"success","is_error":false,"result":"{\"subject\":\"Add X\",\"body\":\"\"}"}""";

    /// <summary>A company can block Grok while it is installed, and <c>agent</c> can be Grok: neither may start, not even for its version.</summary>
    [Theory]
    [InlineData("cursor-agent", "cursor-agent")]
    [InlineData("grok", "grok")]
    [InlineData(null, "agent")]
    public async Task Only_the_chosen_cursor_cli_is_started_for_the_check_and_the_text(string? cliName, string started)
    {
        foreach (var name in new[] { "agent", "cursor-agent", "grok" })
            FakeCli(name, $"if \"%1\"==\"--version\" (echo {name} 1.0) else (echo {CursorAnswer})", $"if [ \"$1\" = --version ]; then echo '{name} 1.0'; else echo '{CursorAnswer}'; fi");
        var runner = Runner();

        var probe = await runner.ProbeProviderAsync(AiProviderIds.Cursor, cliName, refresh: false, CancellationToken.None);
        var outcome = await runner.GenerateAsync(AiProviderIds.Cursor, Request with { CliName = cliName }, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal($"{started} 1.0", probe!.Version);
        Assert.Equal(AiGenerationErrorKind.None, outcome.Error);
        Assert.Equal([_locator.Paths[started], _locator.Paths[started]], _runner.Requests.Select(r => r.FileName));
    }

    [Theory]
    [InlineData("cursor-agent", "grok")]
    [InlineData("grok", "cursor-agent")]
    public async Task A_chosen_cursor_cli_that_is_missing_is_named_and_the_other_one_is_not_started(string cliName, string installed)
    {
        FakeCli(installed, "echo 1.0", "echo 1.0");
        FakeCli("agent", "echo 1.0", "echo 1.0");

        var probe = await Runner().ProbeProviderAsync(AiProviderIds.Cursor, cliName, refresh: true, CancellationToken.None);
        var outcome = await Runner().GenerateAsync(AiProviderIds.Cursor, Request with { CliName = cliName }, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(probe!.IsInstalled);
        Assert.Equal($"{cliName} was not found on the Worker's PATH.", probe.Problem);
        Assert.Equal(AiGenerationErrorKind.NotInstalled, outcome.Error);
        Assert.Contains($"({cliName})", outcome.Message);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Each_cursor_cli_has_its_own_cached_check()
    {
        FakeCli("cursor-agent", "echo cursor-agent 1.0", "echo 'cursor-agent 1.0'");
        FakeCli("grok", "echo grok 2.0", "echo 'grok 2.0'");
        var runner = Runner();
        async Task<string?> VersionAsync(string cliName) =>
            (await runner.ProbeProviderAsync(AiProviderIds.Cursor, cliName, refresh: false, CancellationToken.None))!.Version;

        Assert.Equal("grok 2.0", await VersionAsync("grok"));
        Assert.Equal("cursor-agent 1.0", await VersionAsync("cursor-agent"));
        Assert.Equal("grok 2.0", await VersionAsync("grok"));
        Assert.Equal(2, _runner.Requests.Count);
    }

    /// <summary>The name comes from outside the Worker, so only a name the adapter knows is ever looked up.</summary>
    [Theory]
    [InlineData("powershell")]
    [InlineData("..\\grok")]
    public async Task A_cli_name_the_provider_does_not_have_is_never_started(string cliName)
    {
        FakeCli(cliName, "echo 1.0", "echo 1.0");

        var probe = await Runner().ProbeProviderAsync(AiProviderIds.Cursor, cliName, refresh: true, CancellationToken.None);
        var outcome = await Runner().GenerateAsync(AiProviderIds.Cursor, Request with { CliName = cliName }, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(probe!.IsInstalled);
        Assert.Equal(AiGenerationErrorKind.Configuration, outcome.Error);
        Assert.Empty(_runner.Requests);
    }

    /// <summary>From the JSON the App sends to the process: the names of the two request fields are the contract.</summary>
    [Fact]
    public async Task The_requests_of_the_app_carry_the_chosen_cursor_cli_to_the_process()
    {
        FakeCli("grok", $"if \"%1\"==\"--version\" (echo grok 2.0) else (echo {CursorAnswer})", $"if [ \"$1\" = --version ]; then echo 'grok 2.0'; else echo '{CursorAnswer}'; fi");
        FakeCli("agent", "echo agent 1.0", "echo 'agent 1.0'");
        FakeCli("claude", "echo 2.1 (Claude Code)", "echo '2.1 (Claude Code)'");
        var commandLine = new NoCommandLine();
        var hostInfo = new GetHostInfoCommand(commandLine, new CodeGraphCli(commandLine, new NoLifetime(), NullLogger<CodeGraphCli>.Instance) { ExecutableResolver = () => null }, Runner());

        var checkedHost = await hostInfo.ExecuteAsync(Read<GetHostInfoRequest>("GetHostInfo", """{"cursorCliName":"grok"}"""), CancellationToken.None);
        Assert.Equal("grok 2.0", checkedHost.CursorAgentVersion);
        Assert.Equal("2.1 (Claude Code)", checkedHost.ClaudeVersion);

        _runner.Requests.Clear();
        var written = await new GenerateAiTextCommand(Runner()).ExecuteAsync(
            Read<GenerateAiTextRequest>(WorkerHubMethods.GenerateAiText, """{"providerId":"cursor","systemPrompt":"s","userPrompt":"u","jsonSchema":"{}","cursorCliName":"grok"}"""), CancellationToken.None);
        Assert.True(written.Success);
        Assert.Equal(_locator.Paths["grok"], Assert.Single(_runner.Requests).FileName);
    }

    private static T Read<T>(string command, string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return Assert.IsType<T>(new CommandJobFactory().CreateCommandJob("1", command, document.RootElement).CommandJob!.Request);
    }

    private sealed class NoCommandLine : ICommandLineService
    {
        public Task<CommandLineResult> RunAsync(
            string fileName, string arguments, string? workingDirectory = null, string? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null) =>
            Task.FromResult(new CommandLineResult(1, "", ""));

        public Task<CommandLineResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, byte[]? stdin = null, CancellationToken cancellationToken = default,
            bool streamStderrAsStdout = false, bool mirrorFailureOutputAsStderr = false, TimeSpan? timeout = null, TimeSpan? idleTimeout = null) =>
            Task.FromResult(new CommandLineResult(1, "", ""));
    }

    private sealed class NoLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }

    [Fact]
    public async Task Probe_reports_installed_versions_and_missing_clis()
    {
        FakeCli("claude", "echo 2.1.301 (Claude Code)", "echo '2.1.301 (Claude Code)'");

        var probe = await Runner().ProbeAsync(refresh: true, CancellationToken.None);

        var claude = Assert.Single(probe, p => p.ProviderId == AiProviderIds.Claude);
        Assert.True(claude.IsInstalled);
        Assert.Equal("2.1.301 (Claude Code)", claude.Version);
        Assert.True(claude.HasNoTools);
        var cursor = Assert.Single(probe, p => p.ProviderId == AiProviderIds.Cursor);
        Assert.False(cursor.IsInstalled);
        Assert.False(cursor.HasNoTools);
    }

    [Fact]
    public async Task Exactly_one_process_runs_per_generation_and_none_of_them_is_git()
    {
        FakeCli("claude", $"echo {ClaudeSuccessJson}", $"cat >/dev/null; echo '{ClaudeSuccessJson}'");

        await Runner().GenerateAsync(AiProviderIds.Claude, Request, TimeSpan.FromSeconds(30), CancellationToken.None);

        var call = Assert.Single(_runner.Requests);
        Assert.NotEqual("git", Path.GetFileNameWithoutExtension(call.FileName));
    }

    /// <summary>
    /// Runs where a forked child can hold another thread's open file (Linux, macOS). On Windows a child process does
    /// not inherit the handle of a file .NET opened, so the situation of issue 580 cannot arise there.
    /// </summary>
    private sealed class ForkedWriterFactAttribute : FactAttribute
    {
        public ForkedWriterFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath, sourceLineNumber)
        {
            if (OperatingSystem.IsWindows())
                Skip = "Windows child processes do not inherit a file another thread has open for writing.";
        }
    }

    private sealed class FakeLocator : IAiCliExecutableLocator
    {
        public Dictionary<string, string> Paths { get; } = new(StringComparer.Ordinal);

        public string? Find(IReadOnlyList<string> names) =>
            names.Select(n => Paths.GetValueOrDefault(n)).FirstOrDefault(p => p is not null);
    }

    private sealed class RecordingRunner(IBoundedProcessRunner inner) : IBoundedProcessRunner
    {
        /// <summary>A probe asks all CLIs at the same time.</summary>
        public ConcurrentQueue<BoundedProcessRequest> Requests { get; } = [];

        public ConcurrentQueue<BoundedProcessResult> Results { get; } = [];

        public async Task<BoundedProcessResult> RunAsync(BoundedProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            var result = await inner.RunAsync(request, cancellationToken);
            Results.Enqueue(result);
            return result;
        }
    }
}
