using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Tests.Activity;

/// <summary>
/// What <c>activity-renderer.js</c> sends to the graphics card, when, and what it does when the card is gone. The card here only writes down the calls;
/// that the shaders work and how it looks is checked in a browser.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ActivityRendererScriptTests
{
    private static readonly string Source = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", "activity-renderer.js"));

    private static ActivityScripts Create() => new ActivityScripts()
        .Run(Page)
        .Run(Source)
        .With("tokens", System.Text.Json.JsonSerializer.Serialize(Regex.Matches(File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css")), "(--[a-z-]+)\\s*:\\s*([^;]+);")
            .GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => g.First().Groups[2].Value)))
        .Run("var R = window.grayMoonActivity.renderer, theme = R.theme(function (name) { if (!(name in tokens)) throw new Error('no ' + name); return ' ' + tokens[name]; });");

    /// <summary>A renderer with a size, and a DrawList with one of each.</summary>
    private static ActivityScripts Open() => Create().Run("var r = R.create(), list = gmList(), at = { x: 5, y: 6, k: 2 }; r.init(stage, theme, ask); r.resize(300, 200, 1.5);");

    [Fact]
    public void The_theme_has_a_look_for_every_style_of_the_scene()
    {
        var scripts = Create();

        Assert.True(scripts.Is("theme.nodes.length === S.NODE_STYLES.length && theme.edges.length === S.EDGE_STYLES.length && theme.rings.length === S.RING_STYLES.length && theme.labels.length === S.LABEL_STYLES.length"));
        Assert.True(scripts.Is("theme.pulses.length === S.PULSE_STYLES.length && theme.heat.colors.length === M.NETS && R.LETTERS.length === M.NETS + S.SIGNS.length - 1 && theme.letters.looks.length === R.LETTERS.length && R.FIRST_SIGN === M.NETS - 1"));
        // Curves have an arrow head, straight lines have none. Rings can be told apart, and so can the states of an area.
        Assert.True(scripts.Is("theme.edges.every(function (e, i) { return e.width > 0 && !!e.arrow === (i >= 2) && (i < 2 || e.back === [0, 14, 0, 0][i - 2]); })"));
        Assert.True(scripts.Is("theme.rings.every(function (r) { return r.width > 0; }) && new Set(theme.rings.map(function (r) { return r.color.join(); })).size === 2"));
        Assert.Equal(7, scripts.Number("new Set(theme.nodes.slice(30, 37).map(function (n) { return n.stroke.join(); })).size"));
        // Without colors: files have a letter for each net state, and a small dot of what is gone is hollow.
        Assert.True(scripts.Is("theme.nodes.every(function (n, i) { return n.letter === (i >= 12 && i < 18 ? i - 12 : 0); })"));
        Assert.Equal([15], scripts.Get<int[]>("[12, 13, 14, 15, 16, 17].filter(function (i) { return theme.nodes[i].fill.join() !== theme.nodes[i].stroke.join(); })"));
        Assert.True(scripts.Is("theme.nodes[15].width >= 1"));
        Assert.True(scripts.Is("theme.nodes.every(function (n) { return n.fill.concat(n.stroke).every(function (c) { return c >= 0 && c <= 1; }); })"));
    }

    [Fact]
    public void Kinds_of_change_have_the_colors_of_the_Changes_tree_and_none_is_that_of_the_selection()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "git-changes.css"));
        string TokenOf(string kind) => Regex.Match(css, @"\.git-changes-tree__status--" + kind + @" \{ color: var\((--[a-z-]+)\)").Groups[1].Value;

        // Each token has a color of its own here, so that the name is what is compared.
        var scripts = Create().Run("var names = [], own = R.theme(function (n) { if (names.indexOf(n) < 0) names.push(n); return '#0000' + (16 + names.indexOf(n)).toString(16); }); function tokenOf(c) { return names[Math.round(c[2] * 255) - 16]; }");
        Assert.Equal([TokenOf("added"), TokenOf("modified"), TokenOf("deleted")], scripts.Get<string[]>("[1, 2, 3].map(function (net) { return tokenOf(own.pulses[net].color); })"));
        Assert.True(scripts.Is("own.pulses.slice(0, M.NETS).every(function (p, net) { return tokenOf(p.color) !== '--info' && (net === 2 || tokenOf(p.color) !== tokenOf(own.pulses[2].color)); })"));
        Assert.Equal("--info", scripts.Text("tokenOf(own.labels[2].color)")); // what is active
        // What is found has that blue too, because gold is lost among the modified files; what is selected is light, and so is what was changed just now, with a thinner line.
        // A selected repository is gold, with its arrows and its name, and what the shown commit is at is blue. They have the same lines and heads. All other dependencies are gray.
        Assert.Equal(["--text-secondary", "--info"], scripts.Get<string[]>("['dependency', 'dependency-shown'].map(function (s) { return tokenOf(own.edges[S.EDGE_STYLES.indexOf(s)].color); })"));
        Assert.True(scripts.Is("(function () { var a = own.edges[S.EDGE_STYLES.indexOf('dependency-shown')], b = own.edges[S.EDGE_STYLES.indexOf('dependency-selected')]; return a.width === b.width && a.arrow === b.arrow && a.back === 0 && b.back === 0; })()"));
        Assert.True(scripts.Is("(function () { var a = own.nodes[S.NODE_STYLES.indexOf('area-active')], b = own.nodes[S.NODE_STYLES.indexOf('area-selected')]; return a.width === b.width && a.stroke[3] === b.stroke[3] && a.fill.join() === b.fill.join() && tokenOf(b.stroke) === '--warning'; })()"));
        Assert.Equal(["--info", "--text-primary", "--text-primary"], scripts.Get<string[]>("own.rings.map(function (r) { return tokenOf(r.color); })"));
        Assert.Equal(["match", "selected", "fresh"], scripts.Get<string[]>("S.RING_STYLES"));
        Assert.Equal(["--warning", "--info", "--warning", "--accent-blue-hover"], scripts.Get<string[]>("[own.edges[S.EDGE_STYLES.indexOf('dependency-selected')].color, own.labels[S.LABEL_STYLES.indexOf('highlighted')].color, own.labels[S.LABEL_STYLES.indexOf('selected')].color, own.nodes[S.NODE_STYLES.indexOf('area-active')].stroke].map(tokenOf)"));
        Assert.Equal(["--text-secondary", "--text-secondary"], scripts.Get<string[]>("[4, 5].map(function (net) { return tokenOf(own.pulses[net].color); })"));
        // A renamed file has a color of its own there, and a copied one or one of another type is as one that is modified.
        Assert.Equal([TokenOf("renamed"), TokenOf("renamed")], scripts.Get<string[]>("[own.renamed.fill, own.pulses[S.PULSE_STYLES.indexOf('renamed')].color].map(tokenOf)"));
        Assert.Equal(["modified", "modified"], new[] { GitChangeKind.Copied, GitChangeKind.TypeChanged }.Select(k => GitChangeStatusPresentation.CssClass(k, false)));
    }

    [Fact]
    public void A_variable_that_is_not_a_plain_color_is_named()
    {
        Assert.Contains("--info", Create().Text("(function () { try { R.theme(function (n) { return n === '--info' ? 'rgba(1, 2, 3, 0.5)' : '#102030'; }); return ''; } catch (e) { return e.message; } })()"), StringComparison.Ordinal);
        Assert.DoesNotMatch("#[0-9a-fA-F]{6}\\b|rgba?\\(", Source);
    }

    [Fact]
    public void The_signs_are_those_of_the_panel()
    {
        var scripts = Create();

        // By number: the net states, then renamed, copied and type changed, which a file has that is there and not the same, and a conflict.
        var letters = Enumerable.Range(1, 5).Select(net => BranchActivityText.LetterOfNet(net, 0)).Concat(Enumerable.Range(1, 3).Select(sign => BranchActivityText.LetterOfNet(2, sign))).Select(l => l.Letter);
        Assert.Equal(letters.Prepend("").Append(BranchActivityText.Conflict), scripts.Get<string[]>("R.LETTERS"));
        // A file that came and went has a letter as the others: of the same font, as high, and on a dot of the same radius.
        Assert.Equal("X", scripts.Text("R.LETTERS[M.NET.transient]"));

        // The panel has the same rule: a deleted file says that it is deleted.
        Assert.Equal(BranchActivityText.LetterOfNet(3, 0), BranchActivityText.LetterOfNet(3, 1));
        Assert.Contains("letter = isOther ? 5 + origin : int(uShape[vStyle].y + 0.5);", Open().Text("gl.sources.join('\\n')"), StringComparison.Ordinal);
        Assert.Equal([1, 2], scripts.Get<int[]>("[M.NET.added, M.NET.modified]"));
        Assert.Equal([4, 5, 6], scripts.Get<int[]>("[M.KIND.renamed, M.KIND.copied, M.KIND.typeChanged]"));
        Assert.Equal(["none", "renamed", "copied", "type-changed", "conflict"], scripts.Get<string[]>("S.SIGNS"));
    }

    [Fact]
    public void A_renamed_file_has_the_look_after_those_of_the_scene_and_a_copied_one_that_of_a_modified_one()
    {
        var scripts = Open();
        var shader = scripts.Text("gl.sources.join('\\n')");

        Assert.Contains("if (origin == 4) vStyle = 39; else if (origin == 1 && isOther) vStyle = 38; else if (isOther) vStyle += 2 - net;", shader, StringComparison.Ordinal);
        Assert.Contains("vKind = vStyle == 38 ? 6 : vStyle % 6;", shader, StringComparison.Ordinal);
        Assert.Equal(38, scripts.Number("S.NODE_STYLES.length"));
        Assert.Equal(0, scripts.Number("S.NODE_STYLES.indexOf('aggregate-live') % 6")); // the shader takes the kind of a change from the number
        Assert.True(scripts.Is("theme.nodes.slice(24, 30).every(function (n, i) { return n.fill.join() === theme.heat.colors[i].join() && n.stroke.join() === n.fill.join(); })"));
        // The looks and the glows of the card have it at that place.
        Assert.True(scripts.Is("(function () { function sent(name) { return Array.from(gl.uniforms[name]); } var f = sent('uFill'), h = sent('uHeat'), c = theme.renamed.fill; return f.length === 40 * 4 && h.length === 7 * 4 && [0, 1, 2].every(function (i) { return Math.abs(f[152 + i] - c[i]) < 0.001 && Math.abs(h[24 + i] - c[i]) < 0.001; }); })()"));
    }

    [Fact]
    public void A_letter_has_the_color_of_its_dot_and_can_be_read_on_it()
    {
        var scripts = Create().Run("""
            function light(c) { return [0.2126, 0.7152, 0.0722].reduce(function (sum, share, i) { return sum + share * (c[i] <= 0.03928 ? c[i] / 12.92 : Math.pow((c[i] + 0.055) / 1.055, 2.4)); }, 0); }
            function contrast(a, b) { var x = light(a), y = light(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); }
            var looks = theme.letters.looks.slice(1), dots = [13, 14, 15, 16, 17].map(function (i) { return theme.nodes[i]; }).concat([theme.renamed, theme.nodes[14], theme.nodes[14], theme.conflict]);
            """);
        // By number: added, modified, deleted, the same again, came and went, renamed, copied, type changed, in conflict.
        Assert.True(scripts.Is("looks.length === 9 && looks.every(function (l, i) { return l.stroke.join() === dots[i].stroke.join(); })"));
        Assert.True(scripts.Is("looks.every(function (l) { return contrast(l.color, l.fill) >= 4.5; })"));
        Assert.True(scripts.Is("theme.letters.height < 0.6 && theme.letters.weight <= 600"));
        // A letter in the color of its kind in a thin ring, on a dark dot.
        Assert.True(scripts.Is("looks.every(function (l) { return l.color.join() === l.stroke.join() && contrast(l.fill, theme.background) < 1.6 && l.width > 0 && l.width <= 1.25; })"));
        // A folder is the opposite: filled, quiet and without a ring of another color. So the two are told apart, also in the same color.
        Assert.True(scripts.Is("[7, 8, 9, 10, 11].every(function (i) { var f = theme.nodes[i], l = theme.letters.looks[i - 6]; return f.fill.join() === f.stroke.join() && contrast(f.fill, l.fill) > 1.4 && contrast(theme.nodes[i + 6].stroke, f.fill) > 1.4; })"));
    }

    [Fact]
    public void The_letters_are_text_of_the_font_of_the_names()
    {
        var scripts = Open();

        Assert.Equal(["A", "M", "D", "=", "X", "R", "C", "T", "U"], scripts.Get<string[]>("letters.map(function (l) { return l.text; })"));
        Assert.True(scripts.Is("letters.every(function (l) { return l.font.indexOf('600 ') === 0 && l.font.indexOf(theme.font) > 0; })"));
        // Clearly smaller than the dot.
        Assert.True(scripts.Is("theme.letters.height > 0.38 && theme.letters.height < 0.46"));
    }

    [Fact]
    public void The_middle_of_a_letter_is_that_of_its_ink_with_what_the_eye_wants_and_lies_in_the_middle_of_its_cell()
    {
        // The ink of the stand-in is a block somewhere in the line. The texture has the distance to its edge: half is the edge, and more is inside.
        var scripts = Open().Run("""
            var field = gl.uniforms.uLetterField, cell = field[0], capital = field[1], reach = field[2], wrong = [];
            function value(n, x, y) { return gl.letters.data[y * gl.letters.width + n * cell + x] / 255; }
            /** Where a row of values goes through one half, first and last. */
            function edges(row) { var found = []; for (var i = 1; i < row.length; i++) if ((row[i - 1] < 0.5) !== (row[i] < 0.5)) found.push(i - 0.5 + (0.5 - row[i - 1]) / (row[i] - row[i - 1])); return [found[0], found[found.length - 1]]; }
            letters.forEach(function (l, n) {
                var all = Array.from({ length: cell }, function (_, i) { return i; }), half = cell / 2, eye = theme.letters.eye[l.text] || [0, 0];
                var x = edges(all.map(function (i) { return value(n, i, half); })), y = edges(all.map(function (i) { return value(n, half, i); })), scale = capital / (0.7 * l.size);
                var is = [(x[0] + x[1]) / 2 - half - eye[0] * capital, (y[0] + y[1]) / 2 - half - eye[1] * capital, x[1] - x[0] - (l.size - 1) * scale, y[1] - y[0] - (l.size - 2) * scale];
                // A tenth of a unit is a hundredth of a pixel in the smallest letter.
                if (is.some(function (v) { return !(Math.abs(v) < 0.2); })) wrong.push(l.text + ' ' + is.join());
            });
            """);

        Assert.Empty(scripts.Get<string[]>("wrong"));
        Assert.True(scripts.Is("gl.letters.width === 9 * cell && gl.letters.height === cell"));
        // By eye only a little: a letter that hangs to one side is moved by less than a twentieth of its height.
        Assert.True(scripts.Is("Object.keys(theme.letters.eye).every(function (l) { return R.LETTERS.indexOf(l) > 0 && theme.letters.eye[l].every(function (v) { return Math.abs(v) <= 0.05; }); })"));
    }

    [Fact]
    public void A_letter_goes_with_its_dot_at_any_place_and_size()
    {
        var shader = Open().Text("gl.sources.join('\\n')");

        // From the middle of the dot, not from the nearest pixel: otherwise it swims in its ring by a pixel while zooming.
        Assert.Contains("float unit = uLetterField.y / (2.0 * vRadius * uLetterField.w);", shader, StringComparison.Ordinal);
        Assert.Contains("vec2 p = vPoint * unit + uLetterField.x * 0.5;", shader, StringComparison.Ordinal);
        Assert.Contains("float edge = (0.5 - texture(uLetters, (p + vec2(float(vSign - 1) * uLetterField.x, 0.0)) / vec2(textureSize(uLetters, 0))).r) * 2.0 * uLetterField.z / unit;", shader, StringComparison.Ordinal);
    }

    [Fact]
    public void The_rows_of_the_letters_are_read_without_a_gap()
    {
        // One byte for a pixel, and without this the card expects each row to begin at a multiple of four.
        Assert.Equal(1, Open().Run("r.draw(list, at);").Number("gl.letters.alignment"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("undefined")]
    [InlineData("NaN")]
    public void A_browser_that_does_not_know_the_height_of_a_letter_is_an_error_with_a_reason(string height)
    {
        var scripts = Create().Run($"var r = R.create(), said = ''; capital = {height}; try {{ r.init(stage, theme, ask); }} catch (e) {{ said = e.message; }}");

        Assert.Contains("height of a letter", scripts.Text("said"), StringComparison.Ordinal);
        scripts.Run("r.dispose();");
        Assert.True(scripts.Is("letters.length === 0 && gl.made.texture === 0 && stage.children.length === 0 && listeners === 0"));
    }

    [Fact]
    public void A_dot_has_its_letter_and_the_look_for_it_from_one_size_on()
    {
        var scripts = Open().Run("r.draw(list, at);");
        var shader = scripts.Text("gl.sources.join('\\n')");
        Assert.Equal(8, scripts.Number("gl.uniforms.uLetterFrom")); // device pixels
        // The dot becomes a ring over the pixel below that, by the size alone: at rest there is nothing to do, and a zoom goes through it in some frames.
        Assert.Contains("vShow = letter > 0 ? clamp(vRadius - uLetterFrom + 1.0, 0.0, 1.0) : 0.0; vSign = vShow > 0.0 ? letter : 0;", shader, StringComparison.Ordinal);
        Assert.Contains("fill = mix(fill, uLetterFill[vSign], vShow); stroke = mix(stroke, uLetterStroke[vSign], vShow); width = mix(width, uLetterWidth[vSign], vShow);", shader, StringComparison.Ordinal);
        // The letter has the color of the dot, so it waits until the dot is dark.
        Assert.Contains("over(c, uLetterColor[vSign], cover(edge - 0.1) * max(0.0, 2.0 * vShow - 1.0));", shader, StringComparison.Ordinal);
        Assert.Equal(40, scripts.Number("gl.uniforms.uLetterFill.length"));
    }

    [Fact]
    public void The_letters_are_written_once_and_again_after_a_lost_context()
    {
        var scripts = Open().Run("r.draw(list, at); for (var i = 0; i < 20; i++) { at.k *= 1.1; list.version++; r.draw(list, at); }");
        Assert.Equal(1, scripts.Number("gl.letterUploads"));

        // Names that fill their texture leave the letters alone.
        scripts.Run("gl.largest = 1024; var few = R.create(); few.init(stage, theme, ask); few.resize(300, 200, 1); var before; for (var n = 0; n < 60; n++) { var l = gmList(); l.version = n + 1; l.labels.count = 40; l.labels.text = Array.from({ length: 40 }, function (_, i) { return 'x' + n + '\u0627' + i; }); few.draw(l, at); if (!n) before = gl.letterUploads; }");
        Assert.True(scripts.Is("before === 2 && gl.letterUploads === 2"));

        scripts.Run("few.dispose(); r.resize(300, 200, 2); r.draw(list, at);");
        Assert.Equal(2, scripts.Number("gl.letterUploads"));

        scripts.Run("var canvas = stage.children[0]; canvas.fire('webglcontextlost', { preventDefault: function () {} }); r.draw(list, at); gl.letters = null; canvas.fire('webglcontextrestored'); r.draw(list, at);");
        Assert.True(scripts.Is("gl.letterUploads === 3 && gl.letters.data.some(function (v) { return v > 200; })"));
        // What is in the texture is found out once for the page: that is the slow part.
        Assert.Equal(9, scripts.Number("letters.length"));
    }

    [Fact]
    public void The_choice_of_the_graphics_card_is_left_to_the_computer()
    {
        // The map is light enough for the card in the processor. Asking for the strong one would only cost battery on a computer with two.
        Assert.True(Open().Is("gl.asked.alpha === false && !('powerPreference' in gl.asked)"));
    }

    [Fact]
    public void A_node_carries_its_style_heat_and_sign()
    {
        var scripts = Open().Run("gl.uploads.length = 0; r.draw(list, at);");

        // Areas first, below the edges; then the others: x, y, r, alpha, ((style * 5 + heat) * 2 + new) * 8 + sign, and how far it steps back, now and before.
        Assert.Equal([1, 2, 30, 1, 35 * 80, 1, 1], scripts.Get<double[]>("gl.uploads[0]"));
        Assert.Equal([10, 20, 4, 1, ((13 * 5 + 3) * 2 + 0) * 8 + 1, 0, 0, 30, 20, 4, 0.5, ((15 * 5) * 2 + 1) * 8, 2, 0.5], scripts.Get<double[]>("gl.uploads[1]"));
        // The pulses use the styles behind those of the rings.
        Assert.Equal([10, 20, 9, 0.5, 8 + 2, 3.5], scripts.Get<double[]>("gl.uploads[gl.uploads.length - 1]"));
        Assert.True(scripts.Is("gl.draws.length === 7 && gl.draws.every(function (d) { return d[1] > 0; })"));
    }

    /// <summary>All lines first and then all heads would put the gray head of one dependency over the blue line of another.</summary>
    [Fact]
    public void A_dependency_is_drawn_with_its_head_before_the_next_one()
    {
        var scripts = Open().Run("r.draw(list, at); var curves = gl.draws[2], shape = gl.shapes.find(function (s) { return s.length === 2 * curves[0]; });");
        // The two curves are drawn once. The corners go along the line from 0 to 1, and the last three are the head: its tip and the two behind, moved by 3.
        Assert.True(scripts.Is("curves[1] === 2 && gl.draws.filter(function (d) { return d[1] === 2 && d[0] !== 6; }).length === 1"), scripts.Text("JSON.stringify(gl.draws)"));
        Assert.Equal([3, 0, 2, 0.45, 2, -0.45], scripts.Get<double[]>("shape.slice(-6).map(function (n) { return Math.round(n * 100) / 100; })"));
        Assert.True(scripts.Is("shape.slice(0, -6).every(function (n, i) { return i % 2 ? Math.abs(n) === 1 : n >= 0 && n <= 1; })"));
        // Written once too, with the bend and the end that the head takes its direction from.
        Assert.Equal(1, scripts.Number("gl.uploads.filter(function (u) { return u.join() === '0,0,10,10,5,0,2,1,0,0,0,0,10,10,5,0,3,1,0,0'; }).length"));
    }

    /// <summary>From the size of the letters on, together with the ring: a smaller dot has no ring that could be dashed.</summary>
    [Fact]
    public void The_ring_of_a_new_file_is_dashed()
    {
        var scripts = Open().Run("r.draw(list, at);");
        var shader = scripts.Text("gl.sources.join('\\n')");
        Assert.Contains("vNew = code / 8 % 2; vHeat = code / 16 % 5; vStyle = code / 80;", shader, StringComparison.Ordinal);
        Assert.Contains("if (vNew > 0) ring *= mix(1.0, dash(d), vShow);", shader, StringComparison.Ordinal);
        Assert.Equal([6, 0.62], scripts.Get<double[]>("theme.letters.dashes"));
    }

    [Fact]
    public void The_dot_of_a_repository_is_neutral_and_brighter_while_its_commit_is_shown()
    {
        var scripts = Open().Run("""
            function light(c) { return c.slice(0, 3).map(function (v) { return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }).reduce(function (s, v, i) { return s + v * [0.2126, 0.7152, 0.0722][i]; }, 0); }
            function contrast(a, b) { var x = light(a), y = light(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); }
            var repositories = [0, 1, 2, 3, 4, 5].map(function (i) { return theme.nodes[i]; }), active = theme.nodes[S.NODE_STYLES.indexOf('repository-active')];
            """);
        Assert.True(scripts.Is("new Set(repositories.map(function (n) { return n.fill.join() + n.stroke.join(); })).size === 1 && light(active.fill) > light(repositories[0].fill) * 1.3"));
        Assert.True(scripts.Is("[repositories[0], active].every(function (n) { return Math.max.apply(null, n.fill.slice(0, 3)) - Math.min.apply(null, n.fill.slice(0, 3)) < 0.05; })"));
    }

    [Fact]
    public void A_change_of_the_strength_writes_no_mark_again()
    {
        var scripts = Open().Run("list.fade = 0.25; r.draw(list, at); gl.uploads.length = 0; list.fade = 0.5; r.draw(list, at);");
        Assert.Equal(1, scripts.Number("gl.uploads.length")); // the pulses, as in every frame
        Assert.Equal(0.5, scripts.Number("gl.uniforms.uFade"));
        Assert.Equal(7, scripts.Number("gl.draws.length / 2")); // two frames
        // A little: what steps back can still be read.
        Assert.True(scripts.Is("[theme.strengths.marks, theme.strengths.names].every(function (s) { return s.length === 4 && s[0] === 1 && s[1] < 1 && s[2] < s[1] && s[2] >= 0.55; }) && theme.strengths.marks[3] === 0.25 && theme.strengths.names[3] === 0"));
        // The programs come one after the other: that of the text is the last one that got them.
        Assert.Equal([1, 0.7f, 0.6f, 0], scripts.Get<double[]>("gl.uniforms.uStrengths").Select(v => (float)v));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(40)]
    [InlineData(1500)]
    [InlineData(20000)]
    public void A_ring_costs_what_its_line_covers_and_not_the_area_inside(double radius)
    {
        // Many pulses can be larger than the canvas. As squares each of them would be a full layer over it.
        var scripts = Open().With("radius", System.Text.Json.JsonSerializer.Serialize(radius)).Run("""
            r.draw(list, at);
            var source = gl.sources.join('\n'), found = /vPoint = length\(aCorner\) > 1\.5 \? aCorner \* 0\.5 \* \(vRadius \+ vHalf \+ 1\.0\) \* ([0-9.]+) : aCorner \* max\(0\.0, vRadius - vHalf - 1\.0\);/.exec(source);
            var half = 1.5, ring = gl.draws[4][0], pulse = gl.draws[5][0], shape = gl.shapes.find(function (s) { return s.length === 2 * ring; }), sum = 0, missed = 0, points = [];
            // What the shader does with the corners.
            if (found) for (var i = 0; i < shape.length; i += 2) {
                var far = Math.hypot(shape[i], shape[i + 1]) > 1.5, size = far ? 0.5 * (radius + half + 1) * Number(found[1]) : Math.max(0, radius - half - 1);
                points.push([shape[i] * size, shape[i + 1] * size]);
            }
            function side(a, b, x, y) { return (b[0] - a[0]) * (y - a[1]) - (b[1] - a[1]) * (x - a[0]); }
            for (i = 0; i < points.length; i += 3) sum += Math.abs(side(points[i], points[i + 1], points[i + 2][0], points[i + 2][1])) / 2;
            for (var n = 0; n < 500; n++) [-half - 0.5, 0, half + 0.5].forEach(function (off) {
                var angle = n / 500 * 2 * Math.PI, x = Math.cos(angle) * Math.max(0, radius + off), y = Math.sin(angle) * Math.max(0, radius + off), covered = false;
                for (var t = 0; t < points.length && !covered; t += 3) {
                    var a = side(points[t], points[t + 1], x, y), b = side(points[t + 1], points[t + 2], x, y), c = side(points[t + 2], points[t], x, y), slack = 1e-6 * radius;
                    covered = (a >= -slack && b >= -slack && c >= -slack) || (a <= slack && b <= slack && c <= slack);
                }
                if (!covered) missed++;
            });
            """);

        Assert.True(scripts.Is("found !== null && ring === pulse"));
        Assert.Equal(0, scripts.Number("missed"));
        // The line with its soft edge is 5 wide. The straight pieces of a very large ring add a little.
        Assert.InRange(scripts.Number("sum"), 0, 2 * Math.PI * radius * (5 + 0.004 * radius) + 60);
        // Every piece ends exactly where the next one starts, also at the end of the circle.
        Assert.True(scripts.Is("ring % 6 === 0 && Array.from({ length: ring / 6 }, function (_, s) { var o = 12 * s, p = (o + 12) % shape.length; return shape[o + 2] === shape[p] && shape[o + 3] === shape[p + 1] && shape[o + 4] === shape[p + 10] && shape[o + 5] === shape[p + 11]; }).every(Boolean)"));
    }

    [Fact]
    public void Only_the_pulses_are_written_while_the_list_is_the_same()
    {
        var scripts = Open().Run("r.draw(list, at); gl.uploads.length = 0; gl.textures = 0; at = { x: 50, y: 6, k: 3 }; r.draw(list, at); r.draw(list, at);");

        Assert.Equal(2, scripts.Number("gl.uploads.length"));
        Assert.Equal(0, scripts.Number("gl.textures"));
        Assert.Equal([75, 9, 4.5], scripts.Get<double[]>("gl.views[gl.views.length - 1]"));

        scripts.Run("list.pulses.count = 0; gl.uploads.length = 0; r.draw(list, at);");
        Assert.Equal(0, scripts.Number("gl.uploads.length"));

        scripts.Run("list.version++; r.draw(list, at);");
        Assert.True(scripts.Is("gl.uploads.length > 4"));
        Assert.Equal(0, scripts.Number("gl.textures")); // the same names
    }

    [Fact]
    public void The_small_names_have_the_contrast_that_small_text_needs()
    {
        // Such a name lies beside its circle, on the background of the map.
        var scripts = Create().Run("function light(c) { return [0.2126, 0.7152, 0.0722].reduce(function (sum, share, i) { return sum + share * (c[i] <= 0.04045 ? c[i] / 12.92 : Math.pow((c[i] + 0.055) / 1.055, 2.4)); }, 0); }");

        Assert.True(scripts.Number("(light(theme.labels[1].color) + 0.05) / (light(theme.background) + 0.05)") >= 4.5);
        // A large name of a repository that steps back is still as good. The small ones do not step back in the dark (see the scene).
        Assert.True(scripts.Number("(light(theme.labels[0].color.map(function (c, i) { return theme.background[i] + (c - theme.background[i]) * theme.strengths.names[2]; })) + 0.05) / (light(theme.background) + 0.05)") >= 4.5);
    }

    [Fact]
    public void Text_begins_or_ends_beside_its_anchor_or_lies_around_it()
    {
        // The last buffer has the pulses, the one before it the text. Its first quad is the plate: anchor, then left, top, width and height in pixels of the screen.
        var scripts = Open().Run("function plate(align) { list.labels.align = [align]; list.version++; r.draw(list, at); return gl.uploads[gl.uploads.length - 2].slice(2, 6); } var middle = plate(0), right = plate(1), left = plate(-1);");

        Assert.True(scripts.Is("Math.abs(middle[0] + middle[2] / 2) <= 1"), scripts.Text("middle.join()"));
        Assert.True(scripts.Is("right[0] > 0 && right[0] < 6"), scripts.Text("right.join()"));
        Assert.True(scripts.Is("left[0] + left[2] < 0 && left[0] + left[2] > -6"), scripts.Text("left.join()"));
    }

    [Fact]
    public void A_name_that_goes_first_has_a_plate_that_hides_the_marks_below_it()
    {
        var scripts = Open().Run("function plate(style) { list.labels.style = [style]; list.version++; r.draw(list, at); return gl.uploads[gl.uploads.length - 2][10] - theme.labels.length; }");

        // Repository, file, highlighted, selected.
        Assert.Equal([0, 0, 1, 1], scripts.Get<int[]>("[plate(0), plate(1), plate(2), plate(3)]"));
        Assert.True(scripts.Is("theme.firstPlate[3] > theme.plate[3]"));
    }

    [Fact]
    public void Text_that_needs_the_text_engine_stays_in_one_piece()
    {
        // Letters with a mark of their own, right to left, a joined emoji. The others are put together from single characters.
        var scripts = Open().Run("list.labels.text = ['ab a', 'e\\u0301x', '\\u0645\\u0644\\u0641', '\\ud83d\\udc68\\u200d\\ud83d\\udc69', '\\u6587\\u4ef6']; list.labels.count = 5; r.draw(list, at);");

        Assert.Equal(["a", "b", " ", "e\u0301x", "\u0645\u0644\u0641", "\ud83d\udc68\u200d\ud83d\udc69", "\u6587", "\u4ef6"], scripts.Get<string[]>("written"));
        Assert.Equal(5 + 3 + 1 + 1 + 1 + 2, scripts.Number("gl.draws[6][1]")); // plates and pieces; a space is not drawn
    }

    private const string Names = """
        function names(from, count) { list.labels.count = 40; list.labels.text = []; for (var i = 0; i < 40; i++) { list.labels.text.push(Array.from({ length: count }, function (_, n) { return String.fromCharCode(0x4e00 + from + i * count + n); }).join('')); } list.version++; return go(); }
        function go() { gl.draws.length = 0; return r.draw(list, at); }
        function shown() { return gl.draws.length > 6 ? gl.draws[6][1] : 0; }
        // The text a person reads: what the texture has at the places of the pieces. The pulses are written after the text.
        function read() {
            var d = gl.uploads[gl.uploads.length - 2], text = '';
            for (var i = 0; i < d.length; i += 13) if (d[i + 10] < theme.labels.length) { var x = Math.round(d[i + 6] * 4096), y = Math.round(d[i + 7] * gl.heights[gl.heights.length - 1]); text += gl.bound.cells.filter(function (c) { return c.y === y && c.x >= x && c.x < x + d[i + 4]; }).map(function (c) { return c.text; }).join('') || '?'; }
            return text;
        }
        """;

    [Fact]
    public void The_texture_grows_and_then_old_text_makes_room()
    {
        // A character is 24 wide here and a row 32 high: 170 in a row of 4096.
        var scripts = Open().Run(Names + "names(0, 20); var first = gl.heights.join(); for (var i = 1; i < 6; i++) names(i * 800, 20);");
        Assert.Equal("256", scripts.Text("first"));
        Assert.Equal("256,512,1024", scripts.Text("gl.heights.join()"));
        Assert.Equal([256, 512], scripts.Get<int[]>("gl.copied")); // what was there stays, without writing it again
        Assert.Equal(6 * 800, scripts.Number("written.length"));

        // More than a texture of this size holds, in small lists: it stays as it is. One list that needs more: it grows.
        scripts.Run("for (var i = 6; i < 20; i++) names(i * 800, 20);");
        Assert.Equal(1024, scripts.Number("Math.max.apply(null, gl.heights)"));
        scripts.Run("names(0, 150);");
        Assert.Equal(2048, scripts.Number("Math.max.apply(null, gl.heights)"));
        Assert.True(scripts.Is("read() === list.labels.text.join('')"));
        Assert.Equal(40 + 40 * 150, scripts.Number("shown()"));
        Assert.Equal(2, scripts.Number("gl.made.texture - gl.deleted.texture")); // the names and the letters of the dots
    }

    [Fact]
    public void A_name_that_was_begun_when_old_text_made_room_is_whole()
    {
        // 32 rows of 170 characters, 4800 of them used: the texture is full after 640 more, in the middle of a name of 21.
        var scripts = Open().Run(Names + "for (var i = 0; i < 6; i++) names(i * 800, 20); var before = written.length; names(4800, 21);");

        Assert.True(scripts.Is("read() === list.labels.text.join('')"));
        Assert.Equal(40 * 21, scripts.Number("written.length - before")); // and nothing is written twice
        Assert.Equal(40 + 40 * 21, scripts.Number("shown()"));
    }

    [Fact]
    public void Names_that_are_shown_stay_while_old_text_makes_room()
    {
        // The texture is full. One name of forty changes, and a character takes a millisecond: the others must not go for the time of writing them again.
        var scripts = Open().Run(Names + "for (var i = 0; i < 6; i++) names(i * 800, 20); names(4800, 15); slow = 1; list.labels.text[0] = String.fromCharCode.apply(null, Array.from({ length: 60 }, function (_, i) { return 0x8000 + i; })); list.version++; var seen = [], more = true; while (more) { more = go(); seen.push(shown()); }");

        Assert.True(scripts.Is("gl.made.texture > 3 && seen.length > 5 && seen.every(function (n) { return n >= 39 * 16; })"), scripts.Text("gl.made.texture + ': ' + seen.join()"));
        Assert.True(scripts.Is("read() === list.labels.text.join('')"));
        Assert.Equal(2, scripts.Number("gl.made.texture - gl.deleted.texture")); // the names and the letters of the dots
    }

    [Fact]
    public void Names_that_are_shown_stay_when_the_measures_of_old_names_are_forgotten()
    {
        // Forty names stay while thousands of others, written with a few letters, pass by, until the oldest measures are dropped. The next name makes room in the
        // full texture: then the forty must still be known as shown.
        var scripts = Open().Run(Names + """
            for (var i = 0; i < 6; i++) names(i * 800, 20);
            names(4800, 14);
            ['x', 'y', 'style', 'align'].forEach(function (f) { list.labels[f] = new Array(200).fill(0); }); list.labels.offset = new Array(200).fill(1);
            var kept = list.labels.text.slice(), letters = 'abcdefghijklmnopqrstuvwxyz', n = 0, size = 0, forgotten = false, set = Map.prototype.set;
            // 5440 characters have room, and 4800 + 560 + 26 are there: 52 more leave two, so the last name needs room with its third.
            list.labels.text.push(letters + String.fromCharCode.apply(null, Array.from({ length: 52 }, function (_, i) { return 0x7000 + i; }))); list.labels.count = 41; list.version++; go();
            Map.prototype.set = function (key, value) { set.call(this, key, value); if (value && value.pieces) { forgotten = forgotten || this.size < size; size = this.size; } return this; };
            while (!forgotten && n < 9000) {
                list.labels.text = kept.slice();
                for (var i = 0; i < 160; i++, n++) list.labels.text.push(letters[n % 26] + letters[Math.floor(n / 26) % 26] + letters[Math.floor(n / 676) % 26]);
                list.labels.count = 200; list.version++; go();
            }
            Map.prototype.set = set;
            var textures = gl.made.texture;
            list.labels.text = [String.fromCharCode.apply(null, Array.from({ length: 100 }, function (_, i) { return 0x8000 + i; }))].concat(kept.slice(1)); list.labels.count = 40; list.version++; slow = 1;
            var seen = [], more = true; while (more) { more = go(); seen.push(shown()); }
            """);

        Assert.True(scripts.Is("forgotten && gl.made.texture === textures + 1"), scripts.Text("[forgotten, n, textures, gl.made.texture].join()"));
        Assert.True(scripts.Is("seen.length > 5 && seen.every(function (n) { return n >= 39 * 15; })"), scripts.Text("seen.join()"));
        Assert.True(scripts.Is("read() === list.labels.text.join('')"));
    }

    [Fact]
    public void What_does_not_fit_into_the_largest_texture_is_a_gap_until_the_next_list()
    {
        // 42 characters in a row of 1024, 32 rows.
        var scripts = Open().Run("gl.largest = 1024; r.dispose(); r = R.create(); r.init(stage, theme, ask); r.resize(300, 200, 1.5);" + Names + "names(0, 60); var most = shown(), wide = written.length; written.length = 0; list.labels.text = [list.labels.text[39]]; list.labels.count = 1; list.version++; go();");

        Assert.Equal(1024, scripts.Number("gl.heights[gl.heights.length - 1]"));
        Assert.Equal(40 + 40 * 60, scripts.Number("most"));
        Assert.InRange(scripts.Number("wide"), 1200, 1344);
        Assert.Equal(60, scripts.Number("written.length")); // the last name was a gap, and is whole now
    }

    [Fact]
    public void Many_new_names_are_prepared_over_several_frames()
    {
        // Each character takes one millisecond.
        var scripts = Open().Run(Names + "r.draw(list, at); slow = 1; written.length = 0; var began = clock, more = [names(0, 10)], ms = [clock - began], seen = [shown()];");
        Assert.Equal("true 6 0", scripts.Text("more[0] + ' ' + ms[0] + ' ' + seen[0]")); // no half names

        scripts.Run("while (more[more.length - 1]) { began = clock; more.push(go()); ms.push(clock - began); seen.push(shown()); }");
        Assert.True(scripts.Is("Math.max.apply(null, ms) === 6"));
        Assert.Equal(400, scripts.Number("written.length"));
        Assert.Equal(67, scripts.Number("more.length"));
        Assert.True(scripts.Is("seen.every(function (n, i) { return n % 11 === 0 && (i === 0 || n >= seen[i - 1]); })"));
        Assert.Equal(440, scripts.Number("shown()"));

        // Names that are known stay when a new list comes in the middle of it.
        scripts.Run("list.labels.text[39] = String.fromCharCode(0x9000, 0x9001, 0x9002, 0x9003, 0x9004, 0x9005, 0x9006, 0x9007); list.version++; var next = go();");
        Assert.Equal("true 429", scripts.Text("next + ' ' + shown()"));
        // One that takes longer than a frame allows is prepared all the same.
        scripts.Run("slow = 50; list.labels.text[0] = 'q'; list.version++; var turns = 0; while (r.draw(list, at)) turns++;");
        Assert.InRange(scripts.Number("turns"), 1, 4);
        // Also when the time is over before the first one.
        scripts.Run("window.performance.now = function () { return clock += 10; }; list.labels.text[0] = 'uvw'; list.version++; turns = 0; while (turns < 50 && r.draw(list, at)) turns++;");
        Assert.InRange(scripts.Number("turns"), 1, 4);
    }

    [Fact]
    public void Another_pixel_ratio_writes_the_text_again_and_leaves_no_texture()
    {
        var scripts = Open().Run("r.draw(list, at); written.length = 0; r.resize(300, 200, 2); r.draw(list, at);");

        Assert.True(scripts.Is("written.length > 0 && gl.made.texture === 3 && gl.deleted.texture === 1"));
        Assert.Equal([600, 400], scripts.Get<double[]>("[stage.children[0].width, stage.children[0].height]"));
        scripts.Run("written.length = 0; r.resize(500, 200, 2); r.draw(list, at);");
        Assert.Equal(0, scripts.Number("written.length"));
    }

    [Fact]
    public void A_lost_context_is_built_again_with_the_last_picture()
    {
        var scripts = Open().Run("r.draw(list, at); var canvas = stage.children[0], prevented = false; canvas.fire('webglcontextlost', { preventDefault: function () { prevented = true; } }); gl.draws.length = 0; at = { x: 1, y: 1, k: 1 }; r.draw(list, at); r.resize(310, 200, 2); r.draw(list, at);");
        Assert.True(scripts.Is("prevented && gl.draws.length === 0"));

        // The map can be at rest: the renderer asks for the frame that shows it again.
        scripts.Run("gl.uploads.length = 0; canvas.fire('webglcontextrestored', {});");
        Assert.Equal([1, 0], scripts.Get<int[]>("[asked, timers.size]"));
        scripts.Run("r.draw(list, at);");
        Assert.True(scripts.Is("gl.draws.length === 7 && gl.uploads.length === 7 && gl.made.program === 8"));
        Assert.Equal([2, 2, 2], scripts.Get<double[]>("gl.views[gl.views.length - 1]"));
    }

    [Fact]
    public void A_context_that_stays_away_or_cannot_be_built_again_is_an_error()
    {
        const string Try = "(function () { try { r.draw(list, at); return ''; } catch (e) { return e.message; } })()";
        var scripts = Open().Run("r.draw(list, at); var canvas = stage.children[0]; canvas.fire('webglcontextlost', { preventDefault: function () {} }); pass(9000);");
        Assert.Equal("", scripts.Text(Try));
        Assert.Equal(0, scripts.Number("asked"));
        // At rest nobody draws, so the renderer asks for one frame, in which it says what is wrong.
        scripts.Run("pass(2000);");
        Assert.Equal([1, 0], scripts.Get<int[]>("[asked, timers.size]"));
        Assert.Contains("did not give them back", scripts.Text(Try), StringComparison.Ordinal);

        // It can come back later still, as long as nobody was told.
        scripts.Run("canvas.fire('webglcontextrestored', {});");
        Assert.Equal("", scripts.Text(Try));

        scripts.Run("canvas.fire('webglcontextlost', { preventDefault: function () {} }); gl.compiles = false; asked = 0; canvas.fire('webglcontextrestored', {});");
        Assert.Equal(1, scripts.Number("asked"));
        Assert.Contains("shader", scripts.Text(Try), StringComparison.Ordinal);
        scripts.Run("r.dispose();");
        Assert.Equal(0, scripts.Number("stage.children.length"));
    }

    [Fact]
    public void A_context_that_is_lost_again_has_the_whole_time_once_more()
    {
        const string Lose = "canvas.fire('webglcontextlost', { preventDefault: function () {} });";
        const string Try = "(function () { try { r.draw(list, at); return ''; } catch (e) { return e.message; } })()";
        var scripts = Open().Run("r.draw(list, at); var canvas = stage.children[0]; " + Lose + " pass(6000); canvas.fire('webglcontextrestored', {}); " + Lose + " pass(6000);");
        Assert.Equal([1, 1], scripts.Get<int[]>("[asked, timers.size]")); // for the picture after the first loss; the first timer is gone
        Assert.Equal("", scripts.Text(Try));

        scripts.Run("pass(4000);");
        Assert.Equal([2, 0], scripts.Get<int[]>("[asked, timers.size]"));
        Assert.Contains("did not give them back", scripts.Text(Try), StringComparison.Ordinal);
    }

    [Fact]
    public void It_does_not_begin_without_a_way_to_ask_for_a_frame()
    {
        var scripts = Create().Run("var r = R.create(), said = ''; try { r.init(stage, theme); } catch (e) { said = e.message; } r.dispose();");

        Assert.Contains("askForFrame", scripts.Text("said"), StringComparison.Ordinal);
        Assert.Equal([0, 0], scripts.Get<int[]>("[stage.children.length, listeners]"));
    }

    [Fact]
    public void Opening_and_closing_a_hundred_times_leaves_nothing()
    {
        var scripts = Create().Run("var list = gmList(), at = { x: 5, y: 6, k: 2 }; for (var i = 0; i < 100; i++) { var r = R.create(); r.init(stage, theme, ask); r.resize(300, 200, 1.5); r.draw(list, at); if (i % 2) stage.children[0].fire('webglcontextlost', { preventDefault: function () {} }); r.dispose(); }");

        // Each context is given back, and what was in it goes with it.
        Assert.Equal([100, 0, 0, 0], scripts.Get<int[]>("[gl.released, listeners, stage.children.length, timers.size]"));
        scripts.Run("pass(20000);");
        Assert.Equal(0, scripts.Number("asked"));
    }

    [Fact]
    public void Without_WebGL_the_reason_is_said_and_nothing_stays()
    {
        var scripts = Create().Run("gl.offered = false; var r = R.create(), said = ''; try { r.init(stage, theme, ask); } catch (e) { said = e.message; }");

        Assert.Contains("WebGL 2", scripts.Text("said"), StringComparison.Ordinal);
        scripts.Run("r.dispose();");
        Assert.True(scripts.Is("stage.children.length === 0 && listeners === 0"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("r.init(stage, theme, ask);")]
    [InlineData("r.init(stage, theme, ask); r.resize(300, 200, 1);")]
    [InlineData("r.init(stage, theme, ask); r.resize(300, 200, 1); r.draw(gmList(), { x: 0, y: 0, k: 1 });")]
    [InlineData("gl.compiles = false; try { r.init(stage, theme, ask); } catch (e) { }")]
    [InlineData("r.init(stage, theme, ask); stage.children[0].fire('webglcontextlost', { preventDefault: function () {} });")]
    public void It_can_be_ended_at_any_time(string before)
    {
        var scripts = Create().Run($"var r = R.create(); {before} var had = stage.children.length; r.dispose(); r.dispose();");

        Assert.True(scripts.Is("stage.children.length === 0 && listeners === 0 && gl.released === had"));
    }

    [Fact]
    public void It_is_loaded_before_the_host_and_writes_no_markup()
    {
        var app = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "App.razor"));
        var order = Regex.Matches(app, "js/activity/activity-([a-z-]+)\\.js").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(1, order.Count(n => n == "renderer"));
        Assert.True(order.IndexOf("scene") < order.IndexOf("renderer") && order.IndexOf("renderer") < order.IndexOf("host"));
        Assert.DoesNotMatch("innerHTML|insertAdjacentHTML|outerHTML|document\\.write|fetch\\(|import\\(", Source);
        Assert.Single(Directory.GetFiles(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity"), "activity-renderer*"));
    }

    // The stars. `night` is the look with them, and `sky` a sky as that of activity-sky.js.

    private const string Night = """
        function readToken(name) { if (!(name in tokens)) throw new Error('no ' + name); return tokens[name]; }
        var night = R.theme(readToken, { stars: true }), sky = { x: 0.25, y: 0.5, fly: 0.125, glow: 0.6, tile: 315 };
        """;

    private static ActivityScripts OpenAtNight() => Create().Run(Night + "var r = R.create(), list = gmList(), at = { x: 5, y: 6, k: 2 }; r.init(stage, night, ask); r.resize(300, 200, 1.5);");

    private static double[] Color(string hex) => [.. new[] { 1, 3, 5 }.Select(i => Convert.ToInt32(hex.Substring(i, 2), 16) / 255d)];

    [Fact]
    public void Without_the_choice_the_look_is_the_usual_one_and_reads_nothing_of_the_sky()
    {
        var scripts = Create().Run(Night + "var read = []; function noting(name) { read.push(name); return readToken(name); } var looks = [R.theme(noting), R.theme(noting, { stars: false }), R.theme(noting, {})].map(function (l) { return JSON.stringify(l); });");

        Assert.True(scripts.Is("looks[0] === looks[1] && looks[1] === looks[2] && JSON.parse(looks[0]).stars === null"));
        Assert.True(scripts.Is("read.length > 0 && !read.some(function (n) { return n.indexOf('--activity-') === 0; })"));
    }

    [Fact]
    public void The_look_with_stars_has_the_background_the_areas_and_the_stars_of_its_own()
    {
        var scripts = Create().Run(Night);

        Assert.Equal([.. Color("#05070c"), 1], scripts.Get<double[]>("night.background"));
        Assert.True(scripts.Is("night.nodes.slice(30, 37).every(function (n) { return n.fill.join() === " + $"[{string.Join(", ", Color("#0d111a").Select(c => c.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))}, 0.32]" + ".join(); })"));
        Assert.True(scripts.Is("theme.nodes.slice(30, 37).every(function (n) { return n.fill[3] === 0.6; })"));
        Assert.Equal([.. Color("#c7d9ff"), 1], scripts.Get<double[]>("night.stars.cool"));
        Assert.Equal([.. Color("#ffdebd"), 1], scripts.Get<double[]>("night.stars.warm"));
    }

    /// <summary>The buffers and the texts on the card are of the first look, and they stay with the second one.</summary>
    [Fact]
    public void The_two_looks_differ_in_colors_only()
    {
        var scripts = Create().Run(Night + """
            var differ = new Set();
            function isColor(v) { return Array.isArray(v) && v.length === 4 && v.every(function (n) { return typeof n === 'number'; }); }
            function compare(a, b, name) {
                if (JSON.stringify(a) === JSON.stringify(b)) return;
                if (isColor(a) && isColor(b) || name === 'stars' || name === 'shade') { differ.add(name); return; }
                if (typeof a !== 'object' || typeof b !== 'object' || Object.keys(a).join() !== Object.keys(b).join()) { differ.add('!' + name); return; }
                Object.keys(a).forEach(function (k) { compare(a[k], b[k], /^\d+$/.test(k) ? name : name + '.' + k); });
            }
            Object.keys(theme).forEach(function (k) { compare(theme[k], night[k], k); });
            """);

        Assert.Equal(["background", "firstPlate", "letters.looks.fill", "nodes.fill", "nodes.stroke", "plate", "shade", "stars"], scripts.Get<string[]>("Array.from(differ).sort()"));
    }

    [Fact]
    public void What_has_a_share_of_the_background_gets_it_from_the_night_and_every_other_color_stays()
    {
        var scripts = Create().Run(Night + """
            function rgb(name) { var v = parseInt(tokens[name].slice(1), 16); return [v >> 16, (v >> 8) & 255, v & 255]; }
            function same(color, a, b, share, alpha) { return color.every(function (c, i) { return Math.abs(c - (i === 3 ? alpha === undefined ? 1 : alpha : (a[i] + (b[i] - a[i]) * share) / 255)) < 1e-9; }); }
            var back = rgb('--activity-sky-back'), card = rgb('--activity-sky-card'), text = rgb('--text-primary'), quiet = rgb('--text-secondary'), n = night.nodes;
            var changes = [quiet, rgb('--success'), rgb('--warning'), rgb('--error'), quiet, quiet];
            function kinds(act) { return [0, 1, 2, 3, 4, 5].every(function (i) { return act(i, changes[i]); }); }
            """);

        Assert.True(scripts.Is("same(n[0].fill, back, text, 0.5) && same(n[37].fill, back, text, 0.64)")); // a repository, and the one of the shown commit
        Assert.True(scripts.Is("kinds(function (i, c) { return same(n[6 + i].fill, card, c, i ? 0.42 : 0); })")); // folders
        Assert.True(scripts.Is("kinds(function (i, c) { return same(n[12 + i].fill, back, c, i === 3 ? 0.2 : 1) && same(n[12 + i].stroke, back, c, 1); })")); // dots without a letter
        Assert.True(scripts.Is("kinds(function (i, c) { return same(n[18 + i].fill, back, c, 0.55); })")); // a mark for several files
        Assert.True(scripts.Is("kinds(function (i, c) { var l = night.letters.looks[i]; return same(l.fill, back, c, c === quiet ? 0 : 0.12) && same(l.color, back, c, 1) && same(l.stroke, back, c, 1); })")); // dots with a letter
        Assert.True(scripts.Is("same(night.plate, back, back, 0, 0.72) && same(night.firstPlate, back, back, 0, 0.92)"));
        // What has no share of it: the lines of the areas, files that are live, renamed or in conflict, the rings, the arrows, the names, the glow.
        Assert.True(scripts.Is("['renamed', 'conflict', 'rings', 'pulses', 'edges', 'labels', 'heat', 'strengths'].every(function (k) { return JSON.stringify(theme[k]) === JSON.stringify(night[k]); })"));
        Assert.True(scripts.Is("JSON.stringify(theme.nodes.slice(24, 30)) === JSON.stringify(n.slice(24, 30)) && theme.nodes.slice(30, 37).every(function (a, i) { return a.stroke.join() === n[30 + i].stroke.join(); })"));
    }

    [Fact]
    public void Every_name_is_at_least_as_easy_to_read_at_night()
    {
        var scripts = Create().Run(Night + """
            function light(c) { return [0.2126, 0.7152, 0.0722].reduce(function (sum, share, i) { return sum + share * (c[i] <= 0.03928 ? c[i] / 12.92 : Math.pow((c[i] + 0.055) / 1.055, 2.4)); }, 0); }
            function contrast(a, b) { var x = light(a), y = light(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); }
            """);

        Assert.True(scripts.Is("night.labels.length === 4 && night.labels.every(function (l, i) { return contrast(l.color, night.background) >= contrast(theme.labels[i].color, theme.background); })"));
    }

    [Fact]
    public void Another_look_changes_colors_on_the_card_and_makes_nothing_new()
    {
        var scripts = Open().Run(Night + "r.draw(list, at); gl.uploads.length = gl.draws.length = 0; r.draw(list, at); var was = { uploads: gl.uploads.length, made: JSON.stringify(gl.made), sources: gl.sources.length, shapes: gl.shapes.length, textures: gl.textures, letters: gl.letterUploads, draws: JSON.stringify(gl.draws), fill: gl.uniforms.uFill.join(), written: written.length }; gl.uploads.length = gl.draws.length = 0; r.setLook(night);");

        Assert.Equal(Color("#05070c").Select(c => Math.Round(c, 5)), scripts.Get<double[]>("gl.uniforms.uBack").Select(c => Math.Round(c, 5)));
        Assert.True(scripts.Is("gl.uniforms.uFill.join() !== was.fill"));
        // The names are in the next picture, and nothing is sent again for them.
        Assert.False(scripts.Is("r.draw(list, at)"));
        Assert.True(scripts.Is("JSON.stringify(gl.draws) === was.draws && gl.uploads.length === was.uploads"));
        Assert.True(scripts.Is("JSON.stringify(gl.made) === was.made && gl.sources.length === was.sources && gl.shapes.length === was.shapes && gl.textures === was.textures && gl.letterUploads === was.letters && written.length === was.written && stage.children.length === 1"));

        scripts.Run("r.setLook(theme);");
        Assert.True(scripts.Is("gl.uniforms.uFill.join() === was.fill"));
    }

    [Theory]
    [InlineData("night", "null")] // less detail
    [InlineData("night", "undefined")]
    [InlineData("theme", "sky")]
    public void Without_a_sky_or_without_its_look_there_is_nothing_of_the_stars(string look, string stars)
    {
        var scripts = Open().Run(Night + $"r.setLook({look}); r.draw(list, at, {stars});");

        Assert.Equal([0, 4, 7, 7], scripts.Get<int[]>("[gl.points.length, gl.made.program, gl.draws.length, gl.uploads.length]"));
        Assert.True(scripts.Is("gl.calls.every(function (c) { return c === 'ONE ONE_MINUS_SRC_ALPHA'; })"));
    }

    [Fact]
    public void The_stars_are_one_call_behind_everything_and_only_add_light()
    {
        var scripts = OpenAtNight().Run("r.draw(list, at, sky); r.draw(list, at, sky);");

        Assert.Equal([2, 5], scripts.Get<int[]>("[gl.points.length, gl.made.program]")); // the program is made once
        Assert.Equal("POINTS 0 2200 ONE ONE", scripts.Text("[gl.points[0].kind, gl.points[0].first, gl.points[0].count, gl.points[0].blending].join(' ')"));
        Assert.Equal(["points", .. Enumerable.Repeat("ONE ONE_MINUS_SRC_ALPHA", 7)], scripts.Get<string[]>("gl.calls.slice(0, 8)"));
        // In device pixels, as the canvas.
        Assert.True(scripts.Is("(function (u) { return u.uSize.join() === '450,300' && u.uDpr === 1.5 && u.uTile === 315 * 1.5 && u.uPan.join() === '0.25,0.5' && u.uFly === 0.125 && u.uGlow === 0.6; })(gl.points[0].uniforms)"));
        Assert.Equal(Color("#c7d9ff"), scripts.Get<double[]>("gl.points[0].uniforms.uCool"));
        Assert.Equal(Color("#ffdebd"), scripts.Get<double[]>("gl.points[0].uniforms.uWarm"));
    }

    [Fact]
    public void The_stars_have_the_same_places_every_time_and_fill_the_tile()
    {
        const string Stars = "gl.shapes.filter(function (s) { return s.length === 8800; })";
        var scripts = OpenAtNight().Run("r.draw(list, at, sky); r.dispose(); r = R.create(); r.init(stage, night, ask); r.resize(300, 200, 1.5); r.draw(list, at, sky);");

        Assert.True(scripts.Is($"{Stars}.length === 2 && {Stars}[0].join() === {Stars}[1].join() && {Stars}[0].every(function (v) {{ return v >= 0 && v <= 1; }})"));
        // Each of the four numbers is spread evenly: a tenth of the stars in each tenth.
        Assert.True(scripts.Is($"[0, 1, 2, 3].every(function (part) {{ var tenths = Array(10).fill(0); {Stars}[0].forEach(function (v, i) {{ if (i % 4 === part) tenths[Math.min(9, Math.floor(v * 10))]++; }}); return tenths.every(function (n) {{ return n > 160 && n < 280; }}); }})"));
    }

    [Fact]
    public void A_star_is_small_and_dark_at_both_ends_of_the_depth()
    {
        var shader = OpenAtNight().Run("r.draw(list, at, sky);").Text("gl.sources.join('\\n')");

        Assert.Contains("gl_PointSize = (2.8 + 1.8 * size) * uDpr;", shader, StringComparison.Ordinal); // 4.6 pixels at most
        Assert.Contains("smoothstep(0.0, 0.25, z) * (1.0 - smoothstep(0.8, 1.0, z)) * uGlow", shader, StringComparison.Ordinal);
        Assert.Contains("(0.30 + 0.45 * size)", shader, StringComparison.Ordinal);
    }

    [Fact]
    public void Whether_names_are_missing_does_not_depend_on_the_stars()
    {
        foreach (var slow in new[] { 0, 50 })
            Assert.True(Create().Run(Night + $"slow = {slow}; var told = [null, sky].map(function (s) {{ var r = R.create(); r.init(stage, night, ask); r.resize(300, 200, 1.5); return [r.draw(gmList(), {{ x: 5, y: 6, k: 2 }}, s), r.draw(gmList(), {{ x: 5, y: 6, k: 2 }}, s)].join(); }});").Is("told[0] === told[1]"));
    }

    [Fact]
    public void A_look_that_is_set_while_the_card_is_away_is_there_when_it_comes_back()
    {
        var scripts = Open().Run(Night + "r.draw(list, at); var canvas = stage.children[0]; canvas.fire('webglcontextlost', { preventDefault: function () {} }); gl.draws.length = 0; var back = gl.uniforms.uBack.join(); r.setLook(night); r.draw(list, at, sky);");
        Assert.True(scripts.Is("gl.draws.length === 0 && gl.points.length === 0 && gl.uniforms.uBack.join() === back"));

        scripts.Run("canvas.fire('webglcontextrestored', {}); r.draw(list, at, sky);");
        Assert.Equal([1, 7], scripts.Get<int[]>("[gl.points.length, gl.draws.length]"));
        Assert.True(scripts.Is("gl.uniforms.uBack.join() !== back"));

        // Also when the stars were there before: their program went with the card.
        scripts.Run("var made = gl.made.program; canvas.fire('webglcontextlost', { preventDefault: function () {} }); canvas.fire('webglcontextrestored', {}); r.draw(list, at, sky);");
        Assert.Equal([2, 5], scripts.Get<int[]>("[gl.points.length, gl.made.program - made]"));
    }

    [Fact]
    public void Stars_that_the_card_does_not_take_are_an_error_and_a_map_without_them_is_not()
    {
        const string Try = "(function () { try { r.draw(list, at, sky); return ''; } catch (e) { return e.message; } })()";
        var scripts = OpenAtNight().Run("r.draw(list, at, null); gl.compiles = false;");

        Assert.Contains("shader", scripts.Text(Try), StringComparison.Ordinal);
        scripts.Run("gl.draws.length = 0; r.draw(list, at, null);");
        Assert.Equal(7, scripts.Number("gl.draws.length"));
    }

    // Theatre mode: the canvas is larger than the map. The space is 300 by 200 here, and the free area begins at 100.

    private const string Area = "var area = { x: 100.4, y: 10, width: 199.6, height: 150, clip: { left: 3, top: 10.5, right: 298.7, bottom: 160.3 }, free: 100.4 };";

    private static ActivityScripts OpenInSpace() => OpenAtNight().Run(Area);

    [Fact]
    public void The_canvas_moves_to_another_element_and_nothing_is_made_or_sent_again()
    {
        var scripts = Open().Run(Night + "r.draw(list, at); var canvas = stage.children[0], other = holder(), made = JSON.stringify(gl.made), sources = gl.sources.length, shapes = gl.shapes.length, letters = gl.letterUploads, before = written.length, heard = listeners; gl.uploads.length = gl.draws.length = gl.textures = 0; r.place(other); r.draw(list, at);");

        Assert.True(scripts.Is("stage.children.length === 0 && other.children.length === 1 && other.children[0] === canvas"));
        Assert.True(scripts.Is("JSON.stringify(gl.made) === made && gl.sources.length === sources && gl.shapes.length === shapes && gl.letterUploads === letters && gl.textures === 0 && written.length === before && listeners === heard && gl.released === 0 && asked === 0"));
        Assert.Equal([1, 7], scripts.Get<int[]>("[gl.uploads.length, gl.draws.length]")); // the pulses, as in every frame

        // The same element once more is no move, and it ends where it is.
        scripts.Run("var moves = 0, append = other.appendChild; other.appendChild = function (c) { moves++; append.call(other, c); }; r.place(other);");
        Assert.Equal(0, scripts.Number("moves"));
        scripts.Run("r.dispose();");
        Assert.Equal([0, 0], scripts.Get<int[]>("[other.children.length, listeners]"));
    }

    [Fact]
    public void The_canvas_moves_while_the_card_is_away_and_a_second_map_in_the_same_element_stays()
    {
        var scripts = Open().Run("r.draw(list, at); var other = holder(), canvas = stage.children[0]; canvas.fire('webglcontextlost', { preventDefault: function () {} }); r.place(other); canvas.fire('webglcontextrestored', {}); gl.draws.length = 0; r.draw(list, at);");
        Assert.True(scripts.Is("other.children[0] === canvas && gl.draws.length === 7"));

        scripts.Run("var next = R.create(); next.init(stage, theme, ask); next.place(other); r.dispose();");
        Assert.True(scripts.Is("other.children.length === 1 && other.children[0] !== canvas"));
    }

    [Fact]
    public void Only_the_marks_are_cut_at_the_clip_and_the_clear_and_the_stars_have_the_whole_canvas()
    {
        var scripts = OpenInSpace().Run("r.draw(list, at, sky); gl.steps.length = 0; r.draw(list, at, sky, area);");

        var steps = scripts.Get<string[]>("gl.steps").Where(s => !s.EndsWith("BLEND", StringComparison.Ordinal)).ToArray();
        // At 1.5 each side is on a whole pixel, and y goes up from the bottom of the space: left 4.5, right 448.05, bottom (200 - 160.3) * 1.5 = 59.55, top (200 - 10.5) * 1.5 = 284.25.
        Assert.Equal(["disable SCISSOR_TEST", "clear", "stars", "enable SCISSOR_TEST", "scissor 5,60,443,224", .. Enumerable.Repeat("marks", 7), "disable SCISSOR_TEST"], steps);
    }

    [Theory]
    [InlineData("left: 0, top: 210, right: 300, bottom: 160", "scissor 0,60,450,0")] // scrolled out of its box
    [InlineData("left: 200, top: 0, right: 100, bottom: 200", "scissor 300,0,0,300")]
    public void A_clip_without_room_shows_no_mark_and_is_no_error_of_the_card(string clip, string expected)
    {
        // A width below zero is refused by the card, which then keeps the box of before.
        Assert.Contains(expected, OpenInSpace().Run($"area.clip = {{ {clip} }}; r.draw(list, at, sky, area);").Get<string[]>("gl.steps"));
    }

    [Fact]
    public void The_marks_move_with_the_free_area_by_whole_pixels_and_the_stars_have_their_middle_there()
    {
        var scripts = OpenInSpace().Run("at = { x: 5.3, y: 6.1, k: 2 }; r.draw(list, at, sky, area);");

        // 100.4 * 1.5 is 150.6. Only the way to the free area is rounded, so a mark stays where it was between the pixels.
        Assert.Equal([(5.3 * 1.5) + 151, (6.1 * 1.5) + 15, 3], scripts.Get<double[]>("gl.views[gl.views.length - 1]"));
        Assert.True(scripts.Is("gl.programs.slice(0, 4).every(function (p) { return p.uniforms.uSize.join() === '450,300' && p.uniforms.uView.join() === gl.programs[0].uniforms.uView.join(); })"));
        // From the middle of the canvas: 151 + 299 / 2 - 225 and 15 + 225 / 2 - 150.
        Assert.Equal([75.5, -22.5], scripts.Get<double[]>("gl.points[0].uniforms.uMid"));
        Assert.Contains("vec4((at.x + uMid.x) / uSize.x * 2.0, -(at.y + uMid.y) / uSize.y * 2.0, 0.0, 1.0)", scripts.Text("gl.programs[4].sources[0]"), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_kind_of_mark_has_less_light_left_of_the_free_area()
    {
        var scripts = OpenInSpace().Run("r.draw(list, at, sky, area);");

        Assert.Equal("""{"light":0.35,"inside":15,"width":48}""", scripts.Text("JSON.stringify(night.shade)"));
        Assert.True(scripts.Is("theme.shade === null"));
        // The light, where the soft edge begins and how wide it is, in pixels of the page.
        Assert.True(scripts.Is("gl.programs.length === 5 && gl.programs.slice(0, 4).every(function (p) { var u = p.uniforms; return u.uShade.length === 3 && u.uShade[0] === 0.35 && Math.abs(u.uShade[1] - 85.4) < 1e-9 && u.uShade[2] === 48 && u.uDpr === 1.5 && u.uBack.every(function (c, i) { return Math.abs(c - night.background[i]) < 1e-6; }); })"));
        Assert.False(scripts.Is("'uShade' in gl.programs[4].uniforms"));
    }

    [Theory]
    [InlineData("r.draw(list, at, sky);")]
    [InlineData("r.draw(list, at, sky, null);")]
    [InlineData("r.draw(list, at, sky, area); gl.steps.length = 0; r.draw(list, at, sky, null);")] // also directly after one
    public void Without_an_area_nothing_is_cut_moved_or_darker(string draw)
    {
        var scripts = OpenInSpace().Run(draw);

        Assert.True(scripts.Is("!gl.steps.some(function (s) { return s === 'enable SCISSOR_TEST' || s.indexOf('scissor') === 0; })"));
        Assert.Equal([7.5, 9, 3], scripts.Get<double[]>("gl.views[gl.views.length - 1]"));
        Assert.Equal([0, 0], scripts.Get<double[]>("gl.points[gl.points.length - 1].uniforms.uMid"));
        Assert.True(scripts.Is(Neutral));
    }

    /// <summary>The full light, and an edge that ends at 0, left of every pixel: a width of 0 is not defined for the card.</summary>
    private const string Neutral = "gl.programs.slice(0, 4).every(function (p) { return p.uniforms.uShade[0] === 1 && p.uniforms.uShade[1] + p.uniforms.uShade[2] <= 0 && p.uniforms.uShade[2] > 0; })";

    [Theory]
    [InlineData("area.free = 0;")] // the panel is closed or below the map
    [InlineData("r.setLook(theme);")]
    public void Without_a_panel_over_the_map_there_is_a_clip_and_no_shade(string before)
    {
        var scripts = OpenInSpace().Run(before + " r.draw(list, at, sky, area);");

        Assert.True(scripts.Is(Neutral + " && gl.steps.indexOf('enable SCISSOR_TEST') > 0"));
    }

    [Fact]
    public void An_area_changes_nothing_in_what_draw_returns_and_sends()
    {
        foreach (var slow in new[] { 0, 50 })
            Assert.True(Create().Run(Night + Area + $"slow = {slow}; var told = [null, area].map(function (a) {{ var r = R.create(), before = gl.uploads.length; r.init(stage, night, ask); r.resize(300, 200, 1.5); return [r.draw(gmList(), {{ x: 5, y: 6, k: 2 }}, sky, a), r.draw(gmList(), {{ x: 5, y: 6, k: 2 }}, sky, a), gl.uploads.length - before].join(); }});").Is("told[0] === told[1]"));
    }

    private const string Shade = "vec4 shade(vec4 c) { return vec4(mix(uBack * c.a, c.rgb, mix(uShade.x, 1.0, smoothstep(uShade.y * uDpr, (uShade.y + uShade.z) * uDpr, gl_FragCoord.x))), c.a); }";

    /// <summary>With less alpha too, an opaque mark would let the marks below it through, and their light would add up.</summary>
    [Fact]
    public void The_shade_is_the_last_step_of_every_mark_and_keeps_its_alpha()
    {
        var scripts = Open();
        var fragments = scripts.Get<string[]>("gl.programs.map(function (p) { return p.sources[1]; })");

        Assert.Equal(4, fragments.Length);
        Assert.All(fragments[..3], f =>
        {
            Assert.Contains(Shade, f, StringComparison.Ordinal);
            // One place writes the color, and nothing comes after it.
            Assert.Matches(@"[^\w]color = shade\([^;]+\);\s*\}$", f);
            Assert.Single(Regex.Matches(f, @"\bcolor\s*[*+\-/]?=[^=]"));
            foreach (var uniform in new[] { "vec3 uShade", "vec3 uBack", "float uDpr" })
                Assert.Single(Regex.Matches(f, $"uniform {uniform};")); // twice is an error of the card, which the stand-in does not see
        });
        // The panel has text of its own where a name would be: of names nothing is left there, and their plates cover no mark.
        Assert.Contains("vec4 cut(vec4 c) { return c * smoothstep(uShade.y * uDpr, (uShade.y + uShade.z) * uDpr, gl_FragCoord.x); }", fragments[3], StringComparison.Ordinal);
        Assert.Matches(@"[^\w]color = cut\([^;]+\);\s*\}$", fragments[3]);
        Assert.Single(Regex.Matches(fragments[3], @"\bcolor\s*[*+\-/]?=[^=]"));
        Assert.All(new[] { "vec3 uShade", "float uDpr" }, uniform => Assert.Single(Regex.Matches(fragments[3], $"uniform {uniform};")));
        Assert.DoesNotContain("shade(", scripts.Run(Night + "r.setLook(night); r.draw(list, at, sky);").Text("gl.programs[4].sources.join()"), StringComparison.Ordinal);
    }

    /// <summary>
    /// What a person reads over the map: the tint of app.css over marks with the shade of the look, put over each other as the card does it, with the eight bits of the
    /// canvas after each. The formula is that of the shaders (see the test before).
    /// </summary>
    private static ActivityScripts OpenBehindPanel()
    {
        var css = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "app.css"));
        var tint = Regex.Match(css, @"--activity-theatre-tint:\s*rgba\((\d+), (\d+), (\d+), ([\d.]+)\);");
        Assert.True(tint.Success);
        return Create().Run(Night + $"var tint = [{tint.Groups[1].Value} / 255, {tint.Groups[2].Value} / 255, {tint.Groups[3].Value} / 255, {tint.Groups[4].Value}];" + """
            function light(c) { return [0.2126, 0.7152, 0.0722].reduce(function (sum, share, i) { return sum + share * (c[i] <= 0.04045 ? c[i] / 12.92 : Math.pow((c[i] + 0.055) / 1.055, 2.4)); }, 0); }
            function contrast(a, b) { var x = light(a), y = light(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); }
            function rgb(name) { var v = parseInt(readToken(name).slice(1), 16); return [(v >> 16) / 255, ((v >> 8) & 255) / 255, (v & 255) / 255]; }
            function eight(c) { return c.map(function (v) { return Math.round(v * 255) / 255; }); }
            var back = night.background.slice(0, 3), shade = night.shade.light;
            /** Layers from the bottom to the top, each a color and an alpha. */
            function behind(layers) {
                var under = layers.reduce(function (under, l) {
                    return eight(under.map(function (u, i) { var c = l[i] * l[3]; return back[i] * l[3] * (1 - shade) + c * shade + u * (1 - l[3]); }));
                }, eight(back));
                return under.map(function (u, i) { return tint[i] * tint[3] + u * (1 - tint[3]); });
            }
            /** Every color of the look: a list of four numbers. The stars are not marks. */
            var colors = [];
            (function find(value, name) {
                if (Array.isArray(value) && value.length === 4 && value.every(function (n) { return typeof n === 'number'; })) { if (name !== 'marks' && name !== 'names') colors.push(value); return; }
                if (value && typeof value === 'object') Object.keys(value).forEach(function (k) { if (k !== 'stars') find(value[k], k); });
            })(night, '');
            function full(c, alpha) { return c.slice(0, 3).concat(alpha); }
            var stacks = [];
            colors.forEach(function (c) { stacks.push([c], [full(c, 1)], [full(c, 1), full(c, 1), full(c, 1)], [full(c, 0.5), full(c, 0.5), full(c, 0.5), full(c, 0.5)]); });
            // A name on its plate over the circle of a repository over an area, and marks of every kind over each other, opaque and half opaque.
            var name = night.labels[0].color;
            stacks.push([night.nodes[30].fill, night.nodes[0].fill, night.plate, name], [name, full(name, 0.5), name, full(name, 0.5), night.plate, name]);
            var random = gmRandom(11);
            for (var n = 0; n < 4000; n++) stacks.push(Array.from({ length: 8 }, function () { var c = colors[Math.floor(random() * colors.length)]; return full(c, [1, 0.5, random()][Math.floor(random() * 3)]); }));
            var grounds = stacks.map(behind), empty = behind([]);
            var texts = ['--text-primary', '--text-secondary', '--text-muted', '--success', '--warning', '--error', '--info'];
            function worst(name) { return Math.min.apply(null, grounds.map(function (g) { return contrast(rgb(name), g); })); }
            """);
    }

    /// <summary>
    /// The person chose this panel after a trial and knew these values: the map below it shows more, so over its brightest names the quiet texts have less contrast than on
    /// the solid panel, and what is there can be brighter than that panel. Only the main text keeps the 4.5 to 1 of small text. The others must not get worse than what was accepted.
    /// </summary>
    [Fact]
    public void Over_the_brightest_marks_behind_the_panel_the_main_text_can_be_read_and_the_others_keep_what_was_accepted()
    {
        var scripts = OpenBehindPanel();

        Assert.True(scripts.Is("colors.length > 50 && night.labels.every(function (l) { return colors.indexOf(l.color) >= 0; })"));
        scripts.Run("var least = { '--text-primary': 4.5, '--text-secondary': 2.5, '--text-muted': 1.7, '--success': 5.1, '--warning': 5.7, '--error': 3.8, '--info': 4.6 };");
        Assert.True(scripts.Is("Object.keys(least).join() === texts.join()"));
        Assert.Equal([], scripts.Get<string[]>("texts.filter(function (t) { return !(worst(t) >= least[t]); }).map(function (t) { return t + ' ' + worst(t); })"));
    }

    [Fact]
    public void Text_over_the_space_without_a_mark_is_at_least_as_easy_to_read_as_on_the_panel_and_on_the_playback_bar()
    {
        var scripts = OpenBehindPanel();

        Assert.Equal([], scripts.Get<string[]>("texts.filter(function (t) { return !(contrast(rgb(t), empty) >= Math.max(contrast(rgb(t), rgb('--bg-card')), contrast(rgb(t), rgb('--bg-primary')))); })"));
    }

    [Fact]
    public void The_tint_takes_8_percent_of_the_light_of_a_star_and_the_scripts_leave_it_to_the_page()
    {
        var scripts = OpenBehindPanel();

        Assert.True(scripts.Is("tint[3] === 0.08 && tint.slice(0, 3).join() === back.join()")); // of the color of the space, so that nothing gets brighter
        Assert.DoesNotContain("theatre-tint", Source, StringComparison.Ordinal);
    }

    private const string Page = """
        var clock = 1000, slow = 0, listeners = 0, written = [], letters = [], capital = 70, asked = 0, timers = new Map();
        function ask() { asked++; }
        window.setTimeout = function (act, ms) { var id = timers.size + clock; timers.set(id, { act: act, at: clock + ms }); return id; };
        window.clearTimeout = function (id) { timers.delete(id); };
        function pass(ms) { clock += ms; Array.from(timers).forEach(function (t) { if (t[1].at <= clock && timers.delete(t[0])) t[1].act(); }); }
        window.performance = { now: function () { return clock; } };
        function counts() { return { program: 0, texture: 0, buffer: 0, vertexArray: 0, shader: 0 }; }
        var gl = { offered: true, compiles: true, largest: 16384, released: 0, sources: [], uploads: [], uniforms: {}, views: [], draws: [], textures: 0, unit: 'TEXTURE0', alignment: 4, letters: null, letterUploads: 0, shapes: [], points: [], calls: [], blending: null, programs: [], program: null, steps: [], heights: [], copied: [], made: counts(), deleted: counts() };
        /** By name for all programs together, and for the program that got it. */
        function keep(at, value) { gl.uniforms[at] = value; if (gl.program) gl.program.uniforms[at] = value; }
        // Every other name is a constant or a call that does nothing.
        var card = new Proxy({
            createProgram: function () { gl.made.program++; var program = { uniforms: {}, sources: [] }; gl.programs.push(program); return program; }, attachShader: function (program, shader) { program.sources.push(shader.text); }, useProgram: function (program) { gl.program = program; },
            // In which order: the clear, the box for the marks, the stars and the marks.
            enable: function (what) { gl.steps.push('enable ' + what); }, disable: function (what) { gl.steps.push('disable ' + what); }, scissor: function (x, y, width, height) { gl.steps.push('scissor ' + [x, y, width, height].join()); }, clear: function () { gl.steps.push('clear'); }, createTexture: function () { gl.made.texture++; return { cells: [] }; }, deleteTexture: function () { gl.deleted.texture++; },
            // What is written where: a texture is a list of texts with their places, and a copy takes along what is in the rectangle.
            pixelStorei: function (what, value) { if (what === 'UNPACK_ALIGNMENT') gl.alignment = value; }, activeTexture: function (unit) { gl.unit = unit; }, bindTexture: function (t, texture) { if (gl.unit === 'TEXTURE0') gl.bound = texture; }, framebufferTexture2D: function (t, at, kind, texture) { gl.from = texture; },
            createBuffer: function () { gl.made.buffer++; return {}; }, createVertexArray: function () { gl.made.vertexArray++; return {}; }, createShader: function () { return {}; },
            shaderSource: function (s, text) { s.text = text; gl.sources.push(text); }, getShaderParameter: function () { return gl.compiles; }, getProgramParameter: function () { return true; },
            getShaderInfoLog: function () { return 'log'; }, getUniformLocation: function (p, name) { return name; }, getParameter: function () { return gl.largest; },
            getExtension: function (name) { return name === 'WEBGL_lose_context' ? { loseContext: function () { gl.released++; } } : null; },
            uniform3fv: function (at, values) { keep(at, Array.from(values)); }, uniform4fv: function (at, values) { keep(at, Array.from(values)); },
            uniform2f: function (at, x, y) { keep(at, [x, y]); }, blendFunc: function (from, to) { gl.blending = from + ' ' + to; },
            drawArrays: function (kind, first, count) { gl.calls.push('points'); gl.steps.push('stars'); gl.points.push({ kind: kind, first: first, count: count, blending: gl.blending, uniforms: Object.assign({}, gl.uniforms) }); },
            uniform4f: function (at, x, y, z, w) { keep(at, [x, y, z, w]); }, uniform1f: function (at, x) { keep(at, x); },
            uniform3f: function (at, x, y, z) { keep(at, [x, y, z]); if (at === 'uView') gl.views.push([x, y, z]); },
            bufferData: function (t, data, usage) { if (usage === 'DYNAMIC_DRAW') gl.uploads.push(Array.from(data)); else gl.shapes.push(Array.from(data)); },
            texImage2D: function (t, level, format, width, height, border, kind, type, data) { if (gl.unit === 'TEXTURE1') { gl.letterUploads++; gl.letters = { width: width, height: height, alignment: gl.alignment, data: Array.from(data) }; } else gl.heights.push(height); }, texSubImage2D: function (t, level, x, y, width, height, format, type, image) { gl.textures++; image.cells.forEach(function (c) { gl.bound.cells.push({ text: c.text, x: x + c.x, y: y }); }); },
            copyTexSubImage2D: function (t, level, x, y, fromX, fromY, width, height) { gl.copied.push(height); gl.from.cells.forEach(function (c) { if (c.x >= fromX && c.x < fromX + width && c.y >= fromY && c.y < fromY + height) gl.bound.cells.push({ text: c.text, x: x + c.x - fromX, y: y + c.y - fromY }); }); }, drawArraysInstanced: function (t, first, corners, count) { gl.calls.push(gl.blending); gl.steps.push('marks'); gl.draws.push([corners, count]); }
        }, { get: function (target, name) { return name in target ? target[name] : /^[A-Z_0-9]+$/.test(String(name)) ? name : function () {}; } });
        /** A block for each letter: one pixel narrower than its size, two lower, and not where the text begins. */
        function gmInk(cells, width, height) {
            var data = new Uint8Array(4 * width * height);
            cells.forEach(function (c) { for (var y = c.y - c.size + 2; y < c.y; y++) for (var x = c.x + 1; x < c.x + c.size; x++) { if (x < 0 || y < 0 || x >= width || y >= height) throw new Error('cut: ' + c.text + c.size); data[(y * width + x) * 4 + 3] = 255; } });
            return { data: data };
        }
        function pen(canvas) {
            var cells = [];
            return {
                measureText: function (text) { return { width: 20 * Array.from(text).length, actualBoundingBoxAscent: capital }; },
                fillText: function (text, x, y) { if (this.textBaseline === 'alphabetic') { var l = { text: text, font: this.font, size: Number(/ ([\d.]+)px/.exec(this.font)[1]), x: x, y: y }; letters.push(l); cells.push(l); return; } written.push(text); cells.push({ text: text, x: x }); clock += slow; }, clearRect: function () { cells = []; },
                getImageData: function (x, y, width, height) { if (this.textBaseline === 'alphabetic') return gmInk(cells, width, height); return { cells: cells.filter(function (c) { return c.x >= x && c.x < x + width; }).map(function (c) { return { text: c.text, x: c.x - x }; }) }; },
                fillRect: function () {}, save: function () {}, restore: function () {}, beginPath: function () {}, rect: function () {}, clip: function () {}
            };
        }
        /** An element that can hold the canvas. As in a page, what is put in one is no longer in the other. */
        function holder() { return { children: [], appendChild: function (c) { if (c.parentNode) c.remove(); this.children.push(c); c.parentNode = this; } }; }
        var stage = holder();
        var document = {
            createElement: function () {
                var heard = [], canvas = {
                    style: {}, width: 0, height: 0,
                    getContext: function (kind, options) { if (kind === 'webgl2') gl.asked = options; return kind === '2d' ? pen(canvas) : gl.offered ? card : null; },
                    addEventListener: function (t, h) { heard.push([t, h]); listeners++; },
                    removeEventListener: function (t, h) { var i = heard.findIndex(function (l) { return l[0] === t && l[1] === h; }); if (i < 0) throw new Error('not there: ' + t); heard.splice(i, 1); listeners--; },
                    fire: function (t, e) { heard.slice().forEach(function (l) { if (l[0] === t) l[1](e); }); },
                    remove: function () { if (canvas.parentNode) canvas.parentNode.children = canvas.parentNode.children.filter(function (c) { return c !== canvas; }); canvas.parentNode = null; }
                };
                return canvas;
            }
        };
        function gmList() {
            var zeros = Array(40).fill(0), ones = Array(40).fill(1);
            return {
                version: 1, buildScale: 1, fade: 1,
                nodes: { count: 3, under: 1, x: [1, 10, 30], y: [2, 20, 20], r: [30, 4, 4], style: [35, 13, 15], heat: [0, 3, 0], alpha: [1, 1, 0.5], sign: [0, 1, 0], isNew: [0, 0, 1], level: [1, 0, 2], was: [1, 0, 0.5] },
                edges: { count: 1, x1: [0], y1: [0], x2: [10], y2: [10], style: [1], alpha: [1], level: [1], was: [0] },
                curves: { count: 2, x1: [0, 0], y1: [0, 0], cx: [5, 5], cy: [0, 0], x2: [10, 10], y2: [10, 10], style: [2, 3], alpha: [1, 1], level: [0, 0], was: [0, 0] },
                rings: { count: 1, x: [10], y: [20], r: [6], style: [1], alpha: [1] },
                labels: { count: 1, x: zeros, y: zeros, offset: ones, style: zeros, align: zeros, level: ones, was: zeros, text: ['name'] },
                pulses: { count: 1, x: [10], y: [20], r: [9], style: [2], alpha: [0.5], width: [3.5] }
            };
        }
        """;
}
