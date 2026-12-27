// Loaded first: every animation frame callback of the page goes through here, also those that a library asks for by itself.
(function () {
    'use strict';
    var native = window.requestAnimationFrame.bind(window);
    var probe = window.benchProbe = { callbacks: 0, script: 0, timestamp: 0, longTasks: [], events: [], onFrame: null, resized: 0, hidden: 0, contextsLost: 0 };
    window.addEventListener('resize', function () { probe.resized++; });
    document.addEventListener('visibilitychange', function () { if (document.visibilityState !== 'visible') probe.hidden++; });
    /** Counts lost graphics contexts for the whole page, whatever is mounted later. Returns what ends the watch. */
    probe.watchContext = function (canvas, gl) {
        var lost = false;
        function onLost() { lost = true; probe.contextsLost++; }
        canvas.addEventListener('webglcontextlost', onLost);
        return function () {
            if (gl.isContextLost() && !lost) probe.contextsLost++; // its event has not come yet
            canvas.removeEventListener('webglcontextlost', onLost);
        };
    };
    /** What the context of the map says about itself, not what was asked for. */
    probe.contextOf = function (gl) {
        var names = gl.getExtension('WEBGL_debug_renderer_info');
        return { version: gl.getParameter(gl.VERSION), gpu: gl.getParameter(names ? names.UNMASKED_RENDERER_WEBGL : gl.RENDERER) };
    };
    window.requestAnimationFrame = function (callback) {
        return native(function (timestamp) {
            if (timestamp !== probe.timestamp) {
                if (probe.onFrame) probe.onFrame(probe.timestamp, timestamp, probe.script);
                probe.timestamp = timestamp; probe.script = 0;
            }
            probe.callbacks++;
            var start = performance.now();
            try { callback(timestamp); } finally { probe.script += performance.now() - start; }
        });
    };
    new PerformanceObserver(function (list) {
        list.getEntries().forEach(function (e) { probe.longTasks.push([e.startTime, e.duration]); });
    }).observe({ type: 'longtask', buffered: true });
    new PerformanceObserver(function (list) {
        list.getEntries().forEach(function (e) { probe.events.push({ name: e.name, start: e.startTime, duration: e.duration, handled: e.processingEnd - e.startTime }); });
    }).observe({ type: 'event', durationThreshold: 16, buffered: true });
})();
