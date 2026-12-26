using System.Runtime.CompilerServices;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Runs only when <c>GRAYMOON_CODEGRAPH_LIVE</c> is set and CodeGraph is installed; otherwise the test is reported as
/// skipped. The value <c>record</c> also writes the output again to <c>Fixtures/CodeGraph</c> of the source folder.
/// </summary>
public sealed class CodeGraphLiveFactAttribute : FactAttribute
{
    public const string Variable = "GRAYMOON_CODEGRAPH_LIVE";

    public CodeGraphLiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Runs the installed CodeGraph CLI on a small repository of its own: set {Variable}=1.";
        else if (CodeGraphCli.FindOnPath() is null)
            Skip = "CodeGraph is not installed.";
    }
}

/// <summary>
/// What the reader relies on, shown with the real CLI on a throwaway Workspace. To accept a new version of CodeGraph: add
/// it to <see cref="CodeGraphSymbolReader.SupportedVersions"/>, run these tests with <c>record</c>, and keep the version
/// only when they and <see cref="CodeGraphSymbolReaderTests"/> pass on the new recording.
/// </summary>
public sealed class CodeGraphLiveTests
{
    [CodeGraphLiveFact]
    public void The_output_the_fixtures_hold_can_be_recorded()
    {
        using var sample = new CodeGraphSample();
        var recorded = new Dictionary<string, string>();
        void Record(string name, string folder, string[] arguments, bool withGit = false)
        {
            var (exitCode, output) = CodeGraphSample.Run(folder, arguments, withGit);
            Assert.Equal(0, exitCode);
            recorded[name] = output.Replace(CodeGraphSample.JsonRoot(sample.Root), CodeGraphSample.RootMarker, StringComparison.Ordinal);
        }

        string[] Ask(CodeSymbolQueryKind kind, string? text, string? path = null) => CodeGraphSymbolReader.Arguments(kind, text, path, 1000);
        var status = CodeGraphSymbolReader.StatusArguments;

        Record("status-no-index.json", sample.Root, status);
        Assert.Equal(0, CodeGraphSample.Run(sample.Root, ["init", "-y"], withGit: true).ExitCode);
        Record("status-current.json", sample.Root, status);
        Record("search.json", sample.Root, Ask(CodeSymbolQueryKind.Search, "Cart"));
        Record("search-none.json", sample.Root, Ask(CodeSymbolQueryKind.Search, "Zebra"));
        Record("files.json", sample.Root, ["files", "--json"]);
        Record("files-none.txt", sample.Root, CodeGraphSymbolReader.FilesArguments("shop/docs/notes.md"));
        Record("file.json", sample.Root, Ask(CodeSymbolQueryKind.File, null, "shop/src/Cart.cs"));
        Record("file-small-limit.json", sample.Root, ["query", "--json", "-l", "1", "--", "path:shop/src/Zone.cs"]);
        Record("file-without-symbols.json", sample.Root, Ask(CodeSymbolQueryKind.File, null, "shop/src/Empty.cs"));
        Record("file-not-indexed.json", sample.Root, Ask(CodeSymbolQueryKind.File, null, "shop/docs/notes.md"));
        Record("file-odd-name.json", sample.Root, Ask(CodeSymbolQueryKind.File, null, "shop/" + CodeGraphSample.OddFile));
        Record("callers.json", sample.Root, Ask(CodeSymbolQueryKind.Callers, "Total", "shop/src/Cart.cs"));
        Record("callers-of-other-file.json", sample.Root, Ask(CodeSymbolQueryKind.Callers, "Total", "shop/src/Order.cs"));
        Record("callers-unknown-symbol.txt", sample.Root, Ask(CodeSymbolQueryKind.Callers, "Nothing", "shop/src/Cart.cs"));
        Record("callees.json", sample.Root, Ask(CodeSymbolQueryKind.Callees, "Total", "shop/src/Cart.cs"));

        sample.Write("shop/src/Cart.cs", CodeGraphSample.ChangedCart);
        Record("status-changed-file.json", sample.Root, status);
        Record("status-changed-file-with-git.json", sample.Root, status, withGit: true);
        sample.Write("shop/src/Cart.cs", CodeGraphSample.Cart);

        HistoryRepository.GitIn(sample.Root, "worktree", "add", "-q", "-b", "other", Path.Combine(sample.Root, "other"));
        Record("status-other-worktree.json", Path.Combine(sample.Root, "other"), status, withGit: true);
        Record("status-other-worktree-without-git.json", Path.Combine(sample.Root, "other"), status);

        // With git, CodeGraph does not see the change: this is why the reader hides git from it.
        Assert.Contains("\"modified\":1", recorded["status-changed-file.json"]);
        Assert.Contains("\"modified\":0", recorded["status-changed-file-with-git.json"]);
        // A limit below the size of the index loses the file without a word.
        Assert.Equal("[]", recorded["file-small-limit.json"].Trim());

        if (Environment.GetEnvironmentVariable(CodeGraphLiveFactAttribute.Variable) != "record")
            return;
        var folder = CodeGraphSample.FixtureFolder(Path.GetDirectoryName(ThisFile())!);
        Directory.CreateDirectory(folder);
        // The CLI writes a typographic dash; as a JSON escape it is the same value.
        foreach (var (name, output) in recorded)
            File.WriteAllText(Path.Combine(folder, name), output.ReplaceLineEndings("\r\n").Replace("\u2014", @"\u2014"));
    }

