// The part of BranchActivityTimeline.razor that the browser owns: the scrubber, the density behind it and the text of the position. Dragging stays in the
// browser; nothing here calls .NET. The host of the playback (activity-host.js) mounts it and tells it what to show.

const ANNOUNCE_MS = 5000; // while it plays, a screen reader hears at most one position in this time
const MOST_SIGNS = 200; // of a subject; the row shows less
const CORNER_LIFT = '--gm-corner-lift'; // of .gm-corner in messages.css
const MOVING_KEYS = ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown'];

/** Seconds since 1970 as a person reads them; '' for a date that is not one. */
function timeText(seconds) {
    if (seconds === null || seconds === undefined) return '';
    const date = new Date(seconds * 1000);
    return Number.isNaN(date.getTime()) ? '' : date.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
}

let newest = null; // the controls that were mounted last: only they place the message corner, also while older ones are still there

/**
 * `root`: the element of the component. The scrubber has one stop more than there are commits: Now. `handlers`, with playback positions, and one more for Now; each returns what the function of activity-playback.js returned:
 *   begin()            a drag or a key press on the scrubber begins       beginSeek
 *   preview(position)  it moved                                           preview; false: a command ended the drag, and what the hand still does is ignored
 *   commit()           it was let go                                      endSeek
 *   cancel()           Escape, a lost pointer, or the element goes away   cancelSeek
 * The host calls `advance` after each of them, as after every command. Returns:
 *   setTrack(track)      what activity.playback.track() returned, for new data
 *   show(info, options)  what activity.playback.describe() returned, when `show` of `advance` is true; options: { playing, now, unseen }
 *   cancel()             ends a drag as Escape does: the page or the map went out of sight
 *   dispose()            cancels a drag and takes the listeners away; also done here as soon as the element is found to be gone
 * The page itself only has listeners while something is held or dragged, so a mount that nobody disposes ends with its element.
 * While the controls are on the screen, the message corner stays above them: its cards would cover the buttons for as long as they are there.
 */
