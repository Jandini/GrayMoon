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
