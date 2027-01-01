using GrayMoon.App.Tests.Conventions;
using Jint;

namespace GrayMoon.App.Tests.Ui;

/// <summary><c>gm-ai-menu.js</c>: an open menu closes when the person goes on elsewhere, with the pointer or with the keyboard, and stays inside the window.</summary>
public sealed class MenuScriptTests
{
    private const string Page = """
        var window = globalThis, closed = 0;
        function target() { var l = []; return { list: l, addEventListener: function (t, h) { l.push([t, h]); }, removeEventListener: function (t, h) { var i = l.findIndex(function (x) { return x[0] === t && x[1] === h; }); if (i < 0) throw new Error('not there: ' + t); l.splice(i, 1); }, fire: function (t, e) { l.slice().forEach(function (x) { if (x[0] === t) x[1](e); }); } }; }
        var document = target(); Object.assign(window, target()); window.innerWidth = 400; window.innerHeight = 900;
        var inside = {}, outside = {}, control = { contains: function (e) { return e === inside || e === menu; } }, box = { left: 100, right: 260, top: 700, bottom: 820, width: 160 };
        var edge = 0, page = { parentElement: null, clips: true, getBoundingClientRect: function () { return { left: edge, right: 400 }; } }; control.parentElement = page;
        window.getComputedStyle = function (e) { return { overflowX: e.clips ? 'hidden' : 'visible' }; };
        var menu = { isConnected: true, parentElement: control, style: { values: {}, setProperty: function (n, v) { this.values[n] = v; }, removeProperty: function (n) { delete this.values[n]; } }, closest: function () { return null; }, getBoundingClientRect: function () { var by = parseFloat(this.style.translate) || 0; return { left: box.left + by, right: box.right + by, top: box.top, bottom: box.bottom }; } };
        var net = { invokeMethodAsync: function (name) { if (name === 'CloseMenuFromOutside') closed++; } };
        """;

    private static Engine Open()
    {
        var engine = new Engine();
        engine.Execute(Page);
        engine.Execute(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "gm-ai-menu.js")));
        engine.Execute("window.gmAiMenu.watch(menu, net);");
        return engine;
    }

    [Theory]
    [InlineData("pointerdown")]
    [InlineData("focusin")] // Tab went on to the next button of the page
    public void Going_on_elsewhere_closes_it_once_and_leaves_no_listener(string name)
    {
        var engine = Open();
        engine.Execute($"document.fire('{name}', {{ target: inside }}); document.fire('{name}', {{ target: menu }});");
        Assert.Equal(0, engine.Evaluate("closed").AsNumber());

        engine.Execute($"document.fire('{name}', {{ target: outside }}); document.fire('{name}', {{ target: outside }});");
        Assert.Equal(1, engine.Evaluate("closed").AsNumber());
        Assert.Equal(0, engine.Evaluate("document.list.length + window.list.length").AsNumber());
    }

    /// <summary>Two menus of one page: the one that opens takes the focus, and the other one closes.</summary>
    [Fact]
    public void Opening_another_menu_closes_the_first()
    {
        var engine = Open();
        engine.Execute("var second = Object.assign({}, menu, { _gmAiOutside: null, _gmAiViewport: null, parentElement: { parentElement: page, contains: function (e) { return e === second; } }, style: Object.assign({}, menu.style) }), other = 0; window.gmAiMenu.watch(second, { invokeMethodAsync: function () { other++; } }); document.fire('focusin', { target: second });");
        Assert.Equal("1 0", engine.Evaluate("closed + ' ' + other").AsString());
    }

    [Fact]
    public void A_menu_that_is_gone_hears_nothing_any_more()
    {
        var engine = Open();
        engine.Execute("menu.isConnected = false; document.fire('focusin', { target: outside });");
        Assert.Equal(0, engine.Evaluate("closed + document.list.length + window.list.length").AsNumber());
    }

    /// <summary>It is aligned to the right of its button. Where that is the first one of a narrow line, the menu would be cut off on the left.</summary>
    [Fact]
    public void What_would_be_cut_off_on_the_left_is_moved_to_the_right_and_back_when_there_is_room()
    {
        var engine = Open();
        Assert.Equal("", engine.Evaluate("menu.style.translate || ''").AsString());

        engine.Execute("box.left = -20; box.right = 140; edge = 60; window.fire('resize', {}); window.fire('resize', {});");
        Assert.Equal(60, engine.Evaluate("menu.getBoundingClientRect().left").AsNumber());
        engine.Execute("box.left = 100; window.fire('resize', {});");
        Assert.Equal(100, engine.Evaluate("menu.getBoundingClientRect().left").AsNumber());
    }
}
