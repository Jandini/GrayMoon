using System.Reflection;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>The bar with the Feature selector tells the page which context to show. An answer of an earlier choice does not.</summary>
public sealed class ContextBarChoiceTests
{
    private static readonly WorkspaceFeatureContextId A = new(2), B = new(3), Special = new(1);

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_repair_or_roll_back_that_ends_leaves_a_page_that_shows_another_Feature(bool isRolledBack, bool isStillShown)
    {
        var bar = new Bar(isStillShown ? A : B);
        bar.OpenPanel(A);
        if (isRolledBack)
            bar.Contexts.Answers["GetRequiredAsync"] = _ => throw new InvalidOperationException("Feature context 2 was not found.");

        await bar.CallAsync("OnFeatureStatusChangedAsync");

        Assert.Equal(!isStillShown ? [] : isRolledBack ? [Special] : [A], bar.Taken);
        Assert.Equal(isStillShown && isRolledBack ? "/workspaces/1" : "/workspaces/1?context=9", new Uri(bar.Address.Uri).PathAndQuery);
        // The panel is about a Feature that is gone.
        Assert.Equal(!isRolledBack, bar.IsPanelOpen);
    }

    [Fact]
    public async Task A_roll_back_that_ends_closes_no_panel_of_another_Feature()
    {
        var bar = new Bar(B);
        bar.OpenPanel(A);
        bar.Contexts.Answers["GetRequiredAsync"] = _ =>
        {
            bar.OpenPanel(B);
            throw new InvalidOperationException("Feature context 2 was not found.");
        };

        await bar.CallAsync("OnFeatureStatusChangedAsync");

        Assert.True(bar.IsPanelOpen);
    }

    [Fact]
    public async Task A_repair_that_ends_while_another_Feature_is_being_chosen_does_not_take_the_page_back()
    {
        var bar = new Bar(A);
        bar.OpenPanel(A);
        var stored = bar.HoldStoreOf(B);
        var choice = bar.ChooseAsync(B);

        await bar.CallAsync("OnFeatureStatusChangedAsync");
        stored.SetResult();
        await choice;

        Assert.Equal([B], bar.Taken);
    }

    [Fact]
    public async Task Of_two_choices_the_page_takes_the_last_one_and_that_one_is_stored_also_when_the_first_is_slow()
    {
        var bar = new Bar(null);
        var stored = bar.HoldStoreOf(A);
        var first = bar.ChooseAsync(A);
        var second = bar.ChooseAsync(B);

        stored.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal([B], bar.Taken);
        Assert.Equal(B, bar.Stored);
        Assert.EndsWith("?context=3", bar.Address.Uri);
    }

    [Fact]
    public async Task A_choice_whose_store_failed_does_not_stop_the_next_one()
    {
        var bar = new Bar(null);
        var stored = bar.HoldStoreOf(A);
        var first = bar.ChooseAsync(A);
        var second = bar.ChooseAsync(B);

        stored.SetException(new IOException("The disk is full."));
        await first;
        await second;

        Assert.Equal([B], bar.Taken);
        Assert.Equal(B, bar.Stored);
        // The person wants the other one by now, and has it.
        Assert.Empty(bar.Toasts.Toasts);
    }

    /// <summary>An exception that leaves the click ends the circuit, and everything the tab showed with it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_choice_that_cannot_be_stored_is_said_and_the_page_stays_as_it_is(bool isInTheMenu)
    {
        var bar = new Bar(A);
        bar.HoldStoreOf(B).SetException(new IOException("The disk is full."));

        await (isInTheMenu ? bar.ClickInTheMenuAsync(B) : bar.ChooseAsync(B));

        Assert.Empty(bar.Taken);
        Assert.EndsWith("?context=9", bar.Address.Uri);
        Assert.Contains("Could not switch", Assert.Single(bar.Toasts.Toasts).Message);
        // It is over: what the bar does next is about the Feature that is shown.
        bar.OpenPanel(A);
        await bar.CallAsync("OnFeatureStatusChangedAsync");
        Assert.Equal([A], bar.Taken);
    }

    /// <summary>The first choice was stored and never shown, because of the second one. That one cannot be stored.</summary>
    [Fact]
    public async Task After_two_choices_the_page_shows_what_is_stored_also_when_the_last_one_could_not_be()
    {
        var bar = new Bar(Special);
        var stored = bar.HoldStoreOf(A);
        bar.HoldStoreOf(B).SetException(new IOException("The disk is full."));
        var first = bar.ChooseAsync(A);
        var second = bar.ChooseAsync(B);

        stored.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(A, bar.Stored);
        Assert.Equal([A], bar.Taken);
        Assert.EndsWith("?context=2", bar.Address.Uri);
        Assert.Single(bar.Toasts.Toasts);
    }

    /// <summary>The menu also lists the Features of other Workspaces.</summary>
    [Fact]
    public async Task A_Feature_of_another_Workspace_that_cannot_be_stored_is_said_and_the_address_stays()
    {
        var bar = new Bar(A);
        bar.HoldStoreOf(B).SetException(new IOException("The disk is full."));

        await bar.ClickInOtherWorkspaceAsync(B);

        Assert.EndsWith("?context=9", bar.Address.Uri);
        Assert.Contains("Could not switch", Assert.Single(bar.Toasts.Toasts).Message);
    }

