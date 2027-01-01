// Monaco diff editor wrapper for the Git Changes feature. This is the only component in the repo using
// the co-located .razor.js + IJSObjectReference module pattern - everywhere else in the app uses plain
// global window.* scripts. Monaco's per-instance lifecycle (model disposal, dynamic AMD require) benefits
// from real module scoping, which is the reason for the one-off exception; keep it isolated here rather
// than spreading the pattern.

const editors = new Map();
// Viewers whose init() waits for Monaco. dispose() takes them out again.
const starting = new Map();
let monacoReadyPromise = null;
let headObserver = null;
const injectedHeadNodes = new Set();

// Blazor's enhanced navigation reconciles <head> against the server-rendered markup on every SPA
// navigation - including every <link>/<style> Monaco injects at runtime (its base editor.main.css,
// theme colors, and per-language syntax token colors are all added to <head> dynamically by Monaco's
// own AMD loader, never part of any server response). Losing that CSS is what breaks Monaco on the
// first navigation away from and back to a page hosting the editor: syntax highlighting disappears,
// scrollbar/layout rules break ("scrolling goes crazy"), and Monaco's hidden input-capture
// <textarea class="inputarea"> - normally invisible via `resize:none;color:transparent;z-index:-10` -
// shows up as a tiny raw resizable box because that CSS is gone.
//
// `data-permanent` alone does NOT fix this. Read directly out of the shipped blazor.web.js: the head
// reconciliation is a Myers-diff-style edit script over OLD vs NEW children, and `data-permanent` is
// only consulted as a similarity check between a specific old node and a specific *candidate* new node
// (it forces "infinite distance" - i.e. "these two are not the same element" - when their
// data-permanent values differ, which stops the algorithm from silently reusing/rewriting an unrelated
// matched pair). It says nothing about an old node that has literally no counterpart anywhere in the
// new page's head, which is exactly Monaco's case - its CSS was never server-rendered on any page, so
// there is nothing for it to match against and it is simply deleted as unneeded.
//
// The actual fix: track every <style>/<link> Monaco adds to <head>, and right before the editor is
// used on each mount, re-attach any of them that enhanced navigation disconnected. Monaco itself won't
// redo this - once window.monaco exists, ensureMonacoLoaded() never re-runs the AMD `require` that
// injected this CSS the first time - so nothing else will put it back.
//
// The observer is filtered to Monaco's own signature rather than every STYLE/LINK ever added to head -
// other libraries do this too (e.g. wwwroot/js/cytoscape.min.js, used on the Dependencies page, injects
// its own <style id="__________cytoscape_stylesheet">), and an unfiltered observer would wrongly track
// and could later wrongly restore those unrelated elements. Confirmed from
// wwwroot/monaco/vs/editor/editor.main.js: Monaco's one <link> (editor.main.css) always gets
// rel="stylesheet" plus a data-name attribute set to the AMD module id; its dynamically injected
// <style> tags (theme colors, per-language token colors) always get type="text/css" and
// media="screen", and never an id.
function isMonacoHeadNode(node) {
    if (node.nodeType !== Node.ELEMENT_NODE) {
        return false;
    }

    if (node.tagName === 'LINK') {
        return node.rel === 'stylesheet' && node.hasAttribute('data-name');
    }

    if (node.tagName === 'STYLE') {
        return node.type === 'text/css' && node.media === 'screen' && !node.id;
    }

    return false;
}

function trackHeadInjections() {
    if (headObserver) {
        return;
    }

    headObserver = new MutationObserver((mutations) => {
        for (const mutation of mutations) {
            mutation.addedNodes.forEach((node) => {
                if (isMonacoHeadNode(node)) {
                    injectedHeadNodes.add(node);
                }
            });
        }
    });
    headObserver.observe(document.head, { childList: true });
}

