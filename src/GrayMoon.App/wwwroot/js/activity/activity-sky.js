// Branch Activity: where the stars behind the map are and how bright they are. It has no page, no clock and no timer of its own: activity-host.js gives the
// time and the camera of each frame, and activity-renderer.js draws what the sky says.
//
//   create()                                                a new sky, at the rest level
//   step(sky, transform, width, height, now, isStill, spaceWidth, spaceHeight)
//                                                           one frame. `transform` is that of the map, `width` and `height` are the map area in CSS pixels, and the last two the whole
//                                                           space with stars, when it is larger than that. True while the brightness is still on its way: then it wants to be called
//                                                           again in the next frame
//   rest(sky)                                               the rest level at once. The next step moves nothing, and every star stays where it is
//
// A sky is { x, y, fly, glow, tile }, and what it remembers of the last frame. `x` and `y`: how far the stars were moved to a side, in tiles, 0 to 1. `fly`: how far
// they came nearer, 0 to 1 for the whole depth. `glow`: the brightness, 1 is the full level. `tile`: the side of the square in which the stars repeat, in CSS pixels.
//
// The stars go with the camera only, never with the marks: a drag of a repository, a ring or the playback with a still camera moves none of them.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const REST = 0.6, NEARLY = 0.01; // the brightness at rest, and how near to it counts as there
    const TILE = 1.05; // of the longer side of the space
    const FAR_SHARE = 0.104; // so much of the way of the map the farthest star goes. The shader makes it more for the nearer ones
    const DEPTH_SHARE = 0.2; // so much of the depth the stars go for one doubling of the zoom
    const HOLD_MS = 200, UP_MS = 160, DOWN_MS = 250; // full level after the last movement; how fast the brightness goes up and down
    const MOST_MS = 100; // of one step: after a long rest the brightness does not jump
    const LEAST_WAY = 1e-7, LEAST_ZOOM = 1e-5; // less is no movement but the error of the numbers

    function create() {
        return { x: 0, y: 0, fly: 0, glow: REST, tile: 0, seenX: 0, seenY: 0, seenK: 0, seenWidth: 0, seenHeight: 0, at: null, movedAt: -Infinity };
    }

    function rest(sky) {
        sky.glow = REST;
        sky.seenK = 0; // no camera has this zoom: nothing was seen
        sky.at = null;
        sky.movedAt = -Infinity;
    }

    /** The part after the whole tiles, also for a way to the other side. */
    function wrap(v) { return v - Math.floor(v); }

    function step(sky, transform, width, height, now, isStill, spaceWidth, spaceHeight) {
        sky.tile = Math.max(spaceWidth || width, spaceHeight || height) * TILE;
        if (isStill) { rest(sky); return false; }

        const k = transform.k, x = (width / 2 - transform.x) / k, y = (height / 2 - transform.y) / k; // the middle of the map area in the world
        const passed = sky.at === null ? 0 : Math.min(MOST_MS, now - sky.at);
        if (sky.seenK > 0 && sky.seenWidth === width && sky.seenHeight === height) {
            const scale = Math.sqrt(k * sky.seenK) * FAR_SHARE / sky.tile, dx = (x - sky.seenX) * scale, dy = (y - sky.seenY) * scale, zoom = Math.log2(k / sky.seenK);
            if (Math.abs(dx) + Math.abs(dy) > LEAST_WAY || Math.abs(zoom) > LEAST_ZOOM) sky.movedAt = now;
            // The shader adds the place to that of each star and shows the vertical axis downwards, as the map does. A map that goes to the right has a middle further left: the stars go left.
            sky.x = wrap(sky.x + dx);
            sky.y = wrap(sky.y + dy);
            sky.fly = wrap(sky.fly + zoom * DEPTH_SHARE);
        }
        sky.seenX = x; sky.seenY = y; sky.seenK = k; sky.seenWidth = width; sky.seenHeight = height;
        sky.at = now;

        const aim = now - sky.movedAt < HOLD_MS ? 1 : REST;
        sky.glow += (aim - sky.glow) * (1 - Math.exp(-passed / (aim === 1 ? UP_MS : DOWN_MS)));
        if (aim === 1 || sky.glow > REST + NEARLY) return true;
        sky.glow = REST;
        return false;
    }

    activity.sky = { create: create, step: step, rest: rest };
})();
