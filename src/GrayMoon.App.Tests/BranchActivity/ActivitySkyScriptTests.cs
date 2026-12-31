using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// Where the stars behind the map are and how bright they are (<c>activity-sky.js</c>). The time and the camera are those of the test; the page has no clock and no
/// timer here, so the module cannot use one of its own.
/// </summary>
[Trait("Category", "BranchActivityScript")]
public sealed class ActivitySkyScriptTests
{
    /// <summary>
    /// `at`: the transform of the map on an area of 1000 x 700, whose tile is 1050. `go(ms)`: one frame so much later, returns whether the sky wants another one.
    /// `moves(ms)`: the map goes to the right for so long, in frames of 16 ms. `rests()`: frames of 16 ms until the sky wants none, returns how long that took.
    /// </summary>
    private const string Helpers = """
        var sky = window.grayMoonActivity.sky, stars = sky.create(), at = { x: 500, y: 350, k: 1 }, now = 5000, width = 1000, height = 700;
        function go(ms, isStill) { now += ms; return sky.step(stars, at, width, height, now, isStill === true); }
        function moves(ms) { for (var t = 0; t < ms; t += 16) { at.x += 3; go(16); } }
        function rests() { for (var t = 16; go(16); t += 16) if (t > 10000) throw new Error('It never rests.'); return t; }
        /** The nearest way from 0 to a place that begins again after 1. */
        function way(v) { return v > 0.5 ? v - 1 : v; }
        go(16);
        """;

    private static ActivityScripts Sky(string script = "") => new ActivityScripts().Run(Script("activity-sky.js")).Run(Helpers).Run(script);

    private static string Script(string name) => File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", name));

    // STR-2.

