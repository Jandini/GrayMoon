using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests;

// The only way to click an element without a browser is to read the render tree, whose types Blazor calls its own.
#pragma warning disable BL0006

/// <summary>
/// Renders a page as a circuit would (after-render included), reads its current HTML and clicks or changes its elements,
/// those of its child components included. Child components named in <c>stubs</c> are left out. No browser, no CSS.
/// </summary>
internal sealed class ComponentTestRenderer : StaticHtmlRenderer
{
    public ComponentTestRenderer(IServiceProvider services) : base(services, NullLoggerFactory.Instance)
    {
        // As in a circuit: without it a component that focuses its element after a render throws.
        if (services.GetService(typeof(IJSRuntime)) is IJSRuntime js)
            ElementReferenceContext = new WebElementReferenceContext(js);
    }

    private Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent _root;
    private int _rootId;
    private IComponent? _page;

    /// <summary>Renders <typeparamref name="TPage"/> and waits for its first load, after-render included.</summary>
    public async Task RenderAsync<TPage>(Dictionary<string, object?>? parameters = null) where TPage : IComponent
    {
        await Dispatcher.InvokeAsync(async () =>
        {
            var page = _page = InstantiateComponent(typeof(TPage));
            _root = BeginRenderingComponent(page, ParameterView.FromDictionary(parameters ?? []));
            _rootId = GetComponentState(page).ComponentId;
            await _root.QuiescenceTask;
        });
    }

    /// <summary>Declared here so the tests do not name the render tree's own type to dispose it.</summary>
    public new ValueTask DisposeAsync() => base.DisposeAsync();

    /// <summary>The HTML now, with entities decoded so a test compares the text a person reads.</summary>
    public Task<string> HtmlAsync() => Dispatcher.InvokeAsync(() => System.Net.WebUtility.HtmlDecode(_root.ToHtmlString()));