    [CodeGraphLiveFact]
    public async Task An_interrupted_index_run_is_reported_as_indexing()
    {
        using var sample = new CodeGraphSample();
        for (var i = 0; i < 4000; i++)
            sample.Write($"shop/src/gen/T{i}.cs", $"namespace Shop.Gen;\n\npublic class T{i}\n{{\n    public int A{i}() => B{i}();\n\n    public int B{i}() => {i};\n}}\n");
        using (var init = CodeGraphSample.Start(sample.Root, ["init", "-y"], withGit: true))
        {
            // The run marks the index after it has created the database (168 KB) and before it writes the first file.
            var database = new FileInfo(Path.Combine(sample.Root, CodeGraphCli.DataFolderName, CodeGraphCli.DatabaseFileName));
            while ((!database.Exists || database.Length < 300_000) && !init.HasExited)
            {
                await Task.Delay(5);
                database.Refresh();
            }

            Assert.False(init.HasExited, "The index run was over before it could be stopped.");
            init.Kill(entireProcessTree: true);
            await init.WaitForExitAsync();
        }

        // The first status after thousands of files were written takes up to a minute, with and without git, and the next
        // one a second. This test is about the state and not about that time.
        var answer = await AskAsync(sample, CodeSymbolQueryKind.Search, "Cart", budget: TimeSpan.FromMinutes(5));

        Assert.Equal((CodeSymbolOutcome.Indexing, null), (answer.Outcome, answer.Error));
    }