function restoreHeadInjectionsIfMissing() {
    for (const node of injectedHeadNodes) {
        if (!node.isConnected) {
            document.head.appendChild(node);
        }
    }
}

let enhancedLoadListenerAttached = false;

// The <head> CSS loss above isn't limited to navigating away from this page and back - any enhanced
// navigation (including clicking a nav link to the page you're ALREADY on, e.g. clicking "Changes"
// while already viewing Changes) runs Blazor's documentUpdated callback, which re-diffs <head> and
// strips Monaco's injected nodes exactly the same way. In that same-page case the GitDiffViewer Blazor
// component is never disposed/recreated (same route, same component instance), so init()'s own
// restoreHeadInjectionsIfMissing() call - which only runs on first render of a *new* component
// instance - never fires again to put the CSS back, even though the already-live Monaco editor is
// still sitting on screen using it. Hooking Blazor's global 'enhancedload' event (raised after every
// enhanced-navigation document update, regardless of whether the component tree changed) closes that
// gap: this listener is attached once at module scope - independent of any single editor's
// mount/dispose - and keeps the CSS pinned back for as long as this module stays loaded.
function ensureEnhancedLoadListenerAttached() {
    if (enhancedLoadListenerAttached || !window.Blazor?.addEventListener) {
        return;
    }

    enhancedLoadListenerAttached = true;
    window.Blazor.addEventListener('enhancedload', restoreHeadInjectionsIfMissing);
}

// Without this, Monaco spawns its worker by wrapping vs/base/worker/workerMain.js in a Blob (for
// cross-origin safety), which loses its real script location. workerMain.js is the AMD bootstrap - it
// defines `define`/`require` inside the worker and then internally requires the actual language
// submodule (e.g. vs/language/html/htmlWorker, itself just an AMD module, NOT a standalone worker
// script) using that same page-relative path config used on the main thread. A blob: URL has no real
// location to resolve that nested relative fetch() against, so it fails with "Failed to parse URL from
// monaco/vs/language/html/htmlWorker.js". Declaring getWorkerUrl to point at the real, non-blob
// workerMain.js file (for every label - it is the one shared bootstrap, not a per-language file) fixes
// the nested resolution without bypassing the AMD bootstrap the submodules depend on.
function ensureWorkerEnvironment() {
    if (window.MonacoEnvironment) {
        return;
    }

    window.MonacoEnvironment = {
        getWorkerUrl() {
            return new URL('monaco/vs/base/worker/workerMain.js', document.baseURI).href;
        },
    };
}

function ensureMonacoLoaded() {
    if (monacoReadyPromise) {
        return monacoReadyPromise;
    }

    monacoReadyPromise = new Promise((resolve, reject) => {
        trackHeadInjections();
        ensureWorkerEnvironment();

        if (window.monaco) {
            resolve(window.monaco);
            return;
        }

        if (!window.require || !window.require.config) {
            reject(new Error('Monaco AMD loader (window.require) is not available - was monaco/vs/loader.js loaded?'));
            return;
        }

        window.require.config({ paths: { vs: 'monaco/vs' } });
        window.require(['vs/editor/editor.main'], () => resolve(window.monaco), reject);
    });

    return monacoReadyPromise;
}

// Only when the editor shows something else. The comparison ends first: one that Monaco makes by itself is never ended, and fails when its
// texts go while it still runs.
function disposeShown({ viewModel, originalModel, modifiedModel }) {
    viewModel?.dispose();
    originalModel?.dispose();
    modifiedModel?.dispose();
}

// Soon after each move Monaco looks where else the word at the cursor is, and when the editor gets another text before, that ends with
// an error that nobody takes. For a move that the person did not make it marks nothing, so it does not look then.
function moveCursor(pane, position) {
    pane.updateOptions({ occurrencesHighlight: 'off' });
    pane.setPosition(position);
    pane.updateOptions({ occurrencesHighlight: 'singleFile' });
}

