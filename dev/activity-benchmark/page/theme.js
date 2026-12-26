// The look of the graph as plain data, from the GrayMoon CSS tokens. An adapter gets it in init and reads nothing else.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};

    function parse(color) {
        var hex = /^#([0-9a-f]{6})$/i.exec(color.trim());
        if (!hex) throw new Error('The theme needs a color as #rrggbb, not "' + color + '".');
        var v = parseInt(hex[1], 16);
        return [v >> 16, (v >> 8) & 255, v & 255];
    }

    function rgba(rgb, alpha) { return { r: rgb[0], g: rgb[1], b: rgb[2], a: alpha, css: 'rgba(' + rgb[0] + ',' + rgb[1] + ',' + rgb[2] + ',' + alpha + ')' }; }
    function mix(a, b, t) { return [0, 1, 2].map(function (i) { return Math.round(a[i] + (b[i] - a[i]) * t); }); }

    /** readToken(name) returns the value of a CSS custom property. */
    function create(readToken) {
        function token(name) { return parse(readToken(name)); }
        var background = token('--bg-primary'), card = token('--bg-secondary'), raised = token('--bg-active');
        var border = token('--border-light'), text = token('--text-primary'), quiet = token('--text-secondary');
        // none, added, modified, deleted, touched but unchanged, transient
        var changes = [quiet, token('--success'), token('--warning'), token('--error'), quiet, token('--text-muted')];
        var glyphs = [0, 1, 2, 3, 4, 5];
        var nodes = [];
        function add(fill, stroke, width, glyph, hatch) { nodes.push({ fill: fill, stroke: stroke, strokeWidth: width, glyph: glyph, hatch: hatch }); }
        changes.forEach(function (c, i) { add(rgba(raised, 1), rgba(i ? c : border, 1), 2, 0, false); });                       // repository
        changes.forEach(function (c, i) { add(rgba(i ? mix(card, c, 0.25) : card, 1), rgba(i ? c : border, 0.9), 1.25, 0, false); }); // folder
        changes.forEach(function (c, i) { add(rgba(i === 3 ? mix(background, c, 0.35) : c, 1), rgba(c, 1), 1, glyphs[i], i === 3); }); // file
        changes.forEach(function (c) { add(rgba(mix(background, c, 0.55), 1), rgba(c, 0.8), 1, 0, false); });                     // aggregate
        changes.forEach(function (c, i) { add(rgba(card, i ? 0.95 : 0.6), rgba(i ? token('--accent-blue-hover') : border, i ? 0.8 : 0.35), 1, 0, false); }); // cluster area
        return {
            background: rgba(background, 1),
            fontFamily: '"Segoe UI", system-ui, sans-serif',
            nodes: nodes,
            heatColors: nodes.map(function (_, i) { return rgba(changes[i % changes.length], 1); }),
            heatAlpha: [0, 0.1, 0.18, 0.28, 0.4], heatRadius: 1.55,
            glyphColor: rgba(background, 1),
            edges: [{ color: rgba(border, 1), width: 1.2 }, { color: rgba(border, 1), width: 0.8 }, { color: rgba(token('--info'), 1), width: 1.3, arrow: 7 }],
            rings: [{ color: rgba(token('--warning'), 1), width: 2 }],
            pulses: changes.concat([token('--info'), text]) // as in the App: renamed, saved
                .map(function (c) { return { color: rgba(c, 1), width: 2 }; }),
            labels: [{ color: rgba(text, 1), size: 13, weight: 600 }, { color: rgba(quiet, 1), size: 11, weight: 400 }, { color: rgba(token('--info'), 1), size: 13, weight: 600 }],
            labelPlate: rgba(background, 0.72)
        };
    }

    activity.theme = { create: create };
})();
