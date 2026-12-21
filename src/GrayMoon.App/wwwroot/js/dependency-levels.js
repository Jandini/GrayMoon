/**
 * Levels view of the Dependencies page: marks how every repository relates to the one under the pointer (or the
 * selected one) and draws the lines to its direct neighbours. Blazor renders the tiles; this script only sets their
 * data-relation attribute and fills the svg behind them.
 */

/**
 * How each repository relates to the root. Edges are [dependent, dependency].
 * Returns Map id -> 'selected' | 'uses' | 'used-by' | 'both' | 'uses-indirect' | 'used-by-indirect'.
 * A direct relation wins over an indirect one. Ids that are not in the map are unrelated.
 */
function dependencyRelations(edges, rootId) {
    function walk(from, to) {
        var next = new Map();
        edges.forEach(function (edge) {
            if (!next.has(edge[from])) next.set(edge[from], []);
            next.get(edge[from]).push(edge[to]);
        });
        var depth = new Map([[rootId, 0]]), queue = [rootId];
        for (var i = 0; i < queue.length; i++) {
            (next.get(queue[i]) || []).forEach(function (id) {
                if (depth.has(id)) return;
                depth.set(id, depth.get(queue[i]) + 1);
                queue.push(id);
            });
        }
        depth.delete(rootId);
        return depth;
    }
    var relations = new Map();
    walk(0, 1).forEach(function (depth, id) { relations.set(id, depth === 1 ? 'uses' : 'uses-indirect'); });
    walk(1, 0).forEach(function (depth, id) {
        var other = relations.get(id);
        if (depth === 1) relations.set(id, other === 'uses' ? 'both' : 'used-by');
        else if (!other) relations.set(id, 'used-by-indirect');
    });
    relations.set(rootId, 'selected');
    return relations;
}

(function () {
    var states = new WeakMap();
    var svgNamespace = 'http://www.w3.org/2000/svg';
    // The straight end of a line, in px: a little longer than the arrow head, so a shallow curve never shows beside it.
    var arrowRun = 12;

    function idOf(tile) { return Number(tile.dataset.repositoryId); }

    function svgElement(name, attributes) {
        var element = document.createElementNS(svgNamespace, name);
        Object.keys(attributes).forEach(function (key) { element.setAttribute(key, attributes[key]); });
        return element;
    }

    function arrow(id, color) {
        var marker = svgElement('marker', { id: id, viewBox: '0 0 8 8', refX: 7, refY: 4, markerWidth: 5, markerHeight: 5, orient: 'auto' });
        var head = svgElement('path', { d: 'M0 0L8 4L0 8z' });
        head.style.fill = color;
        marker.append(head);
        return marker;
    }

    function paint(state) {
        var root = state.hovered !== null ? state.hovered : state.selected;
        var tiles = new Map();
        state.container.querySelectorAll('[data-repository-id]').forEach(function (tile) { tiles.set(idOf(tile), tile); });
        var relations = root !== null && tiles.has(root) ? dependencyRelations(state.edges, root) : null;
        tiles.forEach(function (tile, id) {
            if (relations) tile.dataset.relation = relations.get(id) || 'muted';
            else delete tile.dataset.relation;
        });

        var svg = state.container.querySelector('svg');
        svg.replaceChildren();
        if (!relations) return;
        var definitions = svgElement('defs', {});
        definitions.append(arrow('deps-arrow-uses', 'var(--info)'), arrow('deps-arrow-used-by', 'var(--warning)'));
        svg.append(definitions);
        var origin = svg.getBoundingClientRect();
        state.edges.forEach(function (edge) {
            if (edge[0] !== root && edge[1] !== root) return;
            var dependent = tiles.get(edge[0]), dependency = tiles.get(edge[1]);
            if (!dependent || !dependency) return;
            var from = dependent.getBoundingClientRect(), to = dependency.getBoundingClientRect();
            // Leave and enter on the sides that face each other; a dependency above its dependent is part of a cycle.
            var down = to.top >= from.top;
            var x1 = from.left + from.width / 2 - origin.left, y1 = (down ? from.bottom : from.top) - origin.top;
            var x2 = to.left + to.width / 2 - origin.left, y2 = (down ? to.top : to.bottom) - origin.top;
            var direction = down ? 1 : -1;
            var curveEnd = y2 - arrowRun * direction;
            var bend = Math.max(18, Math.abs(curveEnd - y1) / 2) * direction;
            var uses = edge[0] === root;
            var line = svgElement('path', {
                d: ['M', x1, y1, 'C', x1, y1 + bend, x2, curveEnd - bend, x2, curveEnd, 'L', x2, y2].join(' '),
                fill: 'none',
                'stroke-width': 1.75,
                'marker-end': 'url(#' + (uses ? 'deps-arrow-uses' : 'deps-arrow-used-by') + ')'
            });
            line.style.stroke = uses ? 'var(--info)' : 'var(--warning)';
            svg.append(line);
        });
    }

    function attach(container) {
        var state = { container: container, edges: [], selected: null, hovered: null };
        state.over = function (event) {
            var tile = event.target.closest('[data-repository-id]');
            var id = tile ? idOf(tile) : null;
            if (id === state.hovered) return;
            state.hovered = id;
            paint(state);
        };
        state.leave = function () {
            if (state.hovered === null) return;
            state.hovered = null;
            paint(state);
        };
        container.addEventListener('mouseover', state.over);
        container.addEventListener('mouseleave', state.leave);
        // The inspector opening, a window resize and another set of tiles all move the tiles.
        state.observer = new ResizeObserver(function () { paint(state); });
        state.observer.observe(container.firstElementChild);
        states.set(container, state);
        return state;
    }

    window.grayMoonDependencyLevels = {
        /** edges: [dependent, dependency] pairs, or null to keep the last ones. selected: a repository id or null. */
        update: function (container, edges, selected) {
            if (!container || !container.isConnected) return;
            var state = states.get(container) || attach(container);
            if (edges) state.edges = edges;
            var moved = selected !== null && selected !== state.selected;
            state.selected = selected;
            paint(state);
            if (!moved) return;
            var tile = container.querySelector('[data-repository-id="' + selected + '"]');
            if (tile) tile.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        },
        detach: function (container) {
            var state = container && states.get(container);
            if (!state) return;
            state.observer.disconnect();
            container.removeEventListener('mouseover', state.over);
            container.removeEventListener('mouseleave', state.leave);
            states.delete(container);
        }
    };
})();
