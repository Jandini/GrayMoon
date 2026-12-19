const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const dir = path.join(__dirname, '../src/GrayMoon.App/wwwroot/js');
const cytoscape = require(path.join(dir, 'cytoscape.min.js'));
const sandbox = {window: {}, console};
vm.runInNewContext(fs.readFileSync(path.join(dir, 'cytoscape-graph.js'), 'utf8'), sandbox);
const shortestPath = sandbox.dependencyShortestPath;

function graph() {
    return cytoscape({headless: true, elements: [
        ...['a','b','c','d','e'].map(id => ({data:{id}})),
        ...[['a','b'],['b','c'],['a','d'],['d','b'],['c','a']].map(([source,target],i) => ({data:{id:'e'+i,source,target}}))
    ]});
}

test('shortest directed path handles a cycle and alternative routes', () => {
    const cy = graph();
    try {
        const result = shortestPath(cy, cy.getElementById('a'), cy.getElementById('c'));
        assert.equal(result.found, true);
        assert.equal(result.edges.length, 2);
        assert.deepEqual(Array.from(result.edges.map(e => e.id())).sort(), ['e0','e1']);
    } finally { cy.destroy(); }
});

test('unreachable and same-node destinations terminate correctly', () => {
    const cy = graph();
    try {
        const a = cy.getElementById('a'), e = cy.getElementById('e');
        assert.equal(shortestPath(cy, a, e).found, false);
        assert.equal(shortestPath(cy, e, a).found, false);
        assert.equal(shortestPath(cy, a, a).edges.length, 0);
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
