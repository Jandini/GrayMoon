// Canvas 2D adapter. Every mark is its own small path. Measured in Edge with a GPU: many marks in one path cost about ten times more in the GPU
// process, and copies from a sprite atlas cost several times more script than a circle with a fill.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};
    activity.renderers = activity.renderers || {};

    var GLYPH_FROM = 6; // node radius in device pixels from which the sign of the change is drawn

    activity.renderers.canvas = function () {
        var canvas, context, theme, width = 0, height = 0, dpr = 1, heats = null, fonts = [], textWidths = new Map();
        var renderer = { name: 'canvas', painted: 0, info: {} };

        renderer.init = function (container, useTheme) {
            theme = useTheme;
            heats = theme.heatColors.map(function (color) { return theme.heatAlpha.map(function (alpha) { return rgbaCss(color, alpha); }); });
            canvas = document.createElement('canvas');
            canvas.style.cssText = 'display:block;position:absolute;inset:0';
            container.appendChild(canvas);
            context = canvas.getContext('2d', { alpha: false });
            if (!context) throw new Error('Canvas 2D is not available.');
        };

        renderer.resize = function (w, h, ratio) {
            width = w; height = h;
            canvas.width = Math.round(w * ratio); canvas.height = Math.round(h * ratio);
            canvas.style.width = w + 'px'; canvas.style.height = h + 'px';
            dpr = ratio;
            fonts = theme.labels.map(function (l) { return l.weight + ' ' + l.size * ratio + 'px ' + theme.fontFamily; });
            textWidths.clear();
        };

        renderer.draw = function (list, transform, serial) {
            var c = context, k = transform.k * dpr, tx = transform.x * dpr, ty = transform.y * dpr;
            c.setTransform(1, 0, 0, 1, 0, 0);
            c.globalAlpha = 1;
            c.fillStyle = theme.background.css;
            c.fillRect(0, 0, canvas.width, canvas.height);
            paintNodes(list.nodes, 0, list.nodes.under, k, tx, ty);
            paintLines(list.edges, k, tx, ty);
            paintLines(list.curves, k, tx, ty);
            paintArrows(list.curves, k, tx, ty);
            paintNodes(list.nodes, list.nodes.under, list.nodes.count, k, tx, ty);
            paintRings(list.rings, theme.rings, k, tx, ty);
            paintRings(list.pulses, theme.pulses, k, tx, ty);
            paintLabels(list.labels, k, tx, ty);
            c.globalAlpha = 1;
            renderer.painted = serial;
        };

        renderer.dispose = function () {
            if (canvas) { canvas.width = canvas.height = 0; canvas.remove(); }
            canvas = context = heats = theme = null;
            textWidths.clear();
        };

        function paintNodes(nodes, from, to, k, tx, ty) {
            var c = context, alpha = -1, w = canvas.width, h = canvas.height;
            for (var i = from; i < to; i++) {
                var r = nodes.r[i] * k, x = nodes.x[i] * k + tx, y = nodes.y[i] * k + ty, reach = r * theme.heatRadius + 2;
                if (x + reach < 0 || y + reach < 0 || x - reach > w || y - reach > h) continue;
                if (nodes.alpha[i] !== alpha) { alpha = nodes.alpha[i]; c.globalAlpha = alpha; }
                paintNode(nodes.style[i], nodes.heat[i], x, y, r);
            }
        }

        /** The same picture as the fragment shader of the WebGL adapter. */
        function paintNode(styleIndex, heat, x, y, r) {
            var c = context, style = theme.nodes[styleIndex], line = Math.min(style.strokeWidth * dpr, r * 0.5);
            if (heat > 0) { c.fillStyle = heats[styleIndex][heat]; c.beginPath(); c.arc(x, y, r * theme.heatRadius, 0, Math.PI * 2); c.fill(); }
            c.fillStyle = style.fill.css;
            c.beginPath(); c.arc(x, y, r - line / 2, 0, Math.PI * 2); c.fill();
            if (style.hatch && r >= GLYPH_FROM * 0.75) paintHatch(style, x, y, r);
            c.strokeStyle = style.stroke.css; c.lineWidth = line;
            c.beginPath(); c.arc(x, y, r - line / 2, 0, Math.PI * 2); c.stroke();
            if (!style.glyph || r < GLYPH_FROM) return;
            c.strokeStyle = style.hatch ? style.stroke.css : theme.glyphColor.css; c.lineWidth = r * 0.24;
            GLYPHS[style.glyph].forEach(function (l) { c.beginPath(); c.moveTo(x + l[0] * r, y + l[1] * r); c.lineTo(x + l[2] * r, y + l[3] * r); c.stroke(); });
        }

        function paintHatch(style, x, y, r) {
            var c = context;
            c.strokeStyle = style.stroke.css; c.lineWidth = r * 0.14;
            for (var o = -2; o <= 2; o++) { // lines at 45 degrees, cut to the circle by hand: a clip for every node is expensive
                var d = o * r * 0.396, half = Math.sqrt(r * r - d * d), mx = d * 0.70711, my = d * 0.70711;
                c.beginPath(); c.moveTo(x + mx - half * 0.70711, y + my + half * 0.70711); c.lineTo(x + mx + half * 0.70711, y + my - half * 0.70711); c.stroke();
            }
        }

        function paintLines(s, k, tx, ty) {
            var c = context, alpha = -1, style = -1, w = canvas.width, h = canvas.height;
            for (var i = 0; i < s.count; i++) {
                var x1 = s.x1[i] * k + tx, y1 = s.y1[i] * k + ty, x2 = s.x2[i] * k + tx, y2 = s.y2[i] * k + ty;
                var mx = s.cx ? s.cx[i] * k + tx : x1, my = s.cx ? s.cy[i] * k + ty : y1;
                if (Math.max(x1, x2, mx) < 0 || Math.max(y1, y2, my) < 0 || Math.min(x1, x2, mx) > w || Math.min(y1, y2, my) > h) continue;
                if (s.alpha[i] !== alpha) { alpha = s.alpha[i]; c.globalAlpha = alpha; }
                if (s.style[i] !== style) { style = s.style[i]; c.strokeStyle = theme.edges[style].color.css; c.lineWidth = theme.edges[style].width * dpr; }
                c.beginPath(); c.moveTo(x1, y1);
                if (s.cx) c.quadraticCurveTo(mx, my, x2, y2); else c.lineTo(x2, y2);
                c.stroke();
            }
        }

        function paintArrows(curves, k, tx, ty) {
            var c = context;
            for (var i = 0; i < curves.count; i++) {
                var style = theme.edges[curves.style[i]], size = style.arrow * dpr;
                var head = arrowHead(curves, i, k, tx, ty, curves.style[i] === 2 ? 0 : 14 * k); // the line of a dependency ends at the tip
                if (head.x < -size || head.y < -size || head.x > canvas.width + size || head.y > canvas.height + size) continue;
                c.globalAlpha = curves.alpha[i];
                c.fillStyle = style.color.css;
                c.beginPath();
                c.moveTo(head.x, head.y);
                c.lineTo(head.x - head.dx * size - head.dy * size * 0.45, head.y - head.dy * size + head.dx * size * 0.45);
                c.lineTo(head.x - head.dx * size + head.dy * size * 0.45, head.y - head.dy * size - head.dx * size * 0.45);
                c.fill();
            }
        }

        function paintRings(rings, styles, k, tx, ty) {
            var c = context;
            for (var i = 0; i < rings.count; i++) {
                var style = styles[rings.style[i]], r = rings.r[i] * k, x = rings.x[i] * k + tx, y = rings.y[i] * k + ty;
                if (x + r < 0 || y + r < 0 || x - r > canvas.width || y - r > canvas.height) continue;
                c.globalAlpha = rings.alpha[i];
                c.strokeStyle = style.color.css;
                c.lineWidth = style.width * dpr;
                c.beginPath();
                c.arc(x, y, r, 0, Math.PI * 2);
                c.stroke();
            }
        }

        function paintLabels(labels, k, tx, ty) {
            var c = context, i;
            c.globalAlpha = 1;
            c.textAlign = 'center';
            c.textBaseline = 'top';
            for (var style = 0; style < theme.labels.length; style++) {
                c.font = fonts[style];
                for (var pass = 0; pass < 2; pass++) {
                    c.fillStyle = pass === 0 ? theme.labelPlate.css : theme.labels[style].color.css;
                    for (i = 0; i < labels.count; i++) {
                        if (labels.style[i] !== style) continue;
                        var w = textWidth(labels.text[i], style) + 6 * dpr, align = labels.align ? labels.align[i] : 0;
                        var x = Math.round(labels.x[i] * k + tx + align * (w / 2 + 2 * dpr)), y = Math.round(labels.y[i] * k + ty + labels.offset[i] * dpr);
                        if (pass === 1) { c.fillText(labels.text[i], x, y); continue; }
                        c.fillRect(x - w / 2, y - dpr, w, (theme.labels[style].size + 4) * dpr);
                    }
                }
            }
        }

        function textWidth(text, style) {
            var key = style + text, known = textWidths.get(key);
            if (known === undefined) {
                if (textWidths.size > 5000) textWidths.clear();
                known = context.measureText(text).width;
                textWidths.set(key, known);
            }
            return known;
        }

        return renderer;
    };

    function arrowHead(curves, i, k, tx, ty, back) {
        var dx = curves.x2[i] - curves.cx[i], dy = curves.y2[i] - curves.cy[i], length = Math.hypot(dx, dy) || 1;
        dx /= length; dy /= length;
        return { x: curves.x2[i] * k + tx - dx * back, y: curves.y2[i] * k + ty - dy * back, dx: dx, dy: dy };
    }

    function rgbaCss(color, alpha) { return 'rgba(' + color.r + ',' + color.g + ',' + color.b + ',' + alpha + ')'; }

    /** The letters A, M and D of the Changes tree, touched but unchanged =, transient x. Lines in units of the radius. */
    var GLYPHS = [
        [],
        [[-0.4, 0.48, 0, -0.48], [0, -0.48, 0.4, 0.48], [-0.25, 0.15, 0.25, 0.15]],
        [[-0.45, 0.45, -0.45, -0.45], [-0.45, -0.45, 0, 0.15], [0, 0.15, 0.45, -0.45], [0.45, -0.45, 0.45, 0.45]],
        [[-0.32, -0.45, -0.32, 0.45], [-0.32, 0.45, -0.05, 0.45], [-0.05, 0.45, 0.32, 0.15], [0.32, 0.15, 0.32, -0.15], [0.32, -0.15, -0.05, -0.45], [-0.05, -0.45, -0.32, -0.45]],
        [[-0.45, -0.2, 0.45, -0.2], [-0.45, 0.2, 0.45, 0.2]],
        [[-0.35, -0.35, 0.35, 0.35], [-0.35, 0.35, 0.35, -0.35]]
    ];
})();