    /// <summary>Waits until the page shows what a background event made it load; the event itself never waits for the page.</summary>
    public async Task<string> HtmlWhenAsync(Func<string, bool> ready)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var html = await HtmlAsync();
            if (ready(html))
                return html;
            await Task.Delay(25);
        }

        throw new TimeoutException("The page never showed what was expected:" + Environment.NewLine + await HtmlAsync());
    }

    /// <summary>The texts of the selected options, in page order.</summary>
    public static IReadOnlyList<string> SelectedOptions(string html) =>
        System.Text.RegularExpressions.Regex.Matches(html, "<option[^>]*\\sselected[^>]*>(?<text>[^<]*)</option>").Select(m => m.Groups["text"].Value).ToList();

    public Task ClickAsync(string buttonText) =>
        DispatchAsync("onclick", (name, _, text) => name == "button" && text == buttonText, new MouseEventArgs());

    /// <summary>Clicks the one button with this <c>aria-label</c> (an icon button has no text).</summary>
    public Task ClickLabelledAsync(string label) =>
        DispatchAsync("onclick", (name, attributes, _) => name == "button" && attributes.GetValueOrDefault("aria-label") as string == label, new MouseEventArgs());

    /// <summary>
    /// The press on the button as the browser shows it now, for later. As in a circuit, it is taken after another render only until the browser has shown
    /// that one: see <see cref="BrowserShows"/>.
    /// </summary>
    public Func<Task> KeptClickLabelled(string label) => KeptClick((attributes, _) => attributes.GetValueOrDefault("aria-label") as string == label);

    /// <summary>The same for the button with this text.</summary>
    public Func<Task> KeptClick(string buttonText) => KeptClick((_, text) => text == buttonText);

    private Func<Task> KeptClick(Func<IReadOnlyDictionary<string, object?>, string, bool> select)
    {
        var handler = FindHandler("onclick", (name, attributes, text) => name == "button" && select(attributes, text));
        return () => Dispatcher.InvokeAsync(() => DispatchEventAsync(handler, null, new MouseEventArgs()));
    }

    /// <summary>Clicks the one button whose attributes match.</summary>
    public Task ClickWhereAsync(Func<IReadOnlyDictionary<string, object?>, bool> select) =>
        DispatchAsync("onclick", (name, attributes, _) => name == "button" && select(attributes), new MouseEventArgs());

    /// <summary>Changes the one checkbox with this id.</summary>
    public Task CheckAsync(string id, bool value) =>
        DispatchAsync("onchange", (name, attributes, _) => name == "input" && attributes.GetValueOrDefault("id") as string == id, new ChangeEventArgs { Value = value });

    /// <summary>Gives the rendered component new parameters, as its page does.</summary>
    public Task SetParametersAsync(Dictionary<string, object?> parameters) =>
        Dispatcher.InvokeAsync(() => _page!.SetParametersAsync(ParameterView.FromDictionary(parameters)));

    public Task SelectAsync(Func<IReadOnlyDictionary<string, object?>, bool> select, string value) =>
        DispatchAsync("onchange", (name, attributes, _) => name == "select" && select(attributes), new ChangeEventArgs { Value = value });

    /// <summary>Presses a key in the one element that listens for keys and matches.</summary>
    public Task PressAsync(string key, Func<IReadOnlyDictionary<string, object?>, bool> select) =>
        DispatchAsync("onkeydown", (_, attributes, _) => select(attributes), new KeyboardEventArgs { Key = key });

    private Task DispatchAsync(string eventName, Func<string, IReadOnlyDictionary<string, object?>, string, bool> matches, EventArgs args) =>
        Dispatcher.InvokeAsync(async () =>
        {
            var handler = FindHandler(eventName, matches);
            await DispatchEventAsync(handler, null, args);
        });

    /// <summary>The one element of the page or its child components that matches; two or none is a mistake in the test.</summary>
    private ulong FindHandler(string eventName, Func<string, IReadOnlyDictionary<string, object?>, string, bool> matches)
    {
        var found = new List<ulong>();
        FindHandlers(_rootId, eventName, matches, found);
        return Assert.Single(found);
    }

    private void FindHandlers(int componentId, string eventName, Func<string, IReadOnlyDictionary<string, object?>, string, bool> matches, List<ulong> found)
    {
        var frames = GetCurrentRenderTreeFrames(componentId);
        for (var i = 0; i < frames.Count; i++)
        {
            ref var element = ref frames.Array[i];
            if (element.FrameType == RenderTreeFrameType.Component)
                FindHandlers(element.ComponentId, eventName, matches, found);
            if (element.FrameType != RenderTreeFrameType.Element)
                continue;

            var attributes = new Dictionary<string, object?>();
            var text = new StringBuilder();
            ulong handler = 0;
            var ownAttributes = true;
            for (var j = i + 1; j < i + element.ElementSubtreeLength; j++)
            {
                ref var frame = ref frames.Array[j];
                if (frame.FrameType == RenderTreeFrameType.Attribute && ownAttributes)
                {
                    attributes[frame.AttributeName] = frame.AttributeValue;
                    if (frame.AttributeName == eventName)
                        handler = frame.AttributeEventHandlerId;
                }
                else if (frame.FrameType != RenderTreeFrameType.Attribute)
                {
                    ownAttributes = false;
                    if (frame.FrameType == RenderTreeFrameType.Text)
                        text.Append(frame.TextContent);
                    else if (frame.FrameType == RenderTreeFrameType.Markup)
                        text.Append(frame.MarkupContent);
                }
            }

            if (handler != 0 && matches(element.ElementName, attributes, text.ToString().Trim()))
                found.Add(handler);
        }
    }

    protected override IComponent ResolveComponentForRenderMode(
        Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
        componentActivator.CreateInstance(componentType);

    // The base never completes a display, so no component would get its after-render call.
    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
    {
        if (OnDrawn is { } drawn && _root is { } root)
            drawn(System.Net.WebUtility.HtmlDecode(root.ToHtmlString()));
        return BrowserShows;
    }

    /// <summary>Ends when the browser has shown the renders from now on. Until then an event of what was there before still arrives.</summary>
    public Task BrowserShows { get; set; } = Task.CompletedTask;

    /// <summary>Hears the page after every render, so a test sees what is there only for a moment too.</summary>
    public Action<string>? OnDrawn { get; set; }
}
#pragma warning restore BL0006

/// <summary>Creates every component except <paramref name="stubs"/>, which render nothing and need no service.</summary>
internal sealed class StubbingComponentActivator(params Type[] stubs) : IComponentActivator
{
    public IComponent CreateInstance(Type componentType) =>
        stubs.Contains(componentType) ? new Nothing() : (IComponent)Activator.CreateInstance(componentType)!;

    private sealed class Nothing : IComponent
    {
        public void Attach(RenderHandle renderHandle)
        {
        }

        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }
}
