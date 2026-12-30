// Branch Activity: when a part that lies over the map is visible, for example the buttons of the map. It has no page, no clock and no timer of its own:
// whoever makes a fader gives them, and writes for the page what the fader says.
//
// A fader is for one part. A new one is faded and has written nothing.
//   reveal             visible now; the show time starts now
//   hold(kind, id)     visible now, and it stays so while a hold is there. The same kind and id twice is one hold; the id can be left out
//   release(kind, id)  ends one hold, or without an id each hold of the kind. The show time starts when the last one ends. One that is not there changes nothing
//   conceal            faded now, whatever holds it: all holds end
//   isShown
//
// There is at most one timer, and none during a hold and after the fade. A reveal does not start another one: the cursor sends many events, so the timer that
// runs goes on to its end, and then once more for what remains.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    /**
     * `options`: { showMs, clock, later, cancel, write }. `clock()` is the time in milliseconds, `later(act, ms)` returns the timer that `cancel(timer)` ends, and
     * `write(isShown)` is called for each change and for nothing else. It must not call the fader.
     */
    function create(options) {
        const holds = new Map(); // the ids of each kind that is there
        let isShown = false, due = 0, timer = null;

        function show(now) {
            if (now === isShown) return;
            isShown = now;
            options.write(now);
        }

        function start(ms) { timer = options.later(onTimer, ms); }

        function stop() {
            if (timer === null) return;
            options.cancel(timer);
            timer = null;
        }

        function onTimer() {
            timer = null;
            const rest = due - options.clock();
            if (rest > 0) start(rest); else show(false);
        }

        function startShowTime() {
            due = options.clock() + options.showMs;
            if (holds.size === 0 && timer === null) start(options.showMs);
        }

        function reveal() {
            show(true);
            startShowTime();
        }

        function hold(kind, id) {
            if (!holds.has(kind)) holds.set(kind, new Set());
            holds.get(kind).add(id);
            stop();
            show(true);
        }

        function release(kind, id) {
            const ids = holds.get(kind);
            if (!ids || (id !== undefined && !ids.delete(id))) return;
            if (id === undefined || ids.size === 0) holds.delete(kind);
            if (holds.size === 0) startShowTime();
        }

        function conceal() {
            holds.clear();
            stop();
            show(false);
        }

        return { reveal: reveal, hold: hold, release: release, conceal: conceal, isShown: function () { return isShown; } };
    }

    activity.fade = { create: create };
})();