// Monaco removed editor.createDiffNavigator() from the standalone API; this reimplements just enough
// of it (next/previous change, centered on the modified side) using the still-supported
// onDidUpdateDiff/getLineChanges surface.
class SimpleDiffNavigator {
    constructor(diffEditor) {
        this._diffEditor = diffEditor;
        this._changes = diffEditor.getLineChanges() || [];
        this._index = -1;
        this._pendingAutoReveal = null;
        this._isWaiting = false; // for the comparison of the models that are shown now
        this._keptStep = null;
        this._subscription = diffEditor.onDidUpdateDiff(() => {
            const changes = diffEditor.getLineChanges();
            if (!changes) {
                return; // Monaco also says that the comparison of the former models is gone.
            }

            this._changes = changes;
            this._index = -1;
            this._isWaiting = false;

            const pending = this._pendingAutoReveal;
            this._pendingAutoReveal = null;
            if (typeof pending === 'function') {
                pending();
                this._keptStep?.();
                this._keptStep = null;
            } else if (pending === 'last') {
                this.previous();
            } else if (pending === 'first') {
                this.next();
            }
        });
    }

    // Diff computation is async (worker-backed), so the line changes for models just set via setDiff()
    // aren't available yet - this arms a one-shot flag that the onDidUpdateDiff handler above consumes
    // the moment Monaco finishes computing the new diff, landing on the first change without the caller
    // needing to poll or click "next change" itself. 'last' lands on the final change instead, for
    // walking backwards into the previous file. A function is called instead of going to a change.
    revealOnNextUpdate(which) {
        this._pendingAutoReveal = which;
        this._isWaiting = true;
        this._keptStep = null;
    }

    // Nothing is shown any more.
    forget() {
        this._changes = [];
        this._index = -1;
        this._pendingAutoReveal = null;
        this._isWaiting = false;
        this._keptStep = null;
    }

    // The changes are not known yet, and "none" would take the person past a file that was never seen. The viewer goes to the first
    // or last change of the file by itself, whatever was pressed meanwhile. When the place is kept it does not, and the step is made after that.
    _keepStep(step) {
        if (this._isWaiting && typeof this._pendingAutoReveal === 'function') {
            this._keptStep = step;
        }

        return this._isWaiting;
    }

    _revealChange(change) {
        const modifiedEditor = this._diffEditor.getModifiedEditor();
        const lineNumber = Math.max(change.modifiedStartLineNumber || change.originalStartLineNumber || 1, 1);
        modifiedEditor.revealLineInCenter(lineNumber);
        moveCursor(modifiedEditor, { lineNumber, column: 1 });
    }

    // Both return false, without moving, when already on the last (next) / first (previous) change and
    // wrap is off, so the caller can continue into the adjacent file instead of circling in this one.
    next(wrap = false) {
        if (this._keepStep(() => this.next(wrap))) {
            return true;
        }

        if (!this._changes.length || (!wrap && this._index >= this._changes.length - 1)) {
            return false;
        }

        this._index = (this._index + 1) % this._changes.length;
        this._revealChange(this._changes[this._index]);
        return true;
    }

    previous(wrap = false) {
        if (this._keepStep(() => this.previous(wrap))) {
            return true;
        }

        if (!this._changes.length || (!wrap && this._index === 0)) {
            return false;
        }

        this._index = this._index <= 0 ? this._changes.length - 1 : this._index - 1;
        this._revealChange(this._changes[this._index]);
        return true;
    }

    // The next step goes on from this line of the modified side.
    startAt(lineNumber) {
        this._index = this._changes.filter((change) => change.modifiedStartLineNumber <= lineNumber).length - 1;
    }

    dispose() {
        this._subscription?.dispose();
    }
}

