using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GrayMoon.Worker.Tests.Conventions;

/// <summary>
/// The App and Worker tests are selected by area: the area is the folder of the file and its namespace, and
/// <c>[Trait("Category", "Slow")]</c> on a class leaves the class out. A test outside of this is in no selection, so nobody
/// runs it before CI does. The tests of one class run in parallel too, which a lost runner file would end without a failure.
/// </summary>
public sealed class TestAreaConventionTests
{
    private const string SupportFolder = "Support";
    private const string RunnerFile = "xunit.runner.json";
    private const string SlowMark = """[Trait("Category", "Slow")]""";

    private static readonly string[] AppAreas =
        ["Activity", "Agents", "Changes", "Conventions", "Database", "Documents", "Features", "GitHub", "Infra", "Policy", "Repos", "Sync", "Ui"];

    private static readonly string[] WorkerAreas =
        ["Agents", "Changes", "Conventions", "Documents", "Features", "Git", "Infra", "Repos", "Sync"];

    private static readonly Dictionary<string, string[]> Areas = new(StringComparer.Ordinal)
    {
        ["GrayMoon.App.Tests"] = AppAreas,
        ["GrayMoon.Worker.Tests"] = WorkerAreas,
    };

    /// <summary>By its name, so that an own attribute counts. The name can have a namespace, and other attributes can stand before it.</summary>
    private static readonly Regex TestAttribute = new(@"\[(?:[^\]\r\n]*,\s*)?(?:global::)?(?:\w+\.)*\w*(?:Fact|Theory)\w*\s*[\](,]");

    /// <summary>At the start of the line: an indented one is in a text that a test uses as source.</summary>
    private static readonly Regex Namespace = new(@"^namespace\b[ \t]*(?<name>[\w.]*)[ \t]*(?<end>;?)", RegexOptions.Multiline);

    private static readonly Regex TraitLine = new(@"^.*\b(?:Assembly)?Trait(?:Attribute)?\s*\(.*$", RegexOptions.Multiline);

    [Fact]
    public void Every_test_is_in_its_area()
    {
        var files = Sources();
        Assert.True(files.Count >= 100, "The scan found almost no test files; it is broken.");
        foreach (var (project, areas) in Areas)
        {
            foreach (var area in areas)
            {
                Assert.True(files.Any(f => f.File.StartsWith($"{project}/{area}/", StringComparison.Ordinal) && TestAttribute.IsMatch(f.Text)),
                    $"{project}/{area} has no test: the scan is broken, or the area is gone and must leave the list here.");
            }
        }

        AssertNone(files.SelectMany(f => FaultsOf(f.File, f.Text)));
    }

    [Fact]
    public void The_tests_of_one_class_run_in_parallel()
    {
        AssertNone(Areas.Keys.SelectMany(project =>
        {
            var folder = Path.Combine(SourceFolder(), project);
            var runner = Path.Combine(folder, RunnerFile);
            return ParallelFaultsOf(project, File.Exists(runner) ? File.ReadAllText(runner) : null, File.ReadAllText(Path.Combine(folder, project + ".csproj")));
        }));
    }