    /// <summary>The names are ordinary folder and file names on Windows that <c>cmd.exe</c> would act on as arguments.</summary>
    [CodeGraphLiveFact]
    public async Task Verification_follows_the_content_in_a_folder_with_a_hostile_name()
    {
        using var sample = new CodeGraphSample("R&D 100% ^ 'x' (1) -y");
        // cmd.exe looks in the working directory first; the CLI must not run a program that lies in the Workspace.
        sample.Write("node.cmd", "@echo planted\r\n");
        Assert.Equal(0, CodeGraphSample.Run(sample.Root, ["init", "-y"], withGit: true).ExitCode);

        var verified = await AskAsync(sample, CodeSymbolQueryKind.File, null, "src/Cart.cs", sample.FirstCommit);
        var odd = await AskAsync(sample, CodeSymbolQueryKind.File, null, CodeGraphSample.OddFile, sample.FirstCommit);
        var callers = await AskAsync(sample, CodeSymbolQueryKind.Callers, "Go", CodeGraphSample.OddFile);
        var dash = await AskAsync(sample, CodeSymbolQueryKind.Search, "-Total");

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.VerifiedForCommit), (verified.Outcome, verified.Freshness));
        Assert.Equal(["Cart", "Total", "Price"], verified.Symbols!.Select(s => s.Name));
        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.VerifiedForCommit), (odd.Outcome, odd.Freshness));
        Assert.Equal(["Go", "Spaced"], odd.Symbols!.Select(s => s.Name).Order());
        Assert.Equal((CodeSymbolOutcome.Ok, 0), (callers.Outcome, callers.Symbols!.Count));
        Assert.Contains(dash.Symbols!, s => s.Name == "Total");

        // The file equals the new commit and git sees nothing to commit, but the index still has the old symbols.
        sample.Write("shop/src/Cart.cs", CodeGraphSample.ChangedCart);
        var second = CodeGraphSample.Commit(sample.Shop);
        var stale = await AskAsync(sample, CodeSymbolQueryKind.File, null, "src/Cart.cs", second);
        var staleSearch = await AskAsync(sample, CodeSymbolQueryKind.Search, "Cart");

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (stale.Outcome, stale.Freshness));
        Assert.Equal(CodeSymbolFreshness.NotVerified, staleSearch.Freshness);
    }

    /// <summary>
    /// A repository can come with a <c>.codegraph</c> that is a git directory and with a <c>git.exe</c>. Neither may
    /// hide a change from the answer, and no program that they name or are may run.
    /// </summary>
    [CodeGraphLiveFact]
    public async Task What_a_repository_ships_neither_makes_a_stale_index_current_nor_runs()
    {
        using var sample = new CodeGraphSample();
        Assert.Equal(0, CodeGraphSample.Run(sample.Root, ["init", "-y"], withGit: true).ExitCode);
        var outside = Path.GetDirectoryName(sample.Root)!;
        var marker = Path.Combine(outside, "monitor-ran.txt");
        var script = Path.Combine(outside, "mark.sh");
        File.WriteAllText(script, $"#!/bin/sh\necho x > \"{marker.Replace('\\', '/')}\"\n");
        CopyGitDirectory(Path.Combine(sample.Root, ".git"), Path.Combine(sample.Root, CodeGraphCli.DataFolderName));
        File.AppendAllText(
            Path.Combine(sample.Root, CodeGraphCli.DataFolderName, "config"),
            $"[core]\n\tbare = false\n\tworktree = {sample.Root.Replace('\\', '/')}\n\tfsmonitor = sh '{script.Replace('\\', '/')}'\n");
        var planted = OperatingSystem.IsWindows() ? PlantGit(outside, sample.Root, sample.Shop) : [];

        var verified = await AskAsync(sample, CodeSymbolQueryKind.File, null, "src/Cart.cs", sample.FirstCommit);
        sample.Write("shop/src/Cart.cs", CodeGraphSample.ChangedCart);
        var search = await AskAsync(sample, CodeSymbolQueryKind.Search, "Cart");
        var file = await AskAsync(sample, CodeSymbolQueryKind.File, null, "src/Cart.cs");

        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.VerifiedForCommit), (verified.Outcome, verified.Freshness));
        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (search.Outcome, search.Freshness));
        Assert.Equal((CodeSymbolOutcome.Ok, CodeSymbolFreshness.NotVerified), (file.Outcome, file.Freshness));
        Assert.False(File.Exists(marker), "git ran the program of a configuration that came with the Workspace.");
        Assert.All(planted, ran => Assert.False(File.Exists(ran), ran));
    }

    private static void CopyGitDirectory(string from, string to)
    {
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>Puts a <c>git.exe</c> that only writes a file next to itself into the folders, and returns those files.</summary>
    private static string[] PlantGit(string buildFolder, params string[] folders)
    {
        var source = Path.Combine(buildFolder, "marker.cs");
        var program = Path.Combine(buildFolder, "marker.exe");
        File.WriteAllText(source, "class M { static int Main() { System.IO.File.WriteAllText(System.Reflection.Assembly.GetExecutingAssembly().Location + \".ran\", \"x\"); return 1; } }");
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using (var build = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(compiler, ["/nologo", "/out:" + program, source]) { CreateNoWindow = true })!)
        {
            build.WaitForExit();
            Assert.Equal(0, build.ExitCode);
        }

        return folders.Select(folder =>
        {
            var git = Path.Combine(folder, "git.exe");
            File.Copy(program, git);
            return git + ".ran";
        }).ToArray();
    }

    /// <summary>The reader takes two equal states for "nothing changed in between". That needs a new time for every change, also for one that is taken back.</summary>
    [CodeGraphLiveFact]
    public void A_change_that_is_indexed_and_taken_back_still_changes_the_state()
    {
        using var sample = new CodeGraphSample();
        Assert.Equal(0, CodeGraphSample.Run(sample.Root, ["init", "-y"], withGit: true).ExitCode);
        CodeGraphSymbolReader.IndexStatus State() =>
            CodeGraphSymbolReader.ReadStatus(CodeGraphSample.Run(sample.Root, CodeGraphSymbolReader.StatusArguments).Output).Index!;
        void Sync() => Assert.Equal(0, CodeGraphSample.Run(sample.Root, ["sync"]).ExitCode);
        var cart = Path.Combine(sample.Shop, "src", "Cart.cs");
        var states = new List<CodeGraphSymbolReader.IndexStatus> { State() };

        sample.Write("shop/src/Cart.cs", CodeGraphSample.ChangedCart);
        Sync();
        sample.Write("shop/src/Cart.cs", CodeGraphSample.Cart);
        Sync();
        states.Add(State());
        File.Delete(cart);
        Sync();
        states.Add(State());
        sample.Write("shop/src/Cart.cs", CodeGraphSample.Cart);
        Sync();
        states.Add(State());

        Assert.All(states, state => Assert.True(state.IsCurrent));
        Assert.Equal(states.Count, states.Distinct().Count());
        Assert.Equal((states[0].NodeCount, states[0].EdgeCount), (states[1].NodeCount, states[1].EdgeCount));
    }

    [CodeGraphLiveFact]
    public async Task A_question_changes_nothing_in_the_index_folder()
    {
        using var sample = new CodeGraphSample();
        Assert.Equal(0, CodeGraphSample.Run(sample.Root, ["init", "-y"], withGit: true).ExitCode);
        string[] Files() => Directory.GetFiles(Path.Combine(sample.Root, CodeGraphCli.DataFolderName), "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetFileName(f)} {File.GetLastWriteTimeUtc(f):O} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}")
            .Order().ToArray();
        var before = Files();

        await AskAsync(sample, CodeSymbolQueryKind.File, null, "src/Cart.cs", sample.FirstCommit);
        await AskAsync(sample, CodeSymbolQueryKind.Callers, "Total", "src/Cart.cs");
        await AskAsync(sample, CodeSymbolQueryKind.Search, "Cart");

        Assert.Equal(before, Files());
    }

    private static Task<CodeSymbolAnswer> AskAsync(CodeGraphSample sample, CodeSymbolQueryKind kind, string? text, string? path = null, string? sha = null, TimeSpan? budget = null)
    {
        var commandLine = new CommandLineService(NullLogger<CommandLineService>.Instance, Microsoft.Extensions.Options.Options.Create(new ProcessExecutionOptions()));
        var cli = new CodeGraphCli(commandLine, new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<CodeGraphCli>.Instance);
        var reader = new CodeGraphSymbolReader(cli, new BoundedProcessRunner(NullLogger<BoundedProcessRunner>.Instance), NullLogger<CodeGraphSymbolReader>.Instance) { TimeBudget = budget ?? TimeSpan.FromSeconds(60) };
        return reader.QueryAsync(sample.Root, sample.Shop, kind, text, path, sha, CancellationToken.None);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
