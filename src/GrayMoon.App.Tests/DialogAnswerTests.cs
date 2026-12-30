using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchActivity;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

/// <summary>
/// A dialog that waits between the click and its answer answers for the context it was opened in, or not at all: it can be
/// closed meanwhile, or opened again for something else.
/// </summary>
public sealed class DialogAnswerTests
{
    private static readonly WorkspaceFeatureContextId A = new(1), B = new(2);

    [Theory]
    [InlineData(typeof(BranchModal), "closed")]
    [InlineData(typeof(BranchModal), "opened again")]
    [InlineData(typeof(BranchModal), "another context")]
    [InlineData(typeof(BranchModal), "left")]
    [InlineData(typeof(PrepareWorkspaceModal), "closed")]
    [InlineData(typeof(PrepareWorkspaceModal), "opened again")]
    [InlineData(typeof(PrepareWorkspaceModal), "another context")]
    [InlineData(typeof(PrepareWorkspaceModal), "left")]
    public async Task Create_answers_nothing_when_the_dialog_is_gone_before_the_branches_are_counted(Type dialog, string meanwhile)
    {
        await using var rig = new Rig(dialog);
        await rig.OpenAsync(A);
        var create = await rig.CreateAsync("feature/a");

        if (meanwhile is "left")
            await rig.LeaveAsync();
        else if (meanwhile is "another context")
            await rig.ShowAsync(true, B);
        else
            await rig.ShowAsync(false, A);
        if (meanwhile is "opened again")
        {
            await rig.ShowAsync(true, A);
            // The new dialog is a new question: it does not wait for the old one, and nothing is in it.
            Assert.False((bool)rig.Field("isCreating")!);
        }

        rig.Count.SetResult(BranchHttpOutcome.Ok(new BranchExistsCount { Count = 0 }));
        await create;

        Assert.Empty(rig.Answers);
        Assert.False((bool)rig.Field("showBranchExistsConfirmation")!);
    }

    [Theory]
    [InlineData(typeof(BranchModal), 0, 1)]
    [InlineData(typeof(BranchModal), 2, 0)]
    [InlineData(typeof(PrepareWorkspaceModal), 0, 1)]
    [InlineData(typeof(PrepareWorkspaceModal), 2, 0)]
    public async Task Create_answers_when_the_dialog_is_still_there_and_asks_first_when_the_branch_exists(Type dialog, int existing, int answers)
    {
        await using var rig = new Rig(dialog);
        await rig.OpenAsync(A);
        var create = await rig.CreateAsync("feature/a");
        rig.Count.SetResult(BranchHttpOutcome.Ok(new BranchExistsCount { Count = existing }));
        await create;

        Assert.Equal(answers, rig.Answers.Count);
        Assert.Equal(existing > 0, rig.Field("showBranchExistsConfirmation"));
    }

    /// <summary>Not known is not zero: the branch can be there, and its checkout was not agreed to.</summary>
    [Theory]
    [InlineData(typeof(BranchModal))]
    [InlineData(typeof(PrepareWorkspaceModal))]
    public async Task Create_does_not_start_when_the_branches_cannot_be_counted(Type dialog)
    {
        await using var rig = new Rig(dialog);
        await rig.OpenAsync(A);
        var create = await rig.CreateAsync("feature/a");
        rig.Count.SetException(new IOException("database is locked"));
        await create;

        Assert.Empty(rig.Answers);
        Assert.Contains("could not be checked", (string)rig.Field("errorMessage")!);
    }