    [Theory]
    [InlineData("GrayMoon.App.Tests/FooTests.cs", "GrayMoon.App.Tests")]
    [InlineData("GrayMoon.App.Tests/Mcp/FooTests.cs", "GrayMoon.App.Tests.Mcp")]
    [InlineData("GrayMoon.App.Tests/Sync/Pages/FooTests.cs", "GrayMoon.App.Tests.Sync")]
    [InlineData("GrayMoon.Worker.Tests/Ui/FooTests.cs", "GrayMoon.Worker.Tests.Ui")]
    public void A_file_outside_the_areas_is_reported(string file, string ns)
    {
        var fault = Assert.Single(FaultsOf(file, TestFile(ns)));

        Assert.StartsWith($"{file}: not in an area folder. Move it to one of: A", fault, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("namespace GrayMoon.App.Tests;")]
    [InlineData("namespace GrayMoon.App.Tests.Changes;")]
    [InlineData("namespace GrayMoon.App.Tests.Sync.Pages;")]
    [InlineData("namespace GrayMoon.App.Tests.Sync\n{\n}")]
    [InlineData("namespace GrayMoon.App.Tests.Sync;\nnamespace GrayMoon.App.Tests.Sync;")]
    [InlineData("")]
    public void A_namespace_that_is_not_the_one_of_the_area_is_reported(string declaration)
    {
        var fault = Assert.Single(FaultsOf("GrayMoon.App.Tests/Sync/FooTests.cs", declaration + "\n\npublic sealed class FooTests;"));

        Assert.Equal("GrayMoon.App.Tests/Sync/FooTests.cs: wrong namespace. Use exactly one: namespace GrayMoon.App.Tests.Sync;", fault);
    }

    [Theory]
    [InlineData("namespace GrayMoon.App.Tests;\n\npublic sealed class Foo\n{\n    [Fact]\n    public void A() { }\n}", "a test")]
    [InlineData("namespace GrayMoon.App.Tests;\n\npublic sealed class Foo\n{\n    [Xunit.Theory(Skip = \"x\")]\n    public void A() { }\n}", "a test")]
    [InlineData("namespace GrayMoon.App.Tests;\n\npublic sealed class Foo\n{\n    [Obsolete, WindowsFact]\n    public void A() { }\n}", "a test")]
    [InlineData("namespace GrayMoon.App.Tests;\n\npublic abstract class FooTests;", "a test")]
    [InlineData("namespace GrayMoon.App.Tests.Support;\n\npublic sealed class Foo;", "wrong namespace")]
    public void A_test_or_an_own_namespace_in_Support_is_reported(string text, string fault) =>
        Assert.StartsWith($"GrayMoon.App.Tests/Support/Foo.cs: {fault}", Assert.Single(FaultsOf("GrayMoon.App.Tests/Support/Foo.cs", text)), StringComparison.Ordinal);

    [Theory]
    [InlineData("[Trait(\"Category\", \"Long\")]")]
    [InlineData("[Trait(\"Area\", \"Sync\")]")]
    [InlineData("[Trait(Names.Category, \"Slow\")]")]
    [InlineData("[Xunit.Trait(\"Category\", \"Long\")]")]
    [InlineData("[TraitAttribute(\"Category\", \"Long\")]")]
    [InlineData("    [Fact, Trait(\"Category\", \"Long\")]")]
    [InlineData("    [Trait(\"Category\", \"Slow\")]")]
    [InlineData("[assembly: AssemblyTrait(\"Category\", \"Slow\")]")]
    public void Another_trait_and_a_mark_on_a_method_are_reported(string line)
    {
        foreach (var (file, ns) in new[] { ("GrayMoon.Worker.Tests/Git/FooTests.cs", "GrayMoon.Worker.Tests.Git"), ("GrayMoon.Common.Tests/FooTests.cs", "GrayMoon.Common.Tests") })
        {
            var fault = Assert.Single(FaultsOf(file, $"namespace {ns};\n\n{line}\npublic sealed class FooTests;"));

            Assert.StartsWith($"{file}(3): wrong trait.", fault, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void What_follows_the_rules_is_not_reported()
    {
        Assert.Empty(FaultsOf("GrayMoon.App.Tests/Sync/FooTests.cs", "using X;\r\n\r\n" + TestFile("GrayMoon.App.Tests.Sync").Replace("\n", "\r\n")));
        Assert.Empty(FaultsOf("GrayMoon.Worker.Tests/Git/FooTests.cs", $"namespace GrayMoon.Worker.Tests.Git;\n\n// [Trait(\"Category\", \"Long\")]\n{SlowMark}\npublic sealed class FooTests;"));
        Assert.Empty(FaultsOf("GrayMoon.App.Tests/Support/Foo.cs", "namespace GrayMoon.App.Tests;\n\n// [Fact]\npublic sealed class FooFactAttribute : FactAttribute;"));
        Assert.Empty(FaultsOf("GrayMoon.App.Tests/Support/GlobalUsings.cs", "global using X;"));
        Assert.Empty(FaultsOf("GrayMoon.Common.Tests/FooTests.cs", TestFile("GrayMoon.Common.Tests")));
        Assert.Empty(ParallelFaultsOf("P", """{ "parallelMode": "all" }""", ProjectFile("""<None Update="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" />""")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ }")]
    [InlineData("""{ "parallelMode": "collections" }""")]
    public void A_runner_file_without_the_parallel_mode_is_reported(string? runner)
    {
        var fault = Assert.Single(ParallelFaultsOf("P", runner, ProjectFile("""<None Update="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" />""")));

        Assert.Equal("""P/xunit.runner.json: the tests of one class do not run in parallel. The file must exist and hold "parallelMode": "all".""", fault);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""<None Update="xunit.runner.json" />""")]
    [InlineData("""<None Update="xunit.runner.json" CopyToOutputDirectory="Never" />""")]
    [InlineData("""<None Update="other.json" CopyToOutputDirectory="PreserveNewest" />""")]
    public void A_runner_file_that_is_not_copied_is_reported(string item)
    {
        var fault = Assert.Single(ParallelFaultsOf("P", """{ "parallelMode": "all" }""", ProjectFile(item)));

        Assert.StartsWith("P/P.csproj: xunit.runner.json is not in the output folder", fault, StringComparison.Ordinal);
    }

    private static string TestFile(string ns) => $"namespace {ns};\n\npublic sealed class FooTests\n{{\n    [Fact]\n    public void A() {{ }}\n}}\n";

    private static string ProjectFile(string item) => $"<Project><ItemGroup>{item}</ItemGroup></Project>";

    /// <param name="file">Below <c>src</c>, with forward slashes.</param>
    private static IEnumerable<string> FaultsOf(string file, string text)
    {
        // Line comments are ignored. The line numbers stay.
        text = Regex.Replace(text.ReplaceLineEndings("\n"), @"(?<![:""'/\w])//[^\n]*", "");

        var parts = file.Split('/');
        var project = parts[0];
        if (Areas.TryGetValue(project, out var areas))
        {
            var folder = string.Join('/', parts[1..^1]);
            var namespaces = Namespace.Matches(text);
            if (folder == SupportFolder)
            {
                if (TestAttribute.IsMatch(text) || Regex.IsMatch(text, @"\bclass\s+\w+Tests\b"))
                    yield return $"{file}: a test, or a class with a name that ends in Tests, in {SupportFolder}. Move it to one of: {string.Join(", ", areas)}.";
                if (namespaces.Count > 0 && !IsOnly(namespaces, project))
                    yield return $"{file}: wrong namespace. Use: namespace {project};";
            }
            else if (!areas.Contains(folder))
            {
                yield return $"{file}: not in an area folder. Move it to one of: {string.Join(", ", areas)}. A file without a test can also go to {SupportFolder}.";
            }
            else if (!IsOnly(namespaces, $"{project}.{folder}"))
            {
                yield return $"{file}: wrong namespace. Use exactly one: namespace {project}.{folder};";
            }
        }

        // The examples of this file are no traits.
        if (parts[^1] == nameof(TestAreaConventionTests) + ".cs")
            yield break;
        foreach (Match line in TraitLine.Matches(text))
        {
            // Not indented, so it is on a class and not on a method.
            if (line.Value.TrimEnd() != SlowMark)
                yield return $"{file}({text.AsSpan(0, line.Index).Count('\n') + 1}): wrong trait. The only one is {SlowMark}, on a line of its own before the class, never on a method.";
        }
    }

    private static bool IsOnly(MatchCollection namespaces, string expected) =>
        namespaces.Count == 1 && namespaces[0].Groups["name"].Value == expected && namespaces[0].Groups["end"].Length == 1;

    private static IEnumerable<string> ParallelFaultsOf(string project, string? runner, string projectFile)
    {
        var isParallel = false;
        if (runner is not null)
        {
            using var json = JsonDocument.Parse(runner);
            isParallel = json.RootElement.TryGetProperty("parallelMode", out var mode) && mode.ValueKind == JsonValueKind.String && mode.GetString() == "all";
        }

        if (!isParallel)
            yield return $"""{project}/{RunnerFile}: the tests of one class do not run in parallel. The file must exist and hold "parallelMode": "all".""";

        var isCopied = XDocument.Parse(projectFile).Descendants().Any(item =>
            ((string?)item.Attribute("Update") ?? (string?)item.Attribute("Include")) == RunnerFile
            && (string?)item.Attribute("CopyToOutputDirectory") is "PreserveNewest" or "Always");
        if (!isCopied)
            yield return $"""{project}/{project}.csproj: {RunnerFile} is not in the output folder, so it has no effect. Add <None Update="{RunnerFile}" CopyToOutputDirectory="PreserveNewest" />.""";
    }

    private static void AssertNone(IEnumerable<string> faults)
    {
        var found = faults.ToList();
        Assert.True(found.Count == 0, "The rules for test areas are in AGENTS.md, \"Test setup conventions\"." + Environment.NewLine + string.Join(Environment.NewLine, found));
    }

    private static List<(string File, string Text)> Sources()
    {
        var src = SourceFolder();
        return Areas.Keys.Append("GrayMoon.Common.Tests")
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(src, project), "*.cs", SearchOption.AllDirectories))
            .Select(path => (Path: path, File: Path.GetRelativePath(src, path).Replace('\\', '/')))
            .Where(f => f.File.Split('/')[1] is not ("bin" or "obj" or "Fixtures" or "TestAssets"))
            .Select(f => (f.File, File.ReadAllText(f.Path)))
            .ToList();
    }

    private static string SourceFolder([CallerFilePath] string thisFile = "")
    {
        // The build output can live outside the repository (--artifacts-path), so fall back to this source file.
        foreach (var origin in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(thisFile)! })
        {
            for (var folder = new DirectoryInfo(origin); folder is not null; folder = folder.Parent)
            {
                if (File.Exists(Path.Combine(folder.FullName, "GrayMoon.slnx")))
                    return Path.Combine(folder.FullName, "src");
            }
        }

        throw new InvalidOperationException("GrayMoon.slnx was not found above the test output or the test source.");
    }
}
