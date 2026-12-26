// Stand-in for activity-camera.js: framing and zoom-out / pan / zoom-in travel. Time is an argument. Shared by all candidates.
(function () {
    'use strict';
    var activity = window.grayMoonActivity = window.grayMoonActivity || {};

    /** A view is the world point in the middle and the scale; a transform is what the adapters take: screen = world * k + (x, y). */
    function transformOf(view, width, height) { return { k: view.k, x: width / 2 - view.cx * view.k, y: height / 2 - view.cy * view.k }; }

    function frame(bounds, width, height, padding, minimum, maximum) {
        var k = Math.min((width - 2 * padding) / Math.max(1, bounds.right - bounds.left), (height - 2 * padding) / Math.max(1, bounds.bottom - bounds.top));
        return { cx: (bounds.left + bounds.right) / 2, cy: (bounds.top + bounds.bottom) / 2, k: Math.max(minimum, Math.min(maximum, k)) };
    }

    function ease(t) { return t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2; }

    /** t from 0 to 1. Far targets zoom out on the way so that both ends are in view half way. */
    function travel(from, to, t, width, height) {
        var s = ease(Math.max(0, Math.min(1, t)));
        var reach = Math.min(width / (Math.abs(to.cx - from.cx) * 1.3 + 1), height / (Math.abs(to.cy - from.cy) * 1.3 + 1));
        var dip = Math.max(0, Math.log(Math.sqrt(from.k * to.k) / reach));
        return {
            cx: from.cx + (to.cx - from.cx) * s, cy: from.cy + (to.cy - from.cy) * s,
            k: Math.exp(Math.log(from.k) + (Math.log(to.k) - Math.log(from.k)) * s - dip * Math.sin(Math.PI * s))
        };
    }

    activity.camera = { transformOf: transformOf, frame: frame, travel: travel, ease: ease };
})();
