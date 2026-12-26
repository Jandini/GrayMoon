using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// The small Workspace the CodeGraph output in <c>Fixtures/CodeGraph</c> was recorded from, laid out like a real one:
/// the root repository ignores the repository <c>shop</c>, and <c>codegraph.json</c> includes it in the index.
/// </summary>
internal sealed class CodeGraphSample : IDisposable
{
    public const string Cart = "namespace Shop;\n\npublic class Cart\n{\n    public int Total() => Price(2);\n\n    public int Price(int count) => count * 3;\n}\n";
    public const string ChangedCart = "namespace Shop;\n\npublic class Cart\n{\n    public int Sum() => 1;\n}\n";
    public const string OddFile = "src/My Shop & Co.cs";

    private readonly string _parent = TestDirectory.Create("codegraph-sample");

    /// <param name="folder">Name of the context root, for names that are special to a shell.</param>
    public CodeGraphSample(string folder = "ws")
    {
        Root = Path.Combine(_parent, folder);
        Shop = Path.Combine(Root, "shop");
        GitTemplateCache.CopyTo("codegraph-sample", Root, Build);
        FirstCommit = Head(Shop);
    }

    private static void Build(string root)
    {
        void Put(string path, string content) => WriteFile(root, path, content);

        var shop = Path.Combine(root, "shop");
        GitScenarios.CommittedRepository(root);
        GitScenarios.CommittedRepository(shop);
        Put(".gitignore", "/.codegraph/\n/shop/\n");
        Put("codegraph.json", "{ \"include\": [\"shop/\"] }\n");
        Put("shop/src/Cart.cs", Cart);
        Put("shop/src/Order.cs", "namespace Shop;\n\npublic class Order\n{\n    public int Pay(Cart cart) => cart.Total();\n}\n");
        Put("shop/" + OddFile, "namespace Shop;\n\npublic class Spaced { public void Go() { } }\n");
        Put("shop/src/Empty.cs", "// nothing\n");
        // Sorts after ten other symbols, which is all that CodeGraph looks at with a limit of 1.
        Put("shop/src/Zone.cs", "public class Zone { }\n");
        Put("shop/docs/notes.md", "# notes\n");
        Commit(root);
        Commit(shop);
    }

    public string Root { get; }
    public string Shop { get; }

    /// <summary>The commit of <c>shop</c> the index was built from.</summary>
    public string FirstCommit { get; }

    public void Write(string path, string content) => WriteFile(Root, path, content);

    private static void WriteFile(string root, string path, string content)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    public static string Commit(string repository)
    {
        HistoryRepository.GitIn(repository, "add", "-A");
        HistoryRepository.GitIn(repository, "commit", "-q", "-m", "change");
        return Head(repository);
    }

    private static string Head(string repository) => HistoryRepository.GitIn(repository, "rev-parse", "HEAD").Trim();

    /// <summary>Makes the root look indexed, for tests that answer for the CLI themselves.</summary>
    public void PretendIndexed()
    {
        Directory.CreateDirectory(Path.Combine(Root, CodeGraphCli.DataFolderName));
        File.WriteAllText(Path.Combine(Root, CodeGraphCli.DataFolderName, CodeGraphCli.DatabaseFileName), "");
    }

    /// <summary>A recorded output, with the root of this sample in place of the recorded one.</summary>
    public string Recorded(string name) =>
        File.ReadAllText(Path.Combine(FixtureFolder(AppContext.BaseDirectory), name)).Replace(RootMarker, JsonRoot(Root), StringComparison.Ordinal);

    public const string RootMarker = "{root}";

    public static string FixtureFolder(string testProject) => Path.Combine(testProject, "Fixtures", "CodeGraph", CodeGraphSymbolReader.SupportedVersions[^1]);

    public static string JsonRoot(string root) => JsonSerializer.Serialize(root).Trim('"');

    /// <summary>Runs the installed CLI in <paramref name="workingDirectory"/> with the environment of the reader, unless a test says otherwise.</summary>
    public static (int ExitCode, string Output) Run(string workingDirectory, string[] arguments, bool withGit = false)
    {
        using var process = Start(workingDirectory, arguments, withGit);
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginErrorReadLine();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    public static Process Start(string workingDirectory, string[] arguments, bool withGit)
    {
        var start = new ProcessStartInfo(CodeGraphCli.FindOnPath()!, arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in CodeGraphSymbolReader.ReadEnvironment())
        {
            if (value is null)
                start.Environment.Remove(name);
            else
                start.Environment[name] = value;
        }

        if (withGit)
            start.Environment.Remove("GIT_DIR");
        return Process.Start(start)!;
    }

    public void Dispose() => TestDirectory.Delete(_parent);
}