function bindPaneHeaderResize(diffEditor, originalHeaderEl, headersRowEl) {
    if (!originalHeaderEl || !headersRowEl) {
        return null;
    }

    const sync = () => {
        const layout = diffEditor.getOriginalEditor().getLayoutInfo();
        originalHeaderEl.style.width = `${layout.width}px`;
    };

    sync();
    return diffEditor.getOriginalEditor().onDidLayoutChange(sync);
}

function updatePaneHeadersVisibility(headersRowEl, sideBySide) {
    if (!headersRowEl) {
        return;
    }

    headersRowEl.style.display = sideBySide ? 'flex' : 'none';
}

// Monaco stops a key that one of its commands used, and the page takes an Escape that comes out of the text of the editor for its
// own. An open hover closes at any key and does not stop it, so that is done here.
function keepEscapeOfHover(container) {
    let isHoverOpen = false;
    container.addEventListener('keydown', () => {
        isHoverOpen = Array.from(container.querySelectorAll('.monaco-hover')).some((hover) => hover.getClientRects().length > 0);
    }, true);
    container.addEventListener('keydown', (e) => {
        if (isHoverOpen && e.key === 'Escape') {
            e.stopPropagation();
        }
    });
}

/** @param dotNetRef Hears with ResumeUpdateAsync that nothing holds up a newer text any more. */
export async function init(elementId, options, dotNetRef) {
    // Put back whatever enhanced navigation stripped from <head> before Monaco (new or already-loaded)
    // gets used again on this mount - see trackHeadInjections()/restoreHeadInjectionsIfMissing() above.
    restoreHeadInjectionsIfMissing();
    ensureEnhancedLoadListenerAttached();

    const container = document.getElementById(elementId);
    if (!container) {
        return false;
    }

    if (editors.has(elementId)) {
        return true;
    }

    // The component can go while Monaco loads. Its dispose() finds no editor then, so nobody would end one that is created
    // here. Whether the element is still in the page says nothing about that: it can leave the page later than its component.
    const start = {};
    starting.set(elementId, start);
    let monaco;
    let isWanted;
    try {
        monaco = await ensureMonacoLoaded();
    } finally {
        isWanted = starting.get(elementId) === start;
        if (isWanted) {
            starting.delete(elementId);
        }
    }
    if (!isWanted || !container.isConnected) {
        return false;
    }

    monaco.editor.setTheme('vs-dark');

    const renderSideBySide = options?.renderSideBySide ?? true;
    const originalHeaderEl = options?.originalHeaderId
        ? document.getElementById(options.originalHeaderId)
        : null;
    const headersRowEl = options?.headersRowId
        ? document.getElementById(options.headersRowId)
        : null;

    const editor = monaco.editor.createDiffEditor(container, {
        automaticLayout: true,
        readOnly: true,
        originalEditable: false,
        renderSideBySide,
        ignoreTrimWhitespace: options?.ignoreWhitespace ?? false,
        wordWrap: options?.wordWrap ? 'on' : 'off',
        minimap: { enabled: false },
        renderOverviewRuler: true,
    });

    keepEscapeOfHover(container);
    const navigator = new SimpleDiffNavigator(editor);
    const layoutSub = bindPaneHeaderResize(editor, originalHeaderEl, headersRowEl);
    updatePaneHeadersVisibility(headersRowEl, renderSideBySide);

    // automaticLayout's own ResizeObserver doesn't reliably repaint after the container goes from
    // display:none (0x0, detached from layout) to visible - e.g. right after SetDiffAsync sets models
    // while the Blazor-controlled wrapper is still hidden. Force a real layout() whenever the container
    // is observed with non-zero size so the diff always renders correctly on the first paint.
    const resizeObserver = new ResizeObserver((entries) => {
        for (const entry of entries) {
            const { width, height } = entry.contentRect;
            if (width > 0 && height > 0) {
                editor.layout();
                break;
            }
        }
    });
    resizeObserver.observe(container);

    editors.set(elementId, {
        editor,
        navigator,
        viewModel: null,
        originalModel: null,
        modifiedModel: null,
        layoutSub,
        resizeObserver,
        headersRowEl,
        dotNetRef: dotNetRef ?? null,
        selectionSubs: [],
    });
    return true;
}

