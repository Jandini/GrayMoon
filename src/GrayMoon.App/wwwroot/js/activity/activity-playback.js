// Branch Activity: which step is shown when. Pure: time is an argument, there is no timer, no DOM and no random number. It never changes the model.
//
// A position is a number of steps, as in activity-model.js: 0 is the start, `stepCount` is the end, and at position p the step p - 1 was applied last.
// The playback only takes a complete model: the layout needs all of it, so there is nothing to show before. Whoever loads the data shows the progress
// and a load that failed. The host calls `advance(playback, now)` once after `open`, `adopt` and every other command, and in every frame while
// `isRunning(playback)`. Its answer says what to do; without it the commands show nothing.
//
// After the newest commit there is one more stop: Now, where the map shows what is not committed. It has no position of its own. Two facts stand beside the
// position:
//   isNow    at Now, or on the way there: a first story, or new commits that are played. False at every commit where the person stopped, also at the newest one, and
//            in a replay
//   live     the choice of the person for Live. It counts at Now only, and a step away from Now does not change it
//
// States:
//   Idle     nothing to play: not opened yet, or no commits. A branch without commits is at Now
//   Playing  goes on by the schedule until the end, then Now. With isNow it is a first story, else a replay
//   Paused   stays where it is, whatever arrives. With isNow it is Now with Live off: new commits are there at once, and nothing moves
//   Live     at Now with Live on, or on the way there after new commits; the only state in which new commits are played
//
// A drag of the scrubber is not a state: until it ends, position, clock, state and status are what they were, and only `advance` answers with the
// previewed place. play, pause, next, previous, seek, stopAt, toNow, replay and goLive end the drag where it is and are then carried out. setSpeed and
// setReducedMotion do not end it. `adopt` returns null during a drag and keeps nothing: call it again after it. `open` forgets the drag.
//
// The schedule gives every step a time to start and a time to look at it, in milliseconds at 1x, the lowest speed:
//   look at it   840 + 340 * log2(1 + significance), at most 4400. A modified file counts 1; one that was added, deleted, renamed, copied or
//                changed its type counts 3, because it changes the structure.
//   flow         a step of the same group as the one before it gets 0.55 of that, so that related commits run as one movement
//   inactivity   10 minutes or more between two groups become 320 * log2(minutes / 5), at most 1800; less, or an unknown time, becomes nothing
//   pace         everything times 200 / stepCount, but not below 0.3 and not above 1: a long history runs faster
//   lead-in      1200 before the first step
// With reduced motion steps do not flow, and none is shorter than 1600 before the speed. Every step has its own start, also in a group and also when it
// is drawn as an aggregate.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const SPEEDS = [1, 2, 4, 8];
    const LEAD_IN = 1200, BASE = 840, PER_DOUBLING = 340, MOST_LOOK = 4400, FLOW = 0.55, STEP_BY_STEP_LEAST = 1600, STRUCTURAL = 3;
    const QUIET_SECONDS = 600, PER_QUIET_DOUBLING = 320, MOST_QUIET = 1800, FULL_PACE_STEPS = 200, LEAST_PACE = 0.3;
    const MAX_TICK = 250; // a frame that comes later than this, after a hidden tab for example, does not jump ahead
    const MOST_CATCH_UP = 60; // new steps that Live shows one by one; of more only the last ones
    const SHOT_MS = 1500, SHOT_STEPS = 64; // steps the camera takes together
    const TOGETHER_MS = 300; // steps that begin within so short a time stand out together: one by one nobody could see them
    const MOST_PARTS = 24, MOST_FOCUS = 64;
    const COLUMNS = 160, MOST_BORDERS = 48;

    // The schedule.

    /** `start` and `end` of every step. */
    function createSchedule(model, stepByStep) {
        const steps = model.stepCount, pace = Math.max(LEAST_PACE, Math.min(1, FULL_PACE_STEPS / Math.max(1, steps))), start = new Float64Array(steps), end = new Float64Array(steps);
        for (let s = 0; s < steps; s++) {
            const flows = s > 0 && model.stepGroup[s] === model.stepGroup[s - 1], known = s > 0 && model.stepTime[s] !== null && model.stepTime[s - 1] !== null;
            let look = Math.min(MOST_LOOK, BASE + PER_DOUBLING * Math.log2(1 + significance(model, s)));
            if (stepByStep) look = Math.max(STEP_BY_STEP_LEAST / pace, look); else if (flows) look *= FLOW;
            start[s] = (s === 0 ? LEAD_IN : end[s - 1]) + (flows || !known ? 0 : quiet(model.stepTime[s] - model.stepTime[s - 1])) * pace;
            end[s] = start[s] + look * pace;
        }
        return { pace: pace, start: start, end: end };
    }

    function significance(model, step) {
        let sum = 0;
        for (let e = model.stepFirstEvent[step], end = model.stepFirstEvent[step + 1]; e < end; e++) sum += model.eventKind[e] === activity.model.KIND.modified ? 1 : STRUCTURAL;
        return sum;
    }

    function quiet(seconds) { return seconds < QUIET_SECONDS ? 0 : Math.min(MOST_QUIET, PER_QUIET_DOUBLING * Math.log2(seconds / 300)); }

    // The state machine.

    /** `options`: { speed, reducedMotion }. */
    function create(options) {
        const p = {
            model: null, schedule: null, state: 'Idle', isNow: true, live: true, position: 0, clock: 0, speed: 1, reducedMotion: !!(options && options.reducedMotion),
            last: null, // time of the last frame; null: the next one only starts the clock
            rested: false, // the last step had its time, and nothing moves any more
            drag: null, // the previewed place, { position, isNow }, and what the camera showed before
            isFirstVisit: false, // opened for the first time, and there was nothing to play yet
            unseen: new Set(), // steps that arrived while the person looked at an earlier moment
            reported: null, reportedUnseen: 0, reportedNow: null, // what the last `advance` answered
            shot: 0, sight: null, // the position up to which the camera was told; what it was told last
            due: null, steady: false, flash: [], // for the next `advance`: a focus to go back to; no new focus at this position; steps to mark
            revision: 0, known: '',
            lots: null // for `stepsShown`: { schedule, speed, first }
        };
        if (options && options.speed) setSpeed(p, options.speed);
        return p;
    }

    function total(p) { return p.model ? p.model.stepCount : 0; }
    /** At the last stop, with nothing on the way there. A first story is there when its last commit had its time. */
    function isAtNow(p) { return p.isNow && p.state !== 'Playing' && p.position === total(p); }
    /** The same, and no drag points at another stop: only then the map shows what is not committed. */
    function arrived(p) { return p.model !== null && isAtNow(p) && (p.drag === null || p.drag.isNow); }
    function timeAt(p, position) { return position === 0 ? 0 : p.schedule.start[position - 1]; }
    /** The clock when the last step had its time. */
    function endOf(p) { return total(p) === 0 ? LEAD_IN : p.schedule.end[total(p) - 1]; }
    /** The clock at which a position is left. */
    function leaveAt(p, position) { return position < total(p) ? p.schedule.start[position] : endOf(p); }

    function requireComplete(model) {
        if (model && activity.model.isComplete(model)) return;
        throw new Error((model && activity.model.problem(model)) || 'The playback needs a complete model: load every piece of it first.');
    }

    /**
     * Starts with the complete data of a Workspace or Feature. `how`:
     *   { firstVisit: true }         plays from the start; with reduced motion it opens at Now
     *   { position: n }              a restored moment: Paused there, also at the newest commit
     *   { position: n, playing: true }  a replay that was left: goes on from there; with reduced motion it opens at Now. With isNow it is a first story
     *   { position: n, live: true }  a person who was at Now with Live on, after the commit n: those after it are animated
     *   { live: false }              a person who was at Now with Live off
     *   {}                           at Now with Live on
     *   unseen                       steps that are new to the person, for the count
     */
    function open(p, model, how) {
        requireComplete(model);
        const wanted = how || {}, end = model.stepCount;
        p.model = model;
        p.schedule = createSchedule(model, p.reducedMotion);
        p.unseen = new Set((wanted.unseen || []).filter(function (s) { return Number.isInteger(s) && s >= 0 && s < end; }));
        p.reported = p.drag = p.sight = p.due = null;
        p.steady = false;
        p.shot = 0;
        p.flash = [];
        p.isFirstVisit = !!wanted.firstVisit && end === 0;
        p.live = wanted.live !== false;
        p.isNow = true;
        p.reportedNow = null;
        const given = Number.isFinite(wanted.position), at = given ? Math.max(0, Math.min(end, Math.floor(wanted.position))) : end;
        if (end === 0) { place(p, 0); p.state = 'Idle'; }
        else if (!p.live) arriveStill(p);
        else if (wanted.firstVisit || wanted.playing) { if (p.reducedMotion) go(p, end, 'Live', true); else go(p, wanted.firstVisit ? 0 : at, 'Playing', !!(wanted.firstVisit || wanted.isNow)); }
        else if (wanted.live && at === end) { arriveStill(p); p.state = 'Live'; p.unseen.clear(); } // nothing is new, and the camera stays too
        else if (wanted.live || !given) go(p, catchUpFrom(p, at), 'Live', true);
        else { place(p, at); p.state = 'Paused'; p.isNow = false; p.unseen.delete(at - 1); } // also at the end, where new commits can be before it
    }

    function catchUpFrom(p, position) { return p.reducedMotion ? total(p) : Math.max(position, total(p) - MOST_CATCH_UP); }

    function place(p, position) {
        p.position = position;
        p.clock = timeAt(p, position);
        p.last = null;
        p.rested = false;
    }

    function go(p, position, state, isNow) {
        place(p, position);
        p.state = state;
        p.isNow = isNow;
        p.steady = false;
        p.due = null;
        p.shot = 0;
        if (position > 0) p.unseen.delete(position - 1);
        if (p.state === 'Live') p.unseen.clear();
    }

    /** At Now with Live off, at once: no commit is played on the way, and those that nobody saw stay counted. */
    function arrive(p) {
        if (p.position !== total(p)) p.reported = null; // one position more would be a step that was made
        place(p, total(p));
        p.clock = endOf(p);
        p.rested = p.isNow = true;
        p.state = 'Paused';
        p.steady = false;
        p.due = null;
        p.shot = 0;
    }

    /** The same, and the camera stays where it is. */
    function arriveStill(p) {
        arrive(p);
        p.steady = true;
        p.sight = { first: p.position - 1, last: p.position };
    }

    /** From the newest commit on to Now, from an earlier one to the end of the story, and at Now Live is on. */
    function play(p) {
        endSeek(p);
        if (isAtNow(p)) { goLive(p); return; }
        if (p.state !== 'Paused') return;
        if (p.position === total(p)) { toNow(p); return; }
        p.last = null;
        p.state = 'Playing';
    }

    /** A story stays at the shown commit. Live is off from now on: new commits that are still played are there at once, and count as not seen. */
    function pause(p) {
        endSeek(p);
        if (p.state === 'Playing') { stopAt(p, p.position); return; }
        if (p.state === 'Paused') return;
        p.live = false;
        if (p.state === 'Idle') return;
        for (let s = p.position; s < total(p); s++) p.unseen.add(s);
        if (p.position < total(p)) arriveStill(p); else p.state = 'Paused';
    }

    /** One step on or back, and Paused there. After the newest commit comes Now. */
    function next(p) { endSeek(p); if (p.position < total(p)) stopAt(p, p.position + 1); else toNow(p); }
    function previous(p) { endSeek(p); if (isAtNow(p)) stopAt(p, p.position); else if (p.position > 0) stopAt(p, p.position - 1); }

    /** A story goes on from there, when there is something after it; in every other state it is Paused there. */
    function seek(p, position) {
        endSeek(p);
        if (!Number.isFinite(position)) return;
        const at = Math.max(0, Math.min(total(p), Math.floor(position)));
        if (p.state === 'Playing' && at < total(p)) go(p, at, 'Playing', p.isNow); else stopAt(p, at);
    }

    /** Stops at a commit, or before the first one. That is never Now, also at the newest commit, and the choice for Live stays. */
    function stopAt(p, position) {
        endSeek(p);
        if (total(p) === 0 || !Number.isFinite(position)) return;
        const at = Math.max(0, Math.min(total(p), Math.floor(position)));
        if (at === p.position && !isAtNow(p)) { p.state = 'Paused'; p.isNow = false; return; } // it is shown already, and keeps the time it had
        const isSame = at === p.position;
        go(p, at, 'Paused', false);
        if (isSame) p.due = { first: at - 1, last: at }; // at Now the camera was not at the commit
    }

    /**
     * Dragging: `beginSeek`, any number of `preview`, then `endSeek` or `cancelSeek`. Time stands still meanwhile. Each returns false and does nothing when
     * it does not fit: no commits, a drag already, or none any more because a command ended it.
     */
    function beginSeek(p) {
        if (p.drag || total(p) === 0) return false;
        p.drag = { position: p.position, isNow: isAtNow(p), sight: p.due || p.sight };
        return true;
    }

    /** `position`: one more than there are commits is Now. */
    function preview(p, position) {
        if (!p.drag) return false;
        if (Number.isFinite(position)) {
            p.drag.position = Math.max(0, Math.min(total(p), Math.floor(position)));
            p.drag.isNow = position >= total(p) + 1;
        }
        return true;
    }

    /** At Now, or as after `seek`. Where the drag began nothing has happened. */
    function endSeek(p) {
        const drag = p.drag;
        if (!drag) return false;
        if (p.position === drag.position && drag.isNow === isAtNow(p)) return cancelSeek(p);
        p.drag = null;
        if (drag.isNow) toNow(p); else seek(p, drag.position);
        return true;
    }

    /** Back to where the drag began, as if it had not happened. The camera goes back only when it was taken away. */
    function cancelSeek(p) {
        const drag = p.drag;
        if (!drag) return false;
        p.drag = null;
        p.last = null;
        if (p.sight !== drag.sight) p.due = drag.sight;
        p.steady = drag.sight !== null;
        skipTheWay(p);
        return true;
    }

    /** With reduced motion Live is at the end, not on the way there. */
    function skipTheWay(p) { if (p.reducedMotion && p.state === 'Live' && p.position < total(p)) go(p, total(p), 'Live', true); }

    function replay(p) { endSeek(p); if (total(p) > 0) go(p, 0, 'Playing', false); }

    /**
     * To Now at once, with the choice for Live as it is. Only with `plays` and Live on, new commits that nobody saw yet are animated on the way when they are the last ones, and
     * while that runs it jumps to the end.
     */
    function toNow(p, plays) {
        endSeek(p);
        const end = total(p);
        if (end === 0) return;
        if (!p.live) { if (isAtNow(p)) p.state = 'Paused'; else arrive(p); return; }
        let from = end;
        while (from > 0 && p.unseen.has(from - 1)) from--;
        const to = !plays || p.state === 'Live' ? end : catchUpFrom(p, Math.max(from, p.position));
        // From the same place it goes on, and an end that was reached is not reached again.
        if (to !== p.position) go(p, to, 'Live', true);
        p.state = 'Live';
        p.isNow = true;
        p.last = null;
        p.unseen.clear();
    }

    /** To Now with Live on. */
    function goLive(p) { endSeek(p); p.live = true; toNow(p, true); }

    /** The choice for Live, without going anywhere. At Now and on the way there in Live it is what the button does; at a commit and in a story it says what Now will be. */
    function setLive(p, on) {
        if (p.live === !!on) return;
        if (p.isNow && p.state !== 'Playing') { if (on) goLive(p); else pause(p); } else p.live = !!on;
    }

    /** One of SPEEDS. Another value changes nothing and returns false. */
    function setSpeed(p, speed) {
        if (SPEEDS.indexOf(speed) < 0) return false;
        p.speed = speed;
        return true;
    }

    /** The shown step keeps the time it had. */
    function setReducedMotion(p, on) {
        if (p.reducedMotion === !!on) return;
        p.reducedMotion = !!on;
        if (!p.model) return;
        const into = p.clock - timeAt(p, p.position);
        p.schedule = createSchedule(p.model, p.reducedMotion);
        p.clock = clockAfter(p, p.position, into);
        if (!p.drag) skipTheWay(p);
    }

    /** The clock `into` ms after a position was reached, but not later than it is left. */
    function clockAfter(p, position, into) { return Math.min(leaveAt(p, position), timeAt(p, position) + into); }

    /**
     * Newer data of the same context, complete. The position is where the same commit is now. Live goes on to the new end, and at Now with Live off
     * the new end is there at once; else the position stays. Without Live the new commits are counted as unseen. After a first visit that found nothing, the history plays from the start. Returns null during a drag: call it again after it. Else:
     *   exact    false: the commit at the position is gone, and the position is after the last one before it that is still there
     *   added    steps that are new, in the new numbers; removed: steps that are gone, in the old numbers
     *   arrived  those of `added` that were made since: the others came with a history that was not read before
     *   shown    those of `arrived` that Live goes through or marks, and not the ones before them when they are too many
     */
    function adopt(p, model) {
        const was = p.model;
        if (!was) throw new Error('Nothing is open yet: open the first data.');
        requireComplete(model);
        if (p.drag) return null;
        const map = activity.model.mapPosition(model, was, p.position), numbers = new Map(), follows = p.live && (p.state === 'Live' || was.stepCount === 0), isStill = !p.live && isAtNow(p);
        const into = p.clock - timeAt(p, p.position), state = p.state, rested = p.rested, wasDue = p.due !== null, sight = p.due || p.sight, unseen = new Set();
        const arrived = map.added.filter(function (s) { return wasRead(was, model.manifest.repositories[model.stepRepo[s]].id); });
        for (let s = 0; s < model.stepCount; s++) numbers.set(nameOf(model, s), s);
        function moved(s) { return numbers.get(nameOf(was, s)); }
        p.unseen.forEach(function (s) { if (moved(s) !== undefined) unseen.add(moved(s)); });
        arrived.forEach(function (s) { unseen.add(s); });
        p.unseen = unseen;
        p.flash = p.flash.map(moved);
        p.model = model;
        p.schedule = createSchedule(model, p.reducedMotion);
        p.reported = null;
        place(p, map.position);
        if (model.stepCount === 0) { p.state = 'Idle'; p.isNow = true; p.unseen.clear(); }
        else if (isStill) {
            p.isFirstVisit = false;
            p.flash = [];
            arriveStill(p);
            return { exact: map.exact, added: map.added, removed: map.removed, arrived: arrived, shown: [] };
        }
        else if (p.isFirstVisit) {
            p.isFirstVisit = false;
            p.unseen.clear();
            if (p.reducedMotion) go(p, model.stepCount, 'Live', true); else go(p, 0, 'Playing', true);
        }
        else if (follows) {
            // A commit with an older time is not at the end: it is shown where it is, without going back.
            p.flash = p.flash.concat(arrived);
            go(p, catchUpFrom(p, map.position), 'Live', true);
        } else p.state = state;
        p.flash = p.flash.filter(function (s) { return s < map.position; }).slice(-MOST_PARTS); // one that is gone has no number
        const stays = p.position === map.position;
        // A commit that had its time, or that was seen before the one that is gone now, does not get it again: the next one comes at once.
        if (stays && map.exact) p.clock = clockAfter(p, p.position, into);
        if (stays && (map.exact ? rested : follows)) p.clock = leaveAt(p, p.position);
        // At the same commit as before the camera has nothing new to show, and an end that was reached is not reached again.
        p.steady = stays && map.exact && sight !== null;
        p.rested = stays && map.exact && rested && p.position === model.stepCount;
        p.sight = sight === null || (sight === 'overview' && p.steady) ? sight : p.position === 0 ? 'overview' : { first: p.position - 1, last: p.position };
        p.due = p.steady && !wasDue ? null : p.sight; // the camera is not there yet: at another commit, or a cancelled drag took it away
        p.shot = 0;
        const shown = arrived.filter(function (s) { return s >= total(p) - MOST_CATCH_UP || p.flash.indexOf(s) >= 0; });
        return { exact: map.exact, added: map.added, removed: map.removed, arrived: arrived, shown: shown };
    }

    function nameOf(model, step) { return model.manifest.repositories[model.stepRepo[step]].id + '/' + model.stepSha[step]; }

    /** A repository whose history was not read before brings its old commits, not new ones. */
    function wasRead(model, repositoryId) {
        const r = model.repoOfId.get(repositoryId), repository = r === undefined ? null : model.manifest.repositories[r];
        return !!repository && (repository.state === 'Ready' || repository.spineCount > 0);
    }

    /**
     * Moves the clock to `now` (milliseconds). Returns:
     *   position, changed   seek the model to `position` when `changed`; also true after a command moved it
     *   isNow               the place is Now, and not the commit at the position; while the scrubber is held, the one where it is held
     *   unseen, show        how many commits are new to the person. When `show`, the position, isNow or this count is another one: the browser writes them itself
     *   steps               steps that were applied one after the other since the last call. After a jump there are none.
     *   pulses              the steps to animate; none with reduced motion
     *   focus               what the camera should show: { first, last } (steps, `last` excluded), 'overview', or null when that did not change
     *   settled             true once when the end was reached and the last step had its time
     */
    function advance(p, now) {
        const result = { position: p.position, changed: false, isNow: false, unseen: 0, show: false, steps: [], pulses: [], focus: null, settled: false };
        if (!p.model) return result;
        const from = p.reported;
        if (!p.drag) {
            if (from !== null && p.position === from + 1 && !p.steady) result.steps.push(from);
            if (isRunning(p)) run(p, now, result);
        }
        result.position = p.drag ? p.drag.position : p.position;
        result.changed = result.position !== from;
        result.isNow = p.drag ? p.drag.isNow : isAtNow(p);
        result.unseen = p.unseen.size;
        result.show = result.changed || result.isNow !== p.reportedNow || result.unseen !== p.reportedUnseen;
        result.pulses = p.reducedMotion ? [] : p.flash.concat(result.steps);
        p.flash = [];
        const isAway = p.drag !== null && p.drag.position !== p.position;
        const isNew = result.changed && (isAway || !p.steady || result.steps.length > 0);
        result.focus = result.settled ? 'overview' : (isNew ? focusOf(p, from) : null) || p.due;
        if (result.focus !== null) p.sight = result.focus;
        p.due = null;
        p.steady = false;
        p.reported = result.position;
        p.reportedNow = result.isNow;
        p.reportedUnseen = result.unseen;
        noteRevision(p);
        return result;
    }

    function run(p, now, result) {
        const start = p.schedule.start, end = total(p);
        if (!Number.isFinite(now)) {
            // It would run for ever without a step: playing stops where it is, and Live is at the end.
            if (p.state === 'Playing') { p.state = 'Paused'; p.isNow = false; return; }
            p.position = end;
            p.clock = endOf(p);
        } else {
            if (p.last !== null) p.clock += Math.max(0, Math.min(MAX_TICK, now - p.last)) * p.speed;
            p.last = now;
        }
        while (p.position < end && start[p.position] <= p.clock) {
            p.unseen.delete(p.position);
            result.steps.push(p.position++);
        }
        if (p.position < end) return;
        p.clock = Math.min(p.clock, endOf(p));
        if (p.clock < endOf(p)) return;
        p.state = p.live ? 'Live' : 'Paused';
        p.isNow = true;
        if (p.live) p.unseen.clear();
        p.rested = true;
        result.settled = true;
    }

    /** True while time passes: another frame is needed. */
    function isRunning(p) { return !p.drag && (p.state === 'Playing' || p.state === 'Live') && !p.rested && total(p) > 0; }

    /** While it runs, the camera gets several steps at once and looks ahead, so that it does not have to follow every commit. */
    function focusOf(p, from) {
        if (p.drag) return p.drag.position === 0 ? 'overview' : { first: p.drag.position - 1, last: p.drag.position };
        if (p.position === 0) return 'overview';
        const first = p.position - 1, start = p.schedule.start;
        if (p.state !== 'Playing' && p.state !== 'Live') { p.shot = 0; return { first: first, last: p.position }; }
        if (from !== null && p.position > from && p.position <= p.shot) return null;
        let last = p.position;
        while (last < start.length && last - first < SHOT_STEPS && start[last] - start[first] < SHOT_MS * p.speed) last++;
        p.shot = last;
        return { first: first, last: last };
    }

    /**
     * The steps that are the shown commit at this position, as [first, last), or [] before the first one: one, but while it runs those that follow each other too
     * quickly are one lot. The lots begin at the start of the history, so they do not depend on when somebody asks.
     */
    function stepsShown(p, position) {
        if (position === 0) return [];
        if (!isRunning(p)) return [position - 1, position];
        const start = p.schedule.start, least = TOGETHER_MS * p.speed;
        if (!p.lots || p.lots.schedule !== p.schedule || p.lots.speed !== p.speed) {
            p.lots = { schedule: p.schedule, speed: p.speed, first: new Uint32Array(start.length) };
            for (let s = 1, first = 0; s < start.length; s++) { if (start[s] - start[first] >= least) first = s; p.lots.first[s] = first; }
        }
        const lots = p.lots.first, first = lots[position - 1];
        let last = position;
        while (last < lots.length && lots[last] === first) last++;
        return [first, last];
    }

    /**
     * The milliseconds until `advance` answers with another focus by itself, as seen after an `advance`. That is not the next commit: several can be one focus.
     * The last one is followed by the overview. Infinity when nothing comes: while it stands, during a drag and at the end.
     */
    function timeToNextFocus(p) { return isRunning(p) ? (leaveAt(p, Math.max(p.position, p.shot)) - p.clock) / p.speed : Infinity; }

    // What the controls show.

    /**
     * What the page shows of the playback, for .NET: it changes with a command, with new data and at both ends, not with a step or a new count. A drag
     * changes it once at most, when it ends at another place. isNow and live: see the top; before `open` nothing is at Now.
     */
    function status(p) {
        return { state: p.state, isNow: p.model !== null && p.isNow, live: p.live, isPlaying: p.state === 'Playing' || p.state === 'Live', stepCount: total(p), atStart: p.position === 0, atEnd: p.position === total(p), speed: p.speed };
    }

    /** Another number when `status` is another one than after the last `advance`: only then it goes to .NET. */
    function revision(p) { return p.revision; }

    /** The steps that are new to the person, in order: the `unseen` that `open` takes. */
    function unseenSteps(p) { return Array.from(p.unseen).sort(function (a, b) { return a - b; }); }

    function noteRevision(p) {
        const now = JSON.stringify(status(p));
        if (now !== p.known) { p.known = now; p.revision++; }
    }

    /** What the text next to the scrubber says; at Now nothing of a commit. Names and subjects are untrusted text; `time` is in seconds since 1970, or null. */
    function describe(model, position, isNow) {
        const result = { position: position, stepCount: model.stepCount, isNow: !!isNow, time: null, repository: '', subject: '', author: '', sha: '' }, s = position - 1;
        if (isNow || s < 0 || s >= model.stepCount) return result;
        result.time = model.stepCommittedAt[s];
        result.repository = model.name[model.stepRepo[s]];
        result.subject = model.stepSubject[s];
        result.author = model.authors[model.stepAuthor[s]];
        result.sha = model.stepSha[s];
        return result;
    }

    /**
     * The background of the scrubber, of the same size for ten steps and for ten thousand:
     *   levels    up to 160 columns of equally many steps, 0 to 1000: the significance of their changes, as a logarithm against the busiest column
     *   borders   positions at which another group begins. Of more than fit, those after the longest pauses.
     */
    function track(model) {
        const steps = model.stepCount, columns = Math.min(COLUMNS, steps), sums = new Array(columns).fill(0), begins = [];
        for (let s = 0; s < steps; s++) {
            sums[Math.floor(s * columns / steps)] += 1 + significance(model, s);
            if (s === 0 || model.stepGroup[s] === model.stepGroup[s - 1]) continue;
            begins.push({ position: s, pause: model.stepTime[s] === null || model.stepTime[s - 1] === null ? 0 : model.stepTime[s] - model.stepTime[s - 1] });
        }
        const most = Math.log2(1 + sums.reduce(function (a, b) { return Math.max(a, b); }, 1)), taken = new Set(), borders = [];
        begins.sort(function (a, b) { return b.pause - a.pause || a.position - b.position; });
        for (let i = 0; i < begins.length && borders.length < MOST_BORDERS; i++) {
            const place = Math.floor(begins[i].position * MOST_BORDERS * 2 / steps); // two borders are never closer than they can be told apart
            if (steps > MOST_BORDERS * 2 && (taken.has(place) || taken.has(place - 1) || taken.has(place + 1))) continue;
            taken.add(place);
            borders.push(begins[i].position);
        }
        return { stepCount: steps, levels: sums.map(function (v) { return Math.round(1000 * Math.log2(1 + v) / most); }), borders: borders.sort(function (a, b) { return a - b; }) };
    }

    // Aggregates.

    /**
     * What a step is drawn as: { level: 'files' | 'folders' | 'repository', parts: [{ node, count }] }, never more than 24 parts. Up to 24 changed files stand
     * for themselves. Of more, the folders are taken, and the deepest of them are joined into the folders above until few enough are left. The counts
     * always add up to all events of the step.
     */
    function partsOf(model, step) {
        const first = model.stepFirstEvent[step], end = model.stepFirstEvent[step + 1], parts = [];
        if (end - first <= MOST_PARTS) {
            for (let e = first; e < end; e++) parts.push({ node: model.eventNode[e], count: 1 });
            return { level: 'files', parts: parts };
        }
        const folders = lift(model, count(function (add) { for (let e = first; e < end; e++) add(model.parent[model.eventNode[e]], 1); }), MOST_PARTS);
        folders.forEach(function (n, node) { parts.push({ node: node, count: n }); });
        parts.sort(function (a, b) { return b.count - a.count || a.node - b.node; });
        return { level: parts.length === 1 && parts[0].node < model.repoCount ? 'repository' : 'folders', parts: parts };
    }

    function count(each) {
        const sums = new Map();
        each(function (node, n) { sums.set(node, (sums.get(node) || 0) + n); });
        return sums;
    }

    function lift(model, nodes, most) {
        function depthOf(node) { let d = 0; for (let id = model.parent[node]; id >= 0; id = model.parent[id]) d++; return d; }
        while (nodes.size > most) {
            const depths = new Map();
            let deepest = 0;
            nodes.forEach(function (n, node) { const d = depthOf(node); depths.set(node, d); deepest = Math.max(deepest, d); });
            if (deepest === 0) break; // only repositories are left
            const before = nodes;
            nodes = count(function (add) { before.forEach(function (n, node) { add(depths.get(node) === deepest ? model.parent[node] : node, n); }); });
        }
        return nodes;
    }

    /** The nodes the camera frames for a `focus`: the parts of its steps, and where a renamed or copied file came from. Never more than 64, except for more repositories. */
    function focusNodes(model, focus) {
        const nodes = count(function (add) {
            for (let s = focus.first; s < Math.min(focus.last, model.stepCount); s++) {
                const drawn = partsOf(model, s);
                drawn.parts.forEach(function (part) { add(part.node, 1); });
                if (drawn.level === 'files') for (let e = model.stepFirstEvent[s]; e < model.stepFirstEvent[s + 1]; e++) if (model.eventFrom[e] >= 0) add(model.eventFrom[e], 1);
            }
        });
        return Array.from(lift(model, nodes, MOST_FOCUS).keys());
    }

    activity.playback = {
        create: create, open: open, adopt: adopt, advance: advance, isRunning: isRunning, timeToNextFocus: timeToNextFocus, stepsShown: stepsShown, play: play, pause: pause, next: next, previous: previous, seek: seek, stopAt: stopAt, toNow: toNow, setLive: setLive, arrived: arrived,
        beginSeek: beginSeek, preview: preview, endSeek: endSeek, cancelSeek: cancelSeek, replay: replay, goLive: goLive, setSpeed: setSpeed, setReducedMotion: setReducedMotion,
        status: status, revision: revision, unseenSteps: unseenSteps, describe: describe, track: track, partsOf: partsOf, focusNodes: focusNodes,
        createSchedule: createSchedule, SPEEDS: SPEEDS
    };
})();