    [Fact]
    public async Task Prepare_gives_the_context_it_was_opened_in_with_its_answer()
    {
        await using var rig = new Rig(typeof(PrepareWorkspaceModal));
        await rig.OpenAsync(B);
        var create = await rig.CreateAsync("feature/a");
        rig.Count.SetResult(BranchHttpOutcome.Ok(new BranchExistsCount { Count = 0 }));
        await create;
        Assert.Equal(B, Assert.IsType<PrepareWorkspaceRequest>(Assert.Single(rig.Answers)).ContextId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_selection_that_was_read_after_the_file_view_closed_configures_nothing(bool isClosed)
    {
        var read = new TaskCompletionSource();
        var js = new MapBrowser { Wait = name => name == "fileViewer.getSelection" ? read.Task : Task.CompletedTask };
        js.Answer("fileViewer.getSelection", _ => "1.2.3");
        var answers = new List<string?>();
        await using var rig = new Rig(typeof(ViewFileModal), js);
        var parameters = new Dictionary<string, object?>
        {
            ["IsVisible"] = true,
            ["File"] = new WorkspaceFileDto { FileId = 1, FileName = "a.txt", FilePath = "a.txt" },
            ["OnConfigure"] = new EventCallback<string?>(null, answers.Add),
        };
        await rig.Renderer.RenderAsync<ViewFileModal>(parameters);
        var configure = await rig.CallAsync("ConfigureAsync");

        if (isClosed)
            await rig.Renderer.SetParametersAsync(new(parameters) { ["IsVisible"] = false });
        read.SetResult();
        await configure;

        Assert.Equal(isClosed ? [] : ["1.2.3"], answers);
    }

    [Fact]
    public async Task The_file_view_says_in_place_of_the_text_why_the_Worker_refuses_a_file()
    {
        await using var rig = new Rig(typeof(ViewFileModal));
        rig.Worker.Respond("GetFileContents", new { errorMessage = "The path leaves the repository through a link." });
        await rig.Renderer.RenderAsync<ViewFileModal>(new()
        {
            ["IsVisible"] = true,
            ["WorkspaceRoot"] = "root",
            ["File"] = new WorkspaceFileDto { FileId = 1, FileName = "a.txt", FilePath = "shared/a.txt", RepositoryName = "Api" },
        });

        await rig.Renderer.HtmlWhenAsync(html => html.Contains("The path leaves the repository through a link.", StringComparison.Ordinal));
        Assert.Equal("GetFileContents", Assert.Single(rig.Worker.Calls).Command);
    }

    /// <summary>The panel went on to another Feature while the repair of the first one ran.</summary>
    [Fact]
    public async Task The_end_of_a_repair_does_not_close_the_status_of_another_Feature()
    {
        await using var rig = new Rig(typeof(FeatureStatusPanel));
        var repaired = new TaskCompletionSource<RepairFeatureResult>();
        rig.Features.Answers["RepairFeatureAsync"] = _ => repaired.Task;
        rig.Features.Answers["GetFeatureStatusAsync"] = args => Task.FromResult<FeatureStatusSnapshot?>(new("f" + ((WorkspaceFeatureContextId)args[0]!).Value, null, false, []));
        var (closed, changed) = (0, 0);
        var parameters = new Dictionary<string, object?>
        {
            ["IsVisible"] = true, ["FeatureContextId"] = A,
            ["OnClose"] = new EventCallback(null, () => { closed++; }), ["OnChanged"] = new EventCallback(null, () => { changed++; }),
        };
        await rig.Renderer.RenderAsync<FeatureStatusPanel>(parameters);
        var repair = await rig.CallAsync("RepairAsync");

        await rig.Renderer.SetParametersAsync(new(parameters) { ["FeatureContextId"] = B });
        repaired.SetResult(new(true, null, []));
        await repair;

        Assert.Equal((0, 1), (closed, changed));
        Assert.Equal("f2", rig.Field("_featureName"));
    }

    /// <summary>The Feature is repaired without a repository that was being added. The dialog is the only place that says so.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repair_that_could_not_add_a_repository_keeps_the_status_open(bool isStillAdmitting)
    {
        await using var rig = new Rig(typeof(FeatureStatusPanel));
        rig.Features.Answers["RepairFeatureAsync"] = _ => Task.FromResult(new RepairFeatureResult(true, null, []) { StillAdmitting = isStillAdmitting ? ["web"] : [] });
        rig.Features.Answers["GetFeatureStatusAsync"] = _ => Task.FromResult<FeatureStatusSnapshot?>(new("f", null, false, []));
        var closed = 0;
        await rig.Renderer.RenderAsync<FeatureStatusPanel>(new()
        {
            ["IsVisible"] = true, ["FeatureContextId"] = A, ["OnClose"] = new EventCallback(null, () => { closed++; }),
        });

        await await rig.CallAsync("RepairAsync");

        Assert.Equal(isStillAdmitting ? 0 : 1, closed);
    }

    [Fact]
    public async Task A_repair_with_a_warning_keeps_the_status_open_and_shows_it()
    {
        await using var rig = new Rig(typeof(FeatureStatusPanel));
        rig.Features.Answers["RepairFeatureAsync"] = _ => Task.FromResult(new RepairFeatureResult(true, null, []) { Warning = "No index." });
        rig.Features.Answers["GetFeatureStatusAsync"] = _ => Task.FromResult<FeatureStatusSnapshot?>(new("f", null, false, []));
        var closed = 0;
        await rig.Renderer.RenderAsync<FeatureStatusPanel>(new()
        {
            ["IsVisible"] = true, ["FeatureContextId"] = A, ["OnClose"] = new EventCallback(null, () => { closed++; }),
        });

        await rig.Renderer.ClickAsync("Repair");

        Assert.Equal(0, closed);
        Assert.Contains("No index.", await rig.Renderer.HtmlAsync(), StringComparison.Ordinal);
        Assert.Empty(rig.Corner.Results);
    }

    /// <summary>The panel shows another Feature by then, so the message corner says it.</summary>
    [Fact]
    public async Task The_warning_of_a_repair_is_not_lost_when_the_panel_shows_another_Feature()
    {
        await using var rig = new Rig(typeof(FeatureStatusPanel));
        var repaired = new TaskCompletionSource<RepairFeatureResult>();
        rig.Features.Answers["RepairFeatureAsync"] = _ => repaired.Task;
        rig.Features.Answers["GetFeatureStatusAsync"] = args => Task.FromResult<FeatureStatusSnapshot?>(new("f" + ((WorkspaceFeatureContextId)args[0]!).Value, null, false, []));
        var parameters = new Dictionary<string, object?> { ["IsVisible"] = true, ["FeatureContextId"] = A };
        await rig.Renderer.RenderAsync<FeatureStatusPanel>(parameters);
        var repair = await rig.CallAsync("RepairAsync");

        await rig.Renderer.SetParametersAsync(new(parameters) { ["FeatureContextId"] = B });
        repaired.SetResult(new(true, null, []) { Warning = "No index." });
        await repair;

        var card = Assert.Single(rig.Corner.Results);
        Assert.Equal((MessageSeverity.Warning, "Feature f1 repaired.", "No index."), (card.Severity, card.Title, card.Text));
        Assert.DoesNotContain("No index.", await rig.Renderer.HtmlAsync(), StringComparison.Ordinal);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Type _dialog;
        private readonly ServiceProvider _services;
        private readonly Created _created = new();

        public ComponentTestRenderer Renderer { get; }
        public Recorder<IWorkspaceFeatureOperations> Features { get; } = Recorder<IWorkspaceFeatureOperations>.Create();
        public TaskCompletionSource<BranchHttpOutcome> Count { get; } = new();
        public List<object> Answers { get; } = [];
        public FakeWorkerBridge Worker { get; } = new() { IsWorkerConnected = true };
        private IComponent Dialog => _created.All.Single(c => c.GetType() == _dialog);

        public Rig(Type dialog, MapBrowser? js = null)
        {
            _dialog = dialog;
            var branches = Recorder<IWorkspaceBranchOperations>.Create();
            branches.Answers["CountReposWithLocalBranchAsync"] = _ => Count.Task;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IJSRuntime>(js ?? new MapBrowser());
            services.AddSingleton<IComponentActivator>(_created);
            services.AddSingleton(branches.Service);
            services.AddSingleton<IToastService, ToastService>();
            services.AddSingleton<MessageCornerService>();
            services.AddSingleton(Features.Service);
            services.AddSingleton<IWorkerBridge>(Worker);
            services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), Worker));
            _services = services.BuildServiceProvider();
            Renderer = new ComponentTestRenderer(_services);
        }