    [Theory]
    [InlineData(105, 0)]
    [InlineData(-105, 0)]
    [InlineData(0, 105)]
    [InlineData(0, -105)]
    public void The_stars_go_the_other_way_and_the_farthest_a_tenth_of_it(int dx, int dy)
    {
        var scripts = Sky($"at = {{ x: at.x + {dx}, y: at.y + {dy}, k: 1 }}; go(16);");

        // 0.104 of the way, in tiles of 1050 pixels.
        Assert.Equal(-dx * 0.104 / 1050, scripts.Number("way(stars.x)"), 9);
        Assert.Equal(-dy * 0.104 / 1050, scripts.Number("way(stars.y)"), 9);
        Assert.Equal(1050, scripts.Number("stars.tile"), 9);
        // The shader makes it more for the nearer ones: 0.104 * 2^2.4 = 0.55.
        Assert.Contains("(fract(aStar.xy + uPan) - 0.5) * uTile * exp2(z * 2.4)", Script("activity-renderer.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_way_is_as_long_at_every_zoom()
    {
        var scripts = Sky("at = { x: 500, y: 350, k: 4 }; stars = sky.create(); go(16); at = { x: 605, y: 350, k: 4 }; go(16);");

        Assert.Equal(-105 * 0.104 / 1050, scripts.Number("way(stars.x)"), 9);
    }

    [Theory]
    [InlineData(2, 0.2)]
    [InlineData(4, 0.4)]
    [InlineData(0.5, -0.2)]
    public void One_doubling_of_the_zoom_is_a_fifth_of_the_depth(double k, double expected)
    {
        var scripts = Sky(FormattableString.Invariant($"at = {{ x: 500, y: 350, k: {k} }}; go(16);"));

        Assert.Equal(expected, scripts.Number("way(stars.fly)"), 9);
        Assert.Equal([0, 0], scripts.Get<double[]>("[stars.x, stars.y]")); // the middle of the map area stayed
    }

    [Fact]
    public void Another_size_of_the_map_area_is_no_movement()
    {
        var scripts = Sky("width = 600; height = 900; at = { x: 300, y: 450, k: 1.3 }; var more = go(16);");

        Assert.False(scripts.Is("more"));
        Assert.Equal([0, 0, 0, 0.6, 945], scripts.Get<double[]>("[stars.x, stars.y, stars.fly, stars.glow, stars.tile]"));
        // From the next frame on it goes with the camera again.
        Assert.True(scripts.Run("at.x += 5; more = go(16);").Is("more && stars.x > 0.9"));
    }

    // In theatre mode the stars are also behind the panel, and on the full page behind the playback bar and the margins: the space is larger than the map area.

    [Fact]
    public void The_tile_is_that_of_the_whole_space_and_the_middle_that_of_the_map_area()
    {
        var scripts = Sky("function space(ms, isStill) { now += ms; return sky.step(stars, at, width, height, now, isStill === true, 1400, 800); } stars = sky.create(); space(16); at = { x: 605, y: 245, k: 1 }; space(16);");

        Assert.Equal(1470, scripts.Number("stars.tile"), 9);
        Assert.Equal(-105 * 0.104 / 1470, scripts.Number("way(stars.x)"), 9);
        Assert.Equal(105 * 0.104 / 1470, scripts.Number("way(stars.y)"), 9);
        // A zoom around the middle of the map area is only a zoom.
        scripts.Run("stars = sky.create(); at = { x: 500, y: 350, k: 1 }; space(16); at.k = 2; space(16);");
        Assert.Equal([0, 0], scripts.Get<double[]>("[stars.x, stars.y]"));
        Assert.Equal(0.2, scripts.Number("way(stars.fly)"), 9);
        // The higher side counts too, and still stars have the same tile.
        Assert.Equal(2100, scripts.Run("stars = sky.create(); sky.step(stars, at, width, height, now, true, 1400, 2000);").Number("stars.tile"), 9);
    }

    [Fact]
    public void Another_space_alone_is_no_movement()
    {
        var scripts = Sky("moves(320); rests(); var before = JSON.stringify([stars.x, stars.y, stars.fly]); now += 16; var more = sky.step(stars, at, width, height, now, false, 1400, 800);");

        Assert.False(scripts.Is("more"));
        Assert.Equal([0.6, 1470], scripts.Get<double[]>("[stars.glow, stars.tile]"));
        Assert.True(scripts.Is("JSON.stringify([stars.x, stars.y, stars.fly]) === before && stars.x !== 0"));
    }

    [Fact]
    public void A_place_stays_in_its_tile_after_a_jump_and_a_long_way()
    {
        const string Inside = "[stars.x, stars.y, stars.fly].every(function (v) { return v >= 0 && v < 1; })";
        var scripts = Sky("at = { x: 1e8, y: -1e8, k: 8 }; go(16);");
        Assert.True(scripts.Is(Inside));

        scripts.Run("var wrong = 0; for (var i = 0; i < 10000; i++) { at = { x: at.x + 997, y: at.y - 991, k: i % 2 ? 0.01 : 8 }; go(16); if (!(" + Inside + ")) wrong++; }");
        Assert.Equal(0, scripts.Number("wrong"));
    }

    [Fact]
    public void The_same_camera_is_no_movement()
    {
        var scripts = Sky("moves(320); rests(); var before = JSON.stringify([stars.x, stars.y, stars.fly]); var more = [go(16), go(5000), go(16)];");

        Assert.Equal([false, false, false], scripts.Get<bool[]>("more"));
        Assert.True(scripts.Is("JSON.stringify([stars.x, stars.y, stars.fly]) === before"));
    }

    // STR-3.

    [Fact]
    public void It_begins_at_the_rest_level_and_wants_nothing()
    {
        var scripts = Sky("var fresh = sky.create(), more = sky.step(fresh, at, width, height, 90000, false);");

        Assert.False(scripts.Is("more"));
        Assert.Equal(0.6, scripts.Number("fresh.glow"));
    }

    [Fact]
    public void A_movement_brings_the_full_level_smoothly()
    {
        var scripts = Sky("var levels = [stars.glow]; for (var t = 0; t < 600; t += 16) { at.x += 3; go(16); levels.push(stars.glow); }");

        Assert.True(scripts.Is("levels.every(function (l, i) { return i === 0 || l > levels[i - 1] && l - levels[i - 1] < 0.05; })"));
        Assert.InRange(scripts.Number("stars.glow"), 0.99, 1);
    }

    [Fact]
    public void After_the_last_movement_it_holds_and_goes_back_to_rest()
    {
        var scripts = Sky("moves(3200); var full = stars.glow, held = [], more = [];");

        // 192 ms: still the full level.
        scripts.Run("for (var t = 16; t < 200; t += 16) { more.push(go(16)); held.push(stars.glow); }");
        Assert.True(scripts.Is("full > 0.999 && held.every(function (l) { return l >= full; }) && more.every(Boolean)"));

        Assert.InRange(scripts.Number("192 + rests()"), 1100, 1200);
        Assert.Equal(0.6, scripts.Number("stars.glow"));
        Assert.False(scripts.Is("go(16)"));
    }

    [Fact]
    public void A_long_time_between_two_frames_counts_as_a_short_one()
    {
        var scripts = Sky("at.x += 3; go(5000); var after = stars.glow; stars = sky.create(); go(16); at.x += 3; go(100);");

        Assert.InRange(scripts.Number("after"), 0.7, 0.9);
        Assert.Equal(scripts.Number("stars.glow"), scripts.Number("after"), 12);
    }

    // STR-5.

    [Fact]
    public void Who_does_not_want_movement_sees_still_stars_at_the_rest_level()
    {
        var scripts = Sky("moves(320); var before = JSON.stringify([stars.x, stars.y, stars.fly]), bright = stars.glow; at.x += 40; at.k = 2; var more = go(16, true);");

        Assert.True(scripts.Is("bright > 0.8"));
        Assert.False(scripts.Is("more"));
        Assert.Equal(0.6, scripts.Number("stars.glow"));
        Assert.True(scripts.Is("JSON.stringify([stars.x, stars.y, stars.fly]) === before"));

        // It ends: the way that was made meanwhile is not made up for.
        scripts.Run("at.x += 90; go(16, true); at.x += 90; more = go(16);");
        Assert.False(scripts.Is("more"));
        Assert.True(scripts.Is("JSON.stringify([stars.x, stars.y, stars.fly]) === before"));
        // The tile is there also for a sky that never moved.
        Assert.Equal(1050, scripts.Run("stars = sky.create(); go(16, true);").Number("stars.tile"), 9);
    }

    [Fact]
    public void Rest_keeps_the_place_and_forgets_the_camera()
    {
        var scripts = Sky("moves(320); at.k = 1.7; go(16); var before = JSON.stringify([stars.x, stars.y, stars.fly]); sky.rest(stars); var glow = stars.glow; at.x += 500; var more = go(16);");

        Assert.Equal(0.6, scripts.Number("glow"));
        Assert.False(scripts.Is("more"));
        Assert.True(scripts.Is("JSON.stringify([stars.x, stars.y, stars.fly]) === before && stars.x !== 0 && stars.fly !== 0"));
    }

    // STR-6.3.

    [Theory]
    [InlineData("activity-sky.js")]
    [InlineData("activity-renderer.js")]
    public void The_stars_need_no_picture_no_library_and_no_network(string name)
    {
        Assert.DoesNotMatch("https?:|\\bfetch\\b|XMLHttpRequest|import\\(|\\bImage\\(|\\.(png|jpe?g|webp|svg)\\b|\\burl\\(", Script(name));
    }

    [Fact]
    public void It_has_no_page_no_clock_and_no_timer()
    {
        var code = Regex.Replace(Script("activity-sky.js"), "//[^\\n]*|/\\*[\\s\\S]*?\\*/", "");

        Assert.Equal(["window.grayMoonActivity"], Regex.Matches(code, "window\\.\\w+").Select(m => m.Value).Distinct());
        Assert.DoesNotMatch("document|performance|setTimeout|requestAnimationFrame|Date\\b|Math\\.random", code);
    }
}
