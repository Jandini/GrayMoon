using System.Reflection;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Tests.Conventions;

/// <summary>
/// At a commit the Changes page can only read commits (branch-activity, BA-10). The list and the viewer of a commit are kept so by what they can reach, not
/// by the buttons that are left out: these tests fail when someone gives them a service, a Worker command or a callback that can change a repository or read
/// the working tree.
/// </summary>
public sealed class HistoricalChangesIsolationConventionTests
{
    /// <summary>All of the code that shows a commit. A new file of it belongs here.</summary>
    private static readonly string[] Sources =
    [
        "Components/Changes/ChangesCommitHead.razor",
        "Components/Changes/ChangesCommitStop.cs",
        "Components/Changes/ChangesViewer.razor",
        "Components/Changes/ChangesViewer.razor.cs",
        "Components/Changes/CommitChangesReader.cs",
        "Components/Changes/CommitListSource.cs",
        "Components/Changes/CommitViewerSource.cs",
        "Components/Changes/StartViewerSource.cs",
        "Components/GitChanges/HistoricalChangesRows.razor",
        "Components/GitChanges/HistoricalChangesRows.razor.cs",
        "Services/GitChanges/GitRevisionWorkerClient.cs",
        "Services/GitChanges/HistoricalChangesReadService.cs",
        "Services/GitChanges/HistoricalMarkdownRenderer.cs",
        "Services/GitChanges/MarkdownBeforeLinks.cs",
        "Services/GitChanges/MarkdownHtmlDiff.cs",
        "Services/GitChanges/MarkdownImageData.cs",
        "Services/GitChanges/MarkdownProseDiffService.cs",
        "Services/GitChanges/RevisionAssetSource.cs",
        "Services/GitChanges/RevisionComparisonCache.cs",
        "Services/GitChanges/RevisionImageEmbedder.cs",
    ];

    /// <summary>What may be injected into the viewer: services that only show something. What it reads from comes with the stop.</summary>
    private static readonly string[] AllowedServices =
        ["IJSRuntime", "ILogger`1", "IToastService", "WorkerNoticeService"];

    private static readonly string[] AllowedCommands = ["CompareGitRevisions", "GetGitRevisionFile", "GetGitRevisionFileDiff"];

    private static readonly Regex Forbidden = new(
        @"IGitChangesWorkerClient|IWorkspaceGitChangesOperations|\w*Operations\b(?!Tests)|StartPageJob\w*|StartScanJob|StartWorkspaceJob|StartJob|IBackgroundJobService"
        + @"|GetFileContents|GetFileTextAsync|WorkingTreeAssetSource|MarkdownImageEmbedder|\.EmbedAsync|EndpointRouteBuilder|HttpClient|CommandLineService|System\.Diagnostics|Process\.Start"
        + @"|SaveChangesAsync|ExecuteUpdate\w*|ExecuteDelete\w*|ExecuteSql\w*|\bFile\.\w+\(|\bDirectory\.\w+\("
        + @"|\b(?:On)?(?:Stage|Unstage|Discard|Commit)\w*(?:Async)?\s*(?:=""|\()",
        RegexOptions.Compiled);

