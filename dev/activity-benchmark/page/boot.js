// Loads only the scripts of the candidate in the address, before the page's load event.
(function () {
    'use strict';
    var name = new URLSearchParams(location.search).get('renderer');
    if (['cytoscape', 'canvas', 'webgl'].indexOf(name) < 0) throw new Error('Unknown renderer: ' + name);
    if (name === 'cytoscape') document.write('<script src="/app/js/cytoscape.min.js"><\/script>');
    // The candidate that ships is measured as it ships: from wwwroot, with its own theme.
    document.write('<script src="' + (name === 'webgl' ? '/app/js/activity/activity-renderer.js' : '/adapters/activity-renderer-' + name + '.js') + '"><\/script>');
})();
