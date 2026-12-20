const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const dir = path.join(__dirname, '../src/GrayMoon.App/wwwroot/js');
const cytoscape = require(path.join(dir, 'cytoscape.min.js'));
const sandbox = {window: {}, console};
vm.runInNewContext(fs.readFileSync(path.join(dir, 'cytoscape-graph.js'), 'utf8'), sandbox);
vm.runInNewContext(fs.readFileSync(path.join(dir, 'dependency-levels.js'), 'utf8'), sandbox);

test('relations tell direct from indirect and end in a cycle', () => {
    // 1 uses 2, 2 uses 3, 3 uses 4; 4 uses 2 closes a cycle. 5 stands alone.
    const relations = sandbox.dependencyRelations([[1, 2], [2, 3], [3, 4], [4, 2]], 2);
    assert.deepEqual(Object.fromEntries(relations), {
        1: 'used-by', 2: 'selected', 3: 'uses', 4: 'used-by'
    });
    assert.equal(relations.has(5), false);
});

test('two repositories that use each other are both, and indirect ones stay apart', () => {
    const relations = sandbox.dependencyRelations([[1, 2], [2, 1], [2, 3], [4, 1], [5, 4]], 1);
    assert.deepEqual(Object.fromEntries(relations), {
        1: 'selected', 2: 'both', 3: 'uses-indirect', 4: 'used-by', 5: 'used-by-indirect'
    });
});

/** The Graph view's highlighting on a headless graph: a uses b, b uses c, d stands alone. */
function explorer() {
    const cy = cytoscape({headless: true, styleEnabled: true, elements: [
        ...['a','b','c','d'].map(id => ({data:{id}})),
        ...[['a','b'],['b','c']].map(([source,target],i) => ({data:{id:'e'+i,source,target}}))
    ]});
    const reports = [];
    const dotNetRef = { invokeMethodAsync: (name, id) => { reports.push([name, id]); return Promise.resolve(); } };
    return { cy, reports, state: sandbox.createDependencyExplorer(cy, {}, dotNetRef) };
}
const withClass = (cy, name) => Array.from(cy.elements('.' + name).map(e => e.id())).sort();

test('a selection keeps all it reaches, colors only direct edges and mutes the rest', () => {
    const { cy, state } = explorer();
    try {
        state.setState('a', null);
        assert.deepEqual(withClass(cy, 'deps-muted'), ['d']);
        assert.deepEqual(withClass(cy, 'deps-outgoing'), ['e0']);
        assert.deepEqual(withClass(cy, 'deps-selected'), ['a']);
        state.setState(null, null);
        assert.deepEqual(withClass(cy, 'deps-muted'), []);
    } finally { cy.destroy(); }
});

test('a search highlights its matches and removes nothing', () => {
    const { cy, state } = explorer();
    try {
        state.setState('a', ['c']);
        assert.deepEqual(withClass(cy, 'deps-muted'), ['b', 'd', 'e0', 'e1']);
        assert.equal(cy.nodes().length, 4);
    } finally { cy.destroy(); }
});

test('clicks are reported to the page, which owns the selection', () => {
    const { cy, reports, state } = explorer();
    try {
        cy.getElementById('b').emit('tap');
        state.setState('b', null);
        cy.emit('tap');
        assert.deepEqual(reports, [['OnGraphNodeSelected', 'b'], ['OnGraphNodeSelected', null]]);
    } finally { cy.destroy(); }
});

test('graph canvas resolves GrayMoon theme tokens instead of an independent palette', () => {
    const tokens = {
        '--bg-primary': '#111111', '--bg-card': '#222222', '--text-primary': '#eeeeee',
        '--border-color': '#444444', '--text-secondary': '#888888',
        '--warning': '#ffcc00', '--info': '#44aaff'
    };
    const container = {};
    sandbox.getComputedStyle = element => {
        assert.equal(element, container);
        return { getPropertyValue: name => tokens[name] || '' };
    };
    const theme = sandbox.dependencyGraphTheme(container);
    assert.equal(theme.background, tokens['--bg-primary']);
    assert.equal(theme.card, tokens['--bg-card']);
    assert.equal(theme.muted, tokens['--text-secondary']);
    assert.equal(theme.incoming, tokens['--warning']);
    assert.equal(theme.outgoing, tokens['--info']);
});

const measure = sandbox.dependencyTextMeasure();
const longNames = ['GrayMoon.App.Services.Versions', 'GrayMoon.Desktop.Tests', 'IWorkspaceUpdateAndPushOperations',
    'Search_respects_directory_boundaries_and_symbol_identity', 'averyveryverylongnamewithoutanyplacetobreakit',
    'Company.Product.Platform.Infrastructure.Messaging.RabbitMq.Abstractions.IntegrationTests'];

test('every line of a long name fits inside its box, whatever the shape', () => {
    for (const name of longNames) {
        for (const [type, max] of [['library', 128], ['test', 90]]) {
            const box = sandbox.dependencyNodeBox(name, type, measure);
            const lines = box.label.split('\n');
            assert.ok(lines.length <= 3, name);
            for (const line of lines) assert.ok(measure(line) <= max, type + ': ' + line);
            const textHeight = lines.length * 11 * 1.15;
            assert.ok(textHeight <= box.height + 12, name);
            if (type === 'test') {
                // Width of the diamond at the top edge of the text.
                const widest = Math.max(...lines.map(measure));
                assert.ok(142 * (1 - textHeight / (box.height + 12)) >= widest - 0.01, name);
            }
        }
    }
});

test('names break at separators and words, and a cut name ends with an ellipsis', () => {
    const wrap = (text, width, lines) => Array.from(sandbox.wrapDependencyLabel(text, width, lines, measure));
    assert.deepEqual(wrap('GrayMoon.Desktop.Tests', 128, 3), ['GrayMoon.Desktop.', 'Tests']);
    assert.deepEqual(wrap('WorkspaceRepositoryWriter', 128, 3), ['Workspace', 'RepositoryWriter']);
    assert.equal(wrap('GrayMoon.App', 128, 3).join(''), 'GrayMoon.App');
    assert.equal(wrap('Desktop Tests', 60, 3).join('|'), 'Desktop|Tests');
    assert.ok(wrap(longNames[5], 90, 3).at(-1).endsWith('...'));
});

test('the node height comes from the box, so the drawn node holds its label', () => {
    const source = fs.readFileSync(path.join(dir, 'cytoscape-graph.js'), 'utf8');
    assert.match(source, /'height': 'data\(boxHeight\)'/);
});
