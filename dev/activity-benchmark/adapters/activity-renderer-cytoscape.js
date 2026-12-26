// Cytoscape adapter for the version GrayMoon ships. Cytoscape keeps its own graph and draws by itself, so this adapter
// - changes its graph only where a new DrawList version differs from the one before (add, update, remove),
// - moves the camera with cy.viewport, so that Cytoscape can reuse its own textures of the elements,
// - gives lines and text a size in world units for the nearest half zoom octave, because Cytoscape scales both with the zoom.
// Cytoscape paints in its own animation frame callback: draw() asks for the paint, 'painted' says when it was done.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};
    activity.renderers = activity.renderers || {};

    var GLYPH_FROM = 6;

    activity.renderers.cytoscape = function () {
        var cy = null, host = null, theme, version = -1, reference = 0, requested = 0;
        var nodes = new Map(), edges = new Map(), anchors = new Map(), rings = new Map(), pulses = [], images = [];
        var renderer = { name: 'cytoscape', painted: 0, info: {} };

        renderer.init = function (container, useTheme) {
            theme = useTheme;
            host = document.createElement('div');
            host.style.cssText = 'position:absolute;inset:0;background:' + theme.background.css;
            container.appendChild(host);
            images = [''].concat([1, 2, 3, 4, 5].map(function (glyph) { return glyphImage(theme, glyph); }));
        };

        renderer.resize = function (w, h, ratio) {
            host.style.width = w + 'px'; host.style.height = h + 'px';
            if (cy) { cy.resize(); return; }
            cy = window.cytoscape({
                container: host, elements: [], style: styles(theme), layout: { name: 'preset' }, pixelRatio: ratio,
                minZoom: 1e-4, maxZoom: 1e3, userZoomingEnabled: false, userPanningEnabled: false, boxSelectionEnabled: false, autoungrabify: true, autounselectify: true
            });
            cy.on('render', function () { renderer.painted = requested; });
        };

        renderer.draw = function (list, transform, serial) {
            cy.batch(function () {
                if (version !== list.version) { update(list); version = list.version; }
                updatePulses(list.pulses);
            });
            cy.viewport({ zoom: transform.k, pan: { x: transform.x, y: transform.y } });
            requested = serial;
            cy.forceRender(); // an unchanged view must be painted as well, as the other adapters do
        };

        renderer.dispose = function () {
            if (cy) cy.destroy();
            if (host) host.remove();
            [nodes, edges, anchors, rings].forEach(function (m) { m.clear(); });
            pulses = []; cy = host = theme = null;
        };

        function update(list) {
            var scale = Math.pow(2, Math.round(Math.log2(list.buildScale) * 2) / 2), rescale = scale !== reference;
            reference = scale;
            var labels = new Map(), add = [], after = [], remove = [], i, id;
            for (i = 0; i < list.labels.count; i++) labels.set(list.labels.id[i], i);

            var n = list.nodes, seen = new Set();
            for (i = 0; i < n.count; i++) {
                id = n.id[i];
                seen.add(id);
                var label = labels.get(id), look = n.style[i] * 5 + n.heat[i], text = label === undefined ? '' : list.labels.text[label], align = label === undefined || !list.labels.align ? 0 : list.labels.align[label];
                var glyph = theme.nodes[n.style[i]].glyph && n.r[i] * list.buildScale >= GLYPH_FROM ? 1 : 0;
                var known = nodes.get(id);
                if (known && (known.x !== n.x[i] || known.y !== n.y[i])) { // a folder has another place when it opens
                    known.element.position({ x: n.x[i], y: n.y[i] });
                    known.x = n.x[i]; known.y = n.y[i];
                }
                if (known && !rescale && known.look === look && known.text === text && known.align === align && known.r === n.r[i] && known.alpha === n.alpha[i] && known.glyph === glyph) continue;
                var data = nodeData(list, i, label, text, glyph, align);
                if (known) known.element.data(data);
                else {
                    data.id = 'n' + id;
                    known = { element: null, x: n.x[i], y: n.y[i] }; nodes.set(id, known); after.push(known);
                    add.push({ group: 'nodes', data: data, position: { x: n.x[i], y: n.y[i] }, classes: i < n.under ? 'under' : 'node' });
                }
                known.look = look; known.text = text; known.align = align; known.r = n.r[i]; known.alpha = n.alpha[i]; known.glyph = glyph;
            }

            // An edge needs both of its nodes. The far end of a line that leaves the view is not in the list, so it gets an invisible point.
            var wanted = new Set(), lines = [], usedEdges = new Set();
            function end(node, x, y) {
                if (seen.has(node)) return 'n' + node;
                wanted.add(node);
                if (!anchors.has(node)) {
                    var item = { element: null }; anchors.set(node, item); after.push(item);
                    add.push({ group: 'nodes', data: { id: 'a' + node }, position: { x: x, y: y }, classes: 'anchor' });
                }
                return 'a' + node;
            }
            function edge(source, i, curved) {
                var key = (curved ? 'c' : 'e') + source.id[i], from = end(source.from[i], source.x1[i], source.y1[i]), to = end(source.to[i], source.x2[i], source.y2[i]);
                var style = theme.edges[source.style[i]], known = edges.get(key);
                usedEdges.add(key);
                if (known && (known.from !== from || known.to !== to)) { remove.push(known.element); known = null; }
                if (known && !rescale && known.alpha === source.alpha[i]) return;
                var data = { w: style.width / reference, o: source.alpha[i], c: style.color.css };
                if (known) known.element.data(data);
                else {
                    known = { element: null, from: from, to: to }; edges.set(key, known);
                    data.id = key + (curved ? '' : from) + '>' + to; data.source = from; data.target = to;
                    if (curved) data.bend = Math.hypot(source.x2[i] - source.x1[i], source.y2[i] - source.y1[i]) * 0.18;
                    lines.push({ known: known, item: { group: 'edges', data: data, classes: curved ? 'curve' : 'line' } });
                }
                known.alpha = source.alpha[i];
            }
            for (i = 0; i < list.edges.count; i++) edge(list.edges, i, false);
            for (i = 0; i < list.curves.count; i++) edge(list.curves, i, true);
            edges.forEach(function (known, key) { if (!usedEdges.has(key)) { remove.push(known.element); edges.delete(key); } });

            var usedRings = new Set(), r = list.rings;
            for (i = 0; i < r.count; i++) {
                id = r.id[i]; usedRings.add(id);
                var ring = rings.get(id), ringData = { d: r.r[i] * 2, w: theme.rings[r.style[i]].width / reference, c: theme.rings[r.style[i]].color.css, o: r.alpha[i] };
                if (ring) { if (rescale || ring.r !== r.r[i]) ring.element.data(ringData); }
                else {
                    ring = { element: null }; rings.set(id, ring); after.push(ring);
                    ringData.id = 'r' + id;
                    add.push({ group: 'nodes', data: ringData, position: { x: r.x[i], y: r.y[i] }, classes: 'ring' });
                }
                ring.r = r.r[i];
            }

            var removeNodes = [];
            nodes.forEach(function (known, key) { if (!seen.has(key)) { removeNodes.push(known.element); nodes.delete(key); } });
            anchors.forEach(function (known, key) { if (!wanted.has(key)) { removeNodes.push(known.element); anchors.delete(key); } });
            rings.forEach(function (known, key) { if (!usedRings.has(key)) { removeNodes.push(known.element); rings.delete(key); } });
            if (remove.length) cy.remove(cy.collection(remove));
            if (removeNodes.length) cy.remove(cy.collection(removeNodes));
            if (add.length) cy.add(add).forEach(function (element, index) { after[index].element = element; });
            if (lines.length) cy.add(lines.map(function (l) { return l.item; })).forEach(function (element, index) { lines[index].known.element = element; });
        }

        function nodeData(list, i, label, text, glyph, align) {
            var n = list.nodes, style = theme.nodes[n.style[i]], look = label === undefined ? theme.labels[1] : theme.labels[list.labels.style[label]];
            return {
                d: n.r[i] * 2, bg: style.fill.css, bo: style.fill.a, bc: style.stroke.css, bt: style.stroke.a, bw: Math.min(style.strokeWidth / reference, n.r[i] * 0.5),
                hc: theme.heatColors[n.style[i]].css, ho: theme.heatAlpha[n.heat[i]], hw: n.heat[i] ? n.r[i] * (theme.heatRadius - 1) : 0, o: n.alpha[i],
                label: text, fs: look.size / reference, fw: look.weight, fc: look.color.css, pad: 3 / reference,
                // Beside its anchor the text begins 5 pixels right of it, or ends as much left of it; Cytoscape measures from the edge of the node.
                ha: ['left', 'center', 'right'][align + 1], mx: align === 0 ? 0 : list.labels.x[label] - n.x[i] + align * (5 / reference - n.r[i]),
                my: label === undefined ? 0 : (align === 0 ? 0 : list.labels.y[label] - n.y[i]) + list.labels.offset[label] / reference - n.r[i], img: glyph ? images[style.glyph] : ''
            };
        }

        function updatePulses(list) {
            while (pulses.length < list.count) pulses.push(cy.add({ group: 'nodes', data: { id: 'p' + pulses.length, d: 1, w: 1, c: '#fff', o: 0, off: 1 }, position: { x: 0, y: 0 }, classes: 'ring' }));
            for (var i = 0; i < pulses.length; i++) {
                if (i >= list.count) { if (!pulses[i].data('off')) pulses[i].data('off', 1); continue; }
                var style = theme.pulses[list.style[i]];
                pulses[i].position({ x: list.x[i], y: list.y[i] });
                pulses[i].data({ d: list.r[i] * 2, w: style.width / reference, c: style.color.css, o: list.alpha[i], off: 0 });
            }
        }

        return renderer;
    };

    function styles(theme) {
        return [
            { selector: 'node', style: { 'shape': 'ellipse', 'events': 'no', 'z-index-compare': 'manual', 'z-index': 3 } },
            { selector: '.anchor', style: { 'width': 0.01, 'height': 0.01, 'background-opacity': 0, 'z-index': 0 } },
            {
                selector: '.under, .node', style: {
                    'width': 'data(d)', 'height': 'data(d)', 'background-color': 'data(bg)', 'background-opacity': 'data(bo)', 'opacity': 'data(o)',
                    'border-width': 'data(bw)', 'border-color': 'data(bc)', 'border-opacity': 'data(bt)', 'outline-width': 'data(hw)', 'outline-color': 'data(hc)', 'outline-opacity': 'data(ho)'
                }
            },
            { selector: '.under', style: { 'z-index': 0 } },
            {
                selector: '.node[label != ""]', style: {
                    'label': 'data(label)', 'color': 'data(fc)', 'font-family': theme.fontFamily, 'font-size': 'data(fs)', 'font-weight': 'data(fw)', 'text-valign': 'bottom', 'text-halign': 'data(ha)', 'text-margin-x': 'data(mx)', 'text-margin-y': 'data(my)',
                    'text-background-color': theme.background.css, 'text-background-opacity': theme.labelPlate.a, 'text-background-padding': 'data(pad)'
                }
            },
            { selector: '.node[img != ""]', style: { 'background-image': 'data(img)', 'background-fit': 'cover', 'background-clip': 'node' } },
            {
                selector: '.ring', style: {
                    'width': 'data(d)', 'height': 'data(d)', 'background-opacity': 0, 'border-width': 'data(w)', 'border-color': 'data(c)', 'opacity': 'data(o)', 'z-index': 4
                }
            },
            { selector: '.ring[off = 1]', style: { 'display': 'none' } },
            { selector: 'edge', style: { 'events': 'no', 'z-index-compare': 'manual', 'z-index': 1, 'width': 'data(w)', 'line-color': 'data(c)', 'opacity': 'data(o)' } },
            { selector: '.line', style: { 'curve-style': 'haystack', 'haystack-radius': 0 } },
            {
                selector: '.curve', style: {
                    'curve-style': 'unbundled-bezier', 'control-point-distances': 'data(bend)', 'control-point-weights': 0.5, 'edge-distances': 'node-position',
                    'target-arrow-shape': 'triangle', 'target-arrow-color': 'data(c)', 'arrow-scale': 0.8
                }
            }
        ];
    }

    function glyphImage(theme, glyph) {
        var lines = { 1: 'M30 74L50 26M50 26L70 74M37.5 57.5L62.5 57.5', 2: 'M27.5 72.5L27.5 27.5M27.5 27.5L50 57.5M50 57.5L72.5 27.5M72.5 27.5L72.5 72.5', 3: 'M34 27.5L34 72.5M34 72.5L47.5 72.5M47.5 72.5L66 57.5M66 57.5L66 42.5M66 42.5L47.5 27.5M47.5 27.5L34 27.5', 4: 'M27 40H73M27 60H73', 5: 'M33 33L67 67M33 67L67 33' }[glyph];
        var deleted = glyph === 3, color = deleted ? theme.pulses[3].color.css : theme.glyphColor.css;
        var hatch = deleted ? '<path d="M-6 50L50 -6M-6 78L78 -6M-6 106L106 -6M22 106L106 22M50 106L106 50" stroke="' + color + '" stroke-width="7"/>' : '';
        return 'data:image/svg+xml;utf8,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="100" height="100" viewBox="0 0 100 100" fill="none">' + hatch + '<path d="' + lines + '" stroke="' + color + '" stroke-width="12"/></svg>');
    }
})();