        private Dictionary<string, object?> Parameters(bool isVisible, WorkspaceFeatureContextId context) => new()
        {
            ["IsVisible"] = isVisible,
            ["WorkspaceId"] = 1,
            ["ContextId"] = context,
            [_dialog == typeof(BranchModal) ? "OnCreateBranch" : "OnCreate"] = _dialog == typeof(BranchModal)
                ? new EventCallback<(string, string, bool, WorkspaceFeatureContextId?)>(null, ((string, string, bool, WorkspaceFeatureContextId?) a) => Answers.Add(a))
                : new EventCallback<PrepareWorkspaceRequest>(null, (PrepareWorkspaceRequest a) => Answers.Add(a)),
        };

        public Task OpenAsync(WorkspaceFeatureContextId context) => _dialog == typeof(BranchModal)
            ? Renderer.RenderAsync<BranchModal>(Parameters(true, context))
            : Renderer.RenderAsync<PrepareWorkspaceModal>(Parameters(true, context));

        public Task ShowAsync(bool isVisible, WorkspaceFeatureContextId context) => Renderer.SetParametersAsync(Parameters(isVisible, context));

        public Task LeaveAsync() => Renderer.Dispatcher.InvokeAsync(() => ((IDisposable)Dialog).Dispose());

        /// <summary>Clicks Create; the task ends with the answer of the dialog.</summary>
        public async Task<Task> CreateAsync(string name)
        {
            await Renderer.Dispatcher.InvokeAsync(() => _dialog.GetField("newBranchName", Private)!.SetValue(Dialog, name));
            return await CallAsync("CreateAsync");
        }

        public async Task<Task> CallAsync(string method)
        {
            Task? called = null;
            await Renderer.Dispatcher.InvokeAsync(() => { called = (Task)_dialog.GetMethod(method, Private)!.Invoke(Dialog, null)!; });
            return called!;
        }

        public MessageCornerService Corner => _services.GetRequiredService<MessageCornerService>();

        public object? Field(string name) => _dialog.GetField(name, Private)!.GetValue(Dialog);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await _services.DisposeAsync();
        }

        private const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

        private sealed class Created : IComponentActivator
        {
            public List<IComponent> All { get; } = [];

            public IComponent CreateInstance(Type componentType)
            {
                var component = (IComponent)Activator.CreateInstance(componentType)!;
                All.Add(component);
                return component;
            }
        }
    }
}