    private static string Read(string source) =>
        ConventionSource.WithoutLineComments(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, source)));

    /// <summary>A record of the contract is named CommitGone or Commit, and a class or the key of a row can begin so; only a call or a bound attribute that commits counts.</summary>
    private static List<string> Violations(string text) =>
        Forbidden.Matches(Regex.Replace(text, @"@\*.*?\*@|\b(?:class|new) Commit\w+", "", RegexOptions.Singleline)).Select(m => m.Value).Where(v => v is not ("CommitGone(" or "CommitListSource(" or "CommitKeyOf(")).ToList();

    [Fact]
    public void No_source_of_the_historical_view_names_a_mutation_or_the_working_tree()
    {
        var violations = Sources.SelectMany(s => Violations(Read(s)).Select(v => $"{s}: {v}")).ToList();
        Assert.True(violations.Count == 0, "The historical Changes view must not reach a mutation or the working tree:\n" + string.Join('\n', violations));
    }

    [Theory]
    [InlineData("[Inject] private IWorkspaceGitChangesOperations Operations { get; set; }")]
    [InlineData("<GitChangesTree OnStage=\"StageAsync\" />")]
    [InlineData("await client.DiscardAsync(a)")]
    [InlineData("workerBridge.SendCommandAsync(\"GetFileContents\", x)")]
    [InlineData("embedder.EmbedAsync(html, path)")]
    [InlineData("class X(MarkdownImageEmbedder embedder)")]
    [InlineData("class X(IHttpClientFactory clients)")]
    [InlineData("await db.SaveChangesAsync(ct)")]
    [InlineData("File.ReadAllText(path)")]
    public void The_scan_finds_a_mistake(string code) => Assert.NotEmpty(Violations(code));

    [Fact]
    public void Every_file_of_the_historical_view_is_checked()
    {
        var found = ConventionSource.Files(ConventionSource.AppDirectory, ".razor", ".cs").Select(ConventionSource.Relative)
            .Where(f => Path.GetFileName(f).StartsWith("Historical", StringComparison.Ordinal) || Path.GetFileName(f).StartsWith("Revision", StringComparison.Ordinal));
        Assert.Empty(found.Except(Sources));
    }

    [Fact]
    public void The_viewer_injects_only_what_cannot_change_anything()
    {
        Assert.Equal(AllowedServices, Injected(typeof(ChangesViewer)));

        static string[] Injected(Type component) => component
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(p => p.GetCustomAttribute<InjectAttribute>() is not null)
            .Select(p => p.PropertyType.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    [Fact]
    public void The_reads_and_the_preview_are_built_from_reads_only()
    {
        Assert.Equal(["IHistoricalChangesReadService", "MarkdownProseDiffService"], Dependencies<HistoricalMarkdownRenderer>());
        Assert.Empty(Dependencies<MarkdownProseDiffService>());
        Assert.Equal(["IReviewSource", "HistoricalMoment", "HistoricalSide"], Dependencies<RevisionAssetSource>());
        Assert.Equal(["BranchActivityProjectionStore", "IDbContextFactory`1", "GitRevisionWorkerClient", "RevisionComparisonCache"], Dependencies<HistoricalChangesReadService>());
        // A new member of the contract is a new thing a person can do from history: decide here that it only reads.
        Assert.Equal(
            ["GetChangeTreeAsync", "GetFileAsync", "GetFileDiffAsync", "IsOnBranchAsync", "OpenCommitAsync", "OpenSideCommitAsync", "OpenStartAsync", "OpenStepAsync"],
            Members<IHistoricalChangesReadService>());
    }

    /// <summary>The viewer shows files of a commit and of Now. What it can reach itself only shows something, and each of its sources only reads.</summary>
    [Fact]
    public void The_viewer_of_the_single_view_and_its_sources_only_read()
    {
        Assert.All(InjectedWithBase(typeof(ChangesViewer)), p => Assert.Contains(p.PropertyType.Name, AllowedServices));
        Assert.Empty(new[] { "ChangesViewer.razor", "ChangesViewer.razor.cs", "ViewerContracts.cs", "WorkingViewerSource.cs" }.SelectMany(f => Violations(Read("Components/Changes/" + f))));
        Assert.Equal(["FindNewsAsync", "OpenAsync", "add_Renewed", "get_Comparison", "get_IsFixed", "get_Name", "remove_Renewed"], Members<IFileViewerSource>().Order(StringComparer.Ordinal));
        Assert.Equal(["CommitChangesReader", "IHistoricalChangesReadService", "HistoricalMarkdownRenderer"], Dependencies<CommitViewerSource>());
        Assert.Equal(["Int32", "WorkspaceFeatureContextId", "IHistoricalChangesReadService", "HistoricalMarkdownRenderer"], Dependencies<StartViewerSource>());
        Assert.Equal(["IReviewSource", "HistoricalMoment", "HistoricalComparison", "ILogger"], Dependencies<CommitChangesReader>());
        Assert.Equal(["Int32", "WorkspaceFeatureContextId", "WorkingFileReader"], Dependencies<WorkingViewerSource>());

        // The files of Now come from a client that can do more: this is the only question it asks.
        var reader = Read("Services/GitChanges/WorkingFileReader.cs");
        Assert.Equal(["GetDiffAsync"], Regex.Matches(reader, @"\bchanges\.(\w+)").Select(m => m.Groups[1].Value).Distinct());
        Assert.DoesNotMatch("SendCommandAsync|SaveChangesAsync|ExecuteUpdate|ExecuteDelete", reader);
    }

    private static string[] Dependencies<T>() => Assert.Single(typeof(T).GetConstructors()).GetParameters().Select(p => p.ParameterType.Name).ToArray();

    private static string[] Members<T>() => typeof(T).GetInterfaces().Append(typeof(T)).SelectMany(t => t.GetMethods()).Select(m => m.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Nothing in the review of uncommitted files can stage, unstage, discard or commit: all it can ask for is in these lists.</summary>
    [Fact]
    public void The_review_of_uncommitted_files_is_built_from_reads_only()
    {
        Assert.Equal(["FindEndAsync", "GetChangeTreeAsync", "GetFileAsync", "GetFileDiffAsync", "OpenAsync"], Members<IUncommittedChangesReadService>());
        Assert.Equal(
            ["BranchActivityProjectionStore", "PendingFilesReader", "IDbContextFactory`1", "IWorkspaceBranchActivityOperations", "IHistoricalChangesReadService"],
            Dependencies<UncommittedChangesReadService>());
        Assert.Equal(["EnsureWatchedAsync", "GetPendingDiffAsync", "GetPendingFileAsync", "RequestRefreshAsync"], Members<GrayMoon.Application.BranchActivity.IWorkspaceBranchActivityOperations>());
        Assert.Empty(Violations(Read("Services/GitChanges/UncommittedChangesReadService.cs").Replace("IWorkspaceBranchActivityOperations", "")));

        // The facade has a client that can do more: these are the only two questions it asks the Worker.
        var facade = Read("Services/Application/WorkspaceBranchActivityOperations.cs");
        Assert.Equal(["GetDiffAsync"], Regex.Matches(facade, @"\bchanges\.(\w+)").Select(m => m.Groups[1].Value));
        Assert.Equal(["GetFileContents"], Regex.Matches(facade, @"SendCommandAsync\(\s*""(\w+)""").Select(m => m.Groups[1].Value));
        Assert.Single(Regex.Matches(facade, "SendCommandAsync"));
        Assert.Contains("GitDiffComparison.WorkingTree", facade);
    }

    [Fact]
    public void The_images_of_the_preview_come_from_the_source_they_are_given_and_from_nowhere_else()
    {
        // Static and without state: there is no service it could hold, and what it is given is all it has.
        foreach (var type in new[] { typeof(RevisionImageEmbedder), typeof(MarkdownImageData) })
        {
            Assert.True(type is { IsAbstract: true, IsSealed: true }, $"{type.Name} must stay static.");
            Assert.All(
                type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic),
                f => Assert.True(f.IsLiteral || f.FieldType == typeof(Regex), $"{type.Name}.{f.Name} holds a {f.FieldType.Name}."));
        }

        var embed = Assert.Single(typeof(RevisionImageEmbedder).GetMethods(BindingFlags.Static | BindingFlags.Public));
        Assert.Equal(
            ["String", "String", "IMarkdownAssetSource", "String", "IDictionary`2", "CancellationToken"], embed.GetParameters().Select(p => p.ParameterType.Name));
        // The renderer gives it the files of a commit, and only the client of the three commands knows the Worker.
        Assert.Contains("new RevisionAssetSource(reader, moment, side)", Read("Services/GitChanges/HistoricalMarkdownRenderer.cs"));
        Assert.Equal(["Services/GitChanges/GitRevisionWorkerClient.cs"], Sources.Where(s => Read(s).Contains("IWorkerBridge", StringComparison.Ordinal)));
    }

    private static string Script(params string[] path) =>
        ConventionSource.WithoutLineComments(File.ReadAllText(Path.Combine([ConventionSource.AppDirectory, .. path]))).Replace("\r", "");

    /// <summary>One statement: nothing can touch the HTML after the sanitizer, and every way out of the renderer ends there.</summary>
    [Fact]
    public void The_sanitizer_is_the_last_step_of_every_historical_document()
    {
        var renderer = Read("Services/GitChanges/HistoricalMarkdownRenderer.cs").Replace("\r", "");
        var finish = Regex.Match(renderer, @"MarkdownProseDiffResult Finish\(.*?\n    \}\n", RegexOptions.Singleline).Value;

        Assert.EndsWith("return new() { Success = true, Html = sanitizer.Sanitize(html) };\n    }\n", finish);
        Assert.Single(Regex.Matches(finish, @"\breturn\b"));
        // Both public ways to a document; what is returned before Finish is a failure without HTML.
        var publicRenders = Regex.Matches(renderer, @"public async Task<MarkdownProseDiffResult> RenderAsync\(.*?\n    \}\n", RegexOptions.Singleline).Select(m => m.Value).ToList();
        Assert.Equal(2, publicRenders.Count);
        Assert.All(publicRenders, r => Assert.Matches(@"return (?:result\.Success \? )?Finish\(", r));
        Assert.Equal(["after", "before", "Finish(mode", "result.Success"], publicRenders.SelectMany(r => Regex.Matches(r, @"return ([^ ;]+)").Select(m => m.Groups[1].Value)).Order(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A diagram can name addresses in more ways than text can be searched for. The barrier is the frame: that it is used, that
    /// it is away from the page, that its policy loads nothing, and that what comes back never is markup of the page.
    /// </summary>
    [Fact]
    public void A_diagram_from_history_is_drawn_where_nothing_can_be_loaded_and_comes_back_as_an_image()
    {
        var component = Read("Components/GitChanges/MarkdownDiffViewer.razor.cs");
        Assert.Equal(2, Regex.Matches(component, "bool isolateDiagrams = true").Count);
        Assert.Contains("positionKey, restorePosition, isolateDiagrams)", component);
        Assert.Contains("positionKey, isolateDiagrams, isOtherVersion)", component);

        var viewer = Script("Components", "GitChanges", "MarkdownDiffViewer.razor.js");
        // Who says nothing gets the frame, for each document. Only the views of the working tree opt out.
        Assert.Equal(2, Regex.Matches(viewer, "const isIsolated = isolateDiagrams !== false;").Count);
        // A document is drawn as what it is, whatever the viewer shows by then.
        Assert.Equal(["isIsolated", "isIsolated, root = entry.el", "isIsolated, staging"],
            Regex.Matches(viewer, @"renderMermaidIn\(entry, ([^)]*)\)").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["Components/Pages/WorkspaceDocuments.Reading.cs"],
            ConventionSource.Files(ConventionSource.AppDirectory, ".razor", ".cs").Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bisolateDiagrams\s*:\s*(?!true\b)"))
                .Select(ConventionSource.Relative).Order(StringComparer.Ordinal));
        // The viewer of the Changes page takes it from the document, and only one of the working files says so.
        Assert.Equal(["Components/Changes/WorkingViewerSource.cs"], ConventionSource.Files(ConventionSource.AppDirectory, ".razor", ".cs").Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bIsIsolated\s*=>\s*(?!\s|true\b)"))
            .Select(ConventionSource.Relative));
        // Mermaid is loaded into the page in the other branch only, and drawInPage needs it.
        Assert.Contains("if (isIsolated) {\n            frame = await openFrameFor(entry);\n            if (!frame) {\n                return;\n            }\n        } else {\n            mermaid = await ensureMermaidLoaded();\n        }", viewer);
        Assert.Contains("mermaid = image ? null : await ensureMermaidLoaded();", viewer);
        Assert.Equal(2, Regex.Matches(viewer, @"= (?:image \? null : )?await ensureMermaidLoaded\(\)").Count);
        Assert.Contains("securityLevel: 'strict'", Regex.Match(viewer, @"const MERMAID_CONFIG = \{.*?\n\};", RegexOptions.Singleline).Value);
        Assert.Contains("openDiagramFrame({ ...MERMAID_CONFIG })", viewer);
        Assert.Single(Regex.Matches(viewer, "securityLevel"));

        var frame = Script("wwwroot", "js", "diagram-frame.js");
        Assert.Equal("allow-scripts", Assert.Single(Regex.Matches(frame, @"setAttribute\('sandbox', '([^']*)'\)")).Groups[1].Value);
        Assert.Single(Regex.Matches(frame, "createElement\\('iframe'\\)"));
        Assert.Equal(
            ["default-src 'none'", "script-src 'nonce-${nonce}'", "style-src 'unsafe-inline'", "img-src data:", "font-src data:", "base-uri 'none'", "form-action 'none'"],
            Regex.Matches(Regex.Match(frame, @"const policy = \[(.*?)\]", RegexOptions.Singleline).Groups[1].Value, @"(?m)^\s*(?<q>[""'`])(?<directive>.*)\k<q>,$").Select(m => m.Groups["directive"].Value));
        // The policy stands before the first script.
        Assert.Matches(@"<head><meta charset=""utf-8""><meta http-equiv=""Content-Security-Policy"" content=""\$\{policy\}"">`\s*\+ `<script nonce", frame);
        Assert.Contains("e.source === frame.contentWindow && e.origin === 'null' && e.data?.id === id", frame);
        // The text of a diagram goes through the channel of the first document. The one message to the window carries none.
        Assert.Equal(["postMessage(null, '*', [port2])", "postMessage({ id, source, config })"], Regex.Matches(frame, @"(?:opened\.contentWindow|requests)\.(postMessage\(.*?\));").Select(m => m.Groups[1].Value));
        Assert.Equal(2, Regex.Matches(frame, @"opened\.onload = ").Count);

        // Outside of the function that runs in the frame, text of the frame only becomes the address of an image or text.
        var inPage = Regex.Replace(frame, @"\nfunction frameMain\(\) \{.*?\n\}\n", "\n", RegexOptions.Singleline);
        Assert.NotEqual(frame, inPage);
        Assert.DoesNotMatch("innerHTML|outerHTML|insertAdjacentHTML|DOMParser|document\\.write|createContextualFragment", inPage);
        Assert.Contains("image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg);", inPage);
    }

    /// <summary>The options object of the one editor the viewer creates, and every later change of its options.</summary>
    [Fact]
    public void The_diff_viewer_creates_a_read_only_editor_and_never_makes_it_writable()
    {
        var script = ConventionSource.WithoutLineComments(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "GitDiffViewer.razor.js"))).Replace("\r", "");
        var options = Assert.Single(Regex.Matches(script, @"createDiffEditor\(container, \{(?<options>.*?)\n    \}\);", RegexOptions.Singleline)).Groups["options"].Value;

        Assert.Matches(@"(?m)^\s*readOnly: true,$", options);
        Assert.Matches(@"(?m)^\s*originalEditable: false,$", options);
        Assert.DoesNotContain("...", options);
        Assert.Single(Regex.Matches(script, "readOnly", RegexOptions.IgnoreCase));
        Assert.Single(Regex.Matches(script, "Editable"));
        Assert.DoesNotMatch(@"monaco\.editor\.create\(", script);
        // Later only these: the options of a caller are taken over one by one, never as they are.
        Assert.Equal(["{ occurrencesHighlight: 'off' }", "{ occurrencesHighlight: 'singleFile' }", "{ renderSideBySide: sideBySide }", "update"], Regex.Matches(script, @"updateOptions\((?<what>[^)]*)\)").Select(m => m.Groups["what"].Value));
        Assert.Equal(["ignoreTrimWhitespace", "renderSideBySide", "wordWrap"], Regex.Matches(script, @"\bupdate\.(\w+) =").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Only_the_three_commands_that_read_commits_are_sent()
    {
        var all = string.Concat(Sources.Select(Read));
        Assert.Equal(AllowedCommands, Regex.Matches(all, @"WorkerHubMethods\.(\w+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal));
        // Through the one place that takes the name from the list above.
        Assert.Equal("command", Assert.Single(Regex.Matches(all, @"SendCommandAsync\((\w+|"")")).Groups[1].Value);
    }

    /// <summary>A private property of a base class is not among the properties of the class itself.</summary>
    private static List<PropertyInfo> InjectedWithBase(Type component)
    {
        var found = new List<PropertyInfo>();
        for (var type = component; type != typeof(ComponentBase); type = type!.BaseType)
            found.AddRange(type!.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly).Where(p => p.GetCustomAttribute<InjectAttribute>() is not null));
        return found;
    }

    [Fact]
    public void The_shared_components_are_used_read_only()
    {
        // The list is the one of Now too. It has actions only for a source that says its files can be changed, and in no case for a row of a commit.
        var panel = Read("Components/Changes/ChangesListPanel.razor") + Read("Components/Changes/ChangesListPanel.razor.cs");
        Assert.Contains("Actions=\"@(CanChangeFiles ? Actions : ChangeListActions.None)\"", Regex.Match(panel, @"<GitChangesTree\b.*?/>", RegexOptions.Singleline).Value);
        Assert.Contains("bool CanChangeFiles => Stop.IsNow && !_isKept && _shownFiles is { CanBeChanged: true };", panel);
        Assert.Contains("bool CanBeChanged => false;", Read("Components/Changes/ChangesContracts.cs"));
        Assert.Equal(["Components/Changes/WorkingListSource.cs"], ConventionSource.Files(ConventionSource.AppDirectory, ".razor", ".cs")
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bbool CanBeChanged => true")).Select(ConventionSource.Relative));
        var tree = Read("Components/GitChanges/GitChangesTree.razor");
        Assert.Contains("bool HasActions(GitChangesTreeRow row) => Actions == ChangeListActions.All && !row.IsOfCommit;", tree);
        var view = Read("Components/Changes/ChangesViewer.razor");
        // Another component can bring its own services and shortcuts: look at it before adding it here.
        Assert.Equal(
            ["Actions", "Callout", "GitDiffViewer", "MarkdownDiffViewer"],
            Regex.Matches(view, @"<([A-Z]\w+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal));
        Assert.DoesNotMatch(@"@on(?!click\b)\w+", view);
        foreach (var viewer in new[] { typeof(GitDiffViewer), typeof(MarkdownDiffViewer) })
        {
            Assert.All(
                InjectedWithBase(viewer),
                p => Assert.Contains(p.PropertyType.Name, AllowedServices));
            Assert.Contains(InjectedWithBase(viewer), p => p.PropertyType == typeof(Microsoft.JSInterop.IJSRuntime));
        }
    }
}