// Where a line is after the text changed. Between the first and the last line that differ nothing says which line became which.
export function lineAfter(before, after, line) {
    const old = before.split(/\r\n|\r|\n/);
    const now = after.split(/\r\n|\r|\n/);
    const most = Math.min(old.length, now.length);
    let start = 0;
    while (start < most && old[start] === now[start]) {
        start++;
    }
    let end = 0;
    while (end < most - start && old[old.length - 1 - end] === now[now.length - 1 - end]) {
        end++;
    }
    if (line <= start) {
        return line;
    }
    return line > old.length - end ? line + now.length - old.length : Math.min(line, Math.max(now.length - end, 1));
}

// The place the person reads at, to go to in a newer text of the same file. A deleted file has text only on the original side.
function readPlace(entry) {
    const isOriginal = !entry.modifiedModel?.getValue();
    const sides = () => [entry.editor.getOriginalEditor(), entry.editor.getModifiedEditor()];
    const pane = () => sides()[isOriginal ? 0 : 1];
    const other = () => sides()[isOriginal ? 1 : 0];
    const text = (isOriginal ? entry.originalModel : entry.modifiedModel)?.getValue() ?? '';
    const top = pane().getVisibleRanges()[0]?.startLineNumber ?? 1;
    const offset = pane().getScrollTop() - pane().getTopForLineNumber(top);
    const left = pane().getScrollLeft();
    const cursor = pane().getPosition();
    return (areGapsThere) => {
        const newest = pane().getModel().getValue();
        if (cursor) {
            moveCursor(pane(), { lineNumber: lineAfter(text, newest, cursor.lineNumber), column: cursor.column });
        }
        pane().setScrollLeft(left);
        pane().setScrollTop(pane().getTopForLineNumber(lineAfter(text, newest, top)) + offset);
        // Monaco moves the other side only when this one scrolls, and it was at its place before the gaps came.
        if (areGapsThere && other().getScrollTop() !== pane().getScrollTop()) {
            other().setScrollTop(pane().getScrollTop());
        }
        return cursor ? lineAfter(text, newest, cursor.lineNumber) : 0;
    };
}

function isTextSelected(entry) {
    return [entry.editor.getOriginalEditor(), entry.editor.getModifiedEditor()]
        .some((pane) => (pane.getSelections() ?? []).some((selection) => !selection.isEmpty()));
}

function stopWaitingForSelection(entry) {
    entry.selectionSubs.forEach((sub) => sub.dispose());
    entry.selectionSubs = [];
}

// Asks the page for the newer text again once nothing is selected. The page has the newest one then.
function waitForSelection(entry) {
    stopWaitingForSelection(entry);
    const look = () => {
        if (!isTextSelected(entry)) {
            stopWaitingForSelection(entry);
            entry.dotNetRef?.invokeMethodAsync('ResumeUpdateAsync').catch(() => {});
        }
    };
    entry.selectionSubs = [entry.editor.getOriginalEditor(), entry.editor.getModifiedEditor()].map((pane) => pane.onDidChangeCursorSelection(look));
}

/**
 * Shows a newer text of the file on screen, at the lines that are read.
 * @returns False when the editor does not show it: it has no document, or text is selected that would be lost. In the last case the page
 * is asked for the text again.
 */
export async function updateDiff(elementId, originalContent, modifiedContent, languageId) {
    const entry = editors.get(elementId);
    if (!entry?.modifiedModel) {
        return false;
    }

    if (entry.originalModel.getValue() === (originalContent ?? '') && entry.modifiedModel.getValue() === (modifiedContent ?? '')) {
        stopWaitingForSelection(entry);
        return true;
    }
    if (isTextSelected(entry)) {
        waitForSelection(entry);
        return false;
    }
    await setDiff(elementId, originalContent, modifiedContent, languageId, false, true);
    return editors.get(elementId) === entry;
}