    [Fact]
    public async Task A_choice_that_is_stored_after_the_page_was_left_changes_no_address()
    {
        var bar = new Bar(A);
        var stored = bar.HoldStoreOf(B);
        var choice = bar.ChooseAsync(B);

        bar.Leave();
        stored.SetResult();
        await choice;

        Assert.Empty(bar.Taken);
        Assert.EndsWith("?context=9", bar.Address.Uri);
    }

    /// <summary>The toast goes away by itself. What the person has to know stays in the corner until it is closed.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("No index.")]
    public async Task The_warning_of_a_created_Feature_stays_in_the_message_corner(string? warning)
    {
        var bar = new Bar(Special);

        await bar.CallAsync("OnFeatureCreatedAsync", new CreateFeatureResult { Success = true, ContextId = A, Warning = warning });

        Assert.Equal([A], bar.Taken);
        Assert.Equal("Feature created.", Assert.Single(bar.Toasts.Toasts).Message);
        Assert.Equal(warning is null ? [] : [(MessageSeverity.Warning, warning)], bar.Corner.Results.Select(r => (r.Severity, r.Text!)));
    }

    private sealed class Bar
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly WorkspaceContextBar _bar = new();
        private readonly Recorder<IWorkspaceSelectedFeatureContextService> _store = Recorder<IWorkspaceSelectedFeatureContextService>.Create();
        private readonly Dictionary<WorkspaceFeatureContextId, TaskCompletionSource> _held = [];

        public Bar(WorkspaceFeatureContextId? shown)
        {
            Contexts.Answers["GetRequiredAsync"] = args => Task.FromResult(new WorkspaceFeatureContextInfo { ContextId = (WorkspaceFeatureContextId)args[0]!, WorkspaceId = 1, IsSpecialWorkspace = false, LifecycleState = "Ready" });
            Contexts.Answers["GetOrCreateSpecialWorkspaceContextIdAsync"] = _ => Task.FromResult(Special);
            _store.Answers["SetSelectedAsync"] = args => StoreAsync((WorkspaceFeatureContextId)args[1]!);
            Address.NavigateTo("/workspaces/1?context=9");
            Set("ContextResolver", Contexts.Service);
            Set("SelectedContextService", _store.Service);
            Set("Navigation", Address);
            Set("ToastService", Toasts);
            Set("Corner", Corner);
            Set("Logger", NullLogger<WorkspaceContextBar>.Instance);
            Set("WorkspaceId", 1);
            Set("SelectedContextId", shown);
            Set("SelectedContextIdChanged", new EventCallback<WorkspaceFeatureContextId>(null, (WorkspaceFeatureContextId id) => { Taken.Add(id); Set("SelectedContextId", id); }));
        }

        public Recorder<IWorkspaceFeatureContextResolver> Contexts { get; } = Recorder<IWorkspaceFeatureContextResolver>.Create();
        public RepositoriesPageFixture.Navigation Address { get; } = new();
        public List<WorkspaceFeatureContextId> Taken { get; } = [];
        public WorkspaceFeatureContextId? Stored { get; private set; }
        public bool IsPanelOpen => (bool)Field("_featureStatusVisible").GetValue(_bar)!;

        public void OpenPanel(WorkspaceFeatureContextId of)
        {
            Field("_featureStatusContextId").SetValue(_bar, of);
            Field("_featureStatusVisible").SetValue(_bar, true);
        }

        public TaskCompletionSource HoldStoreOf(WorkspaceFeatureContextId id) => _held[id] = new();

        public ToastService Toasts { get; } = new();

        public MessageCornerService Corner { get; } = new();

        public Task ClickInTheMenuAsync(WorkspaceFeatureContextId id) => MenuAsync("SelectAsync", Info(id));

        public Task ClickInOtherWorkspaceAsync(WorkspaceFeatureContextId id) => MenuAsync("SwitchToWorkspaceFeatureAsync", 2, Info(id));

        private Task MenuAsync(string method, params object[] args)
        {
            var menu = new WorkspaceFeatureSelector { OnChosen = new EventCallback<WorkspaceFeatureContextInfo>(null, (WorkspaceFeatureContextInfo c) => ChooseAsync(c.ContextId)) };
            foreach (var (name, value) in new (string, object)[] { ("SelectedContextService", _store.Service), ("Navigation", Address), ("ToastService", Toasts), ("Logger", NullLogger<WorkspaceFeatureSelector>.Instance) })
                typeof(WorkspaceFeatureSelector).GetProperty(name, All)!.SetValue(menu, value);
            return (Task)typeof(WorkspaceFeatureSelector).GetMethod(method, All)!.Invoke(menu, args)!;
        }

        private static WorkspaceFeatureContextInfo Info(WorkspaceFeatureContextId id) => new() { ContextId = id, WorkspaceId = 1, IsSpecialWorkspace = false, LifecycleState = "Ready" };

        public Task ChooseAsync(WorkspaceFeatureContextId id) => CallAsync("SelectContextAsync", id, false);

        public Task CallAsync(string method, params object?[] args) => (Task)typeof(WorkspaceContextBar).GetMethod(method, All)!.Invoke(_bar, args)!;

        public void Leave() => (_bar as IDisposable)?.Dispose();

        private async Task StoreAsync(WorkspaceFeatureContextId id)
        {
            if (_held.TryGetValue(id, out var held))
                await held.Task;
            Stored = id;
        }

        private static FieldInfo Field(string name) => typeof(WorkspaceContextBar).GetField(name, All)!;

        private void Set(string name, object? value) => typeof(WorkspaceContextBar).GetProperty(name, All)!.SetValue(_bar, value);
    }
}