export function mount(root, handlers) {
    const scene = window.grayMoonActivity && window.grayMoonActivity.scene;
    if (!scene) throw new Error('The playback controls need activity-scene.js: load it before they are mounted.');
    const page = root.ownerDocument, parts = {};
    for (const name of ['range', 'density', 'borders', 'unseen', 'unseenText', 'count', 'time', 'repository', 'subject', 'announcement']) parts[name] = root.querySelector('[data-activity-timeline="' + name + '"]');
    const range = parts.range;
    let dragging = false; // the playback has a drag that began here
    let pointer = false; // the thumb is held
    let ignored = false; // it is still held after its drag was over
    let shown = 0, before = 0; // the position on the screen; the one where the drag began
    let announcedAt = -Infinity, listening = false, disposed = false;

    const onPage = [['pointerup', onPointerUp], ['pointercancel', onPointerCancel], ['keydown', onKeyDown]];
    const onRange = [['input', onInput], ['change', onChange], ['pointerdown', onPointerDown]];
    onRange.forEach(([type, handler]) => range.addEventListener(type, handler));

    const view = page.defaultView, size = new view.ResizeObserver(liftCorner), me = {};
    let lift = null;
    newest = me;
    view.addEventListener('resize', liftCorner);
    view.addEventListener('scroll', onScroll, true); // of any element that they are in: in a low window the page scrolls
    size.observe(root); // also when it is hidden or taken away: then it has no size

    function liftCorner() {
        if (isGone()) return;
        const box = root.getBoundingClientRect(), isOnScreen = box.height > 0 && box.bottom > 0;
        setLift(isOnScreen ? Math.max(0, Math.ceil(view.innerHeight - box.top)) : 0);
    }
    function onScroll(e) { if (e.target.contains(root)) liftCorner(); }
    function setLift(next) {
        if (newest !== me || next === lift) return;
        lift = next;
        const style = page.documentElement.style;
        if (lift > 0) style.setProperty(CORNER_LIFT, lift + 'px'); else style.removeProperty(CORNER_LIFT);
    }

    function listen(on) {
        if (listening === on) return;
        listening = on;
        onPage.forEach(([type, handler]) => on ? page.addEventListener(type, handler, true) : page.removeEventListener(type, handler, true));
    }
    /** True when the element is no longer in the page; then everything ends. */
    function isGone() { if (!root.isConnected) dispose(); return disposed; }

    function end(how) {
        if (!dragging) return;
        dragging = false;
        if (handlers[how]() !== false) shown = how === 'cancel' ? before : Number(range.value);
        range.value = String(shown);
        if (!pointer) listen(false);
    }
    function letGo(how) {
        pointer = ignored = false;
        end(how);
        listen(false);
    }
    function onInput() {
        if (isGone()) return;
        if (!ignored && !dragging) {
            dragging = true;
            before = shown;
            listen(true);
            handlers.begin();
        }
        if (dragging && handlers.preview(Number(range.value)) === false) { dragging = false; ignored = pointer; listen(pointer); }
        if (!dragging) range.value = String(shown);
    }
    // The browser raises it for a key, and after the pointer was let go. What was not committed is taken back.
    function onChange() { if (isGone()) return; if (dragging) end('commit'); else range.value = String(shown); }
    function onPointerDown() { if (isGone()) return; pointer = true; ignored = false; listen(true); }
    // A drag that ends where it began raises no change event.
    function onPointerUp() { if (!isGone()) letGo('commit'); }
    function onPointerCancel() { if (!isGone()) letGo('cancel'); }
    function onKeyDown(e) {
        if (isGone()) return;
        // Where the pointer was let go nobody saw, outside the window for example. Who presses a key does not hold the thumb any more.
        if (ignored && MOVING_KEYS.includes(e.key)) letGo('cancel');
        if (e.key !== 'Escape' || !dragging) return;
        e.preventDefault();
        e.stopPropagation();
        cancel();
    }
    /** Back to where the drag began. What the hand still does with the thumb is ignored, and so is a release that nobody saw. */
    function cancel() {
        if (!dragging) return;
        ignored = pointer;
        end('cancel');
    }

    /** The last stop is Now. Without commits it is the only one. */
    function stopsOf(stepCount) { return stepCount > 0 ? stepCount + 1 : 0; }

    function setTrack(track) {
        // The commits end before Now: each mark is below the position of its commit.
        const stops = Math.max(1, stopsOf(track.stepCount)), end = 1000 * track.stepCount / stops, width = end / Math.max(1, track.levels.length);
        range.max = String(stopsOf(track.stepCount));
        parts.density.setAttribute('d', track.levels.map((level, i) => {
            const top = (100 - level * 0.08).toFixed(1); // the highest column leaves a fifth of the height free
            return level > 0 ? 'M' + (i * width).toFixed(1) + ' 100V' + top + 'H' + ((i + 1) * width).toFixed(1) + 'V100Z' : '';
        }).join(''));
        parts.borders.setAttribute('d', track.borders.map((position) => 'M' + (position * 1000 / stops).toFixed(1) + ' 0V100').join(''));
    }

    function write(part, text) { if (part.textContent !== text) part.textContent = text; }

    function clean(text) { return scene.displayText(text || '', MOST_SIGNS); }

    function show(info, options) {
        if (isGone()) return;
        const isNow = info.isNow || info.stepCount === 0, unseen = options.unseen || 0;
        const count = isNow ? 'Now' : info.position + ' of ' + info.stepCount, time = isNow ? '' : timeText(info.time), repository = isNow ? '' : clean(info.repository);
        const subject = isNow ? '' : info.position > 0 ? clean(info.subject) : 'Start of the branch';
        const all = [count, time, repository, subject].filter((text) => text !== '').join(', ');
        shown = isNow ? stopsOf(info.stepCount) : info.position;
        if (!dragging) {
            range.max = String(stopsOf(info.stepCount));
            range.value = String(shown);
        }
        range.setAttribute('aria-valuetext', all);
        write(parts.count, count);
        write(parts.time, time);
        write(parts.repository, repository);
        write(parts.subject, subject);
        parts.subject.title = subject;
        write(parts.unseen, unseen > 0 ? String(unseen) : '');
        write(parts.unseenText, unseen > 0 ? ', ' + unseen + (unseen === 1 ? ' new commit' : ' new commits') : '');
        // The scrubber says its own value while it has the focus. A clock that went back does not count as a short time.
        if (page.activeElement === range || (options.playing && options.now >= announcedAt && options.now - announcedAt < ANNOUNCE_MS)) return;
        announcedAt = options.now;
        write(parts.announcement, all);
    }

    function dispose() {
        if (disposed) return;
        disposed = true;
        letGo('cancel');
        onRange.forEach(([type, handler]) => range.removeEventListener(type, handler));
        size.disconnect();
        view.removeEventListener('resize', liftCorner);
        view.removeEventListener('scroll', onScroll, true);
        setLift(0);
        if (newest === me) newest = null;
    }

    return { setTrack, show, cancel, dispose };
}