export async function setDiff(elementId, originalContent, modifiedContent, languageId, revealLast, keepPlace) {
    const entry = editors.get(elementId);
    if (!entry) {
        return;
    }

    const monaco = await ensureMonacoLoaded();
    // Nobody would dispose models that are created for an editor that ended meanwhile.
    if (editors.get(elementId) !== entry) {
        return;
    }

    stopWaitingForSelection(entry);
    const resolvedLanguage = languageId || 'plaintext';
    const newOriginalModel = monaco.editor.createModel(originalContent ?? '', resolvedLanguage);
    const newModifiedModel = monaco.editor.createModel(modifiedContent ?? '', resolvedLanguage);
    const old = { ...entry };
    const goBack = keepPlace && old.modifiedModel ? readPlace(entry) : null;

    // The diff editor must be pointed at the new models before the old ones are disposed - disposing a
    // model while it's still assigned to the widget throws "TextModel got disposed before
    // DiffEditorWidget model got reset", which (being uncaught) aborts whatever cleanup runs after it.
    entry.viewModel = entry.editor.createViewModel({ original: newOriginalModel, modified: newModifiedModel });
    entry.editor.setModel(entry.viewModel);
    entry.originalModel = newOriginalModel;
    entry.modifiedModel = newModifiedModel;
    if (goBack) {
        // Now, so that nothing is seen to jump, and again when the comparison put its gaps between the lines.
        goBack(false);
        entry.navigator.revealOnNextUpdate(() => entry.navigator.startAt(goBack(true)));
    } else {
        entry.navigator.revealOnNextUpdate(revealLast ? 'last' : 'first');
    }

    disposeShown(old);
}

function showNothing(entry) {
    entry.editor.setModel(null);
    disposeShown(entry);
    entry.viewModel = entry.originalModel = entry.modifiedModel = null;
}

export function setViewMode(elementId, mode) {
    const entry = editors.get(elementId);
    if (!entry) {
        return;
    }

    const sideBySide = mode === 'side-by-side';
    entry.editor.updateOptions({ renderSideBySide: sideBySide });
    updatePaneHeadersVisibility(entry.headersRowEl, sideBySide);
}

export function setOptions(elementId, options) {
    const entry = editors.get(elementId);
    if (!entry) {
        return;
    }

    const update = {};
    if (options?.wordWrap !== undefined) {
        update.wordWrap = options.wordWrap ? 'on' : 'off';
    }
    if (options?.ignoreWhitespace !== undefined) {
        update.ignoreTrimWhitespace = options.ignoreWhitespace;
    }
    if (options?.renderSideBySide !== undefined) {
        update.renderSideBySide = options.renderSideBySide;
        updatePaneHeadersVisibility(entry.headersRowEl, options.renderSideBySide);
    }

    entry.editor.updateOptions(update);
}

export function goToNextChange(elementId, wrap) {
    return editors.get(elementId)?.navigator.next(!!wrap) ?? false;
}

export function goToPreviousChange(elementId, wrap) {
    return editors.get(elementId)?.navigator.previous(!!wrap) ?? false;
}

export function clear(elementId) {
    const entry = editors.get(elementId);
    if (!entry) {
        return;
    }

    stopWaitingForSelection(entry);
    entry.navigator.forget();
    showNothing(entry);
}

export function dispose(elementId) {
    starting.delete(elementId);
    const entry = editors.get(elementId);
    if (!entry) {
        return;
    }

    stopWaitingForSelection(entry);
    entry.dotNetRef = null;
    entry.layoutSub?.dispose();
    entry.resizeObserver?.disconnect();
    entry.navigator.dispose();
    showNothing(entry);
    entry.editor.dispose();
    editors.delete(elementId);
}
