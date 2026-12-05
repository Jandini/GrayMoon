// Browser side of the Documents page: keyboard movement in the grid, the page shortcuts, focus return and the
// stored view preference. Everything is scoped to the page element that init() receives.

const states = new WeakMap();

const ROW = '.documents-grid__row';
const SEARCH_ID = 'workspace-documents-search';

function isTyping(target) {
    if (!(target instanceof HTMLElement)) return false;
    const tag = target.tagName;
    return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || target.isContentEditable;
}

function isReading(root) {
    return root.classList.contains('documents-page--reading');
}

// Rows are virtualized: the neighbour may not be rendered yet. Scroll by one row and look again on the next frame.
function moveRowFocus(row, step, attempt) {
    let next = step > 0 ? row.nextElementSibling : row.previousElementSibling;
    while (next && !next.matches(ROW)) {
        next = step > 0 ? next.nextElementSibling : next.previousElementSibling;
    }
    if (next) {
        next.focus({ preventScroll: true });
        next.scrollIntoView({ block: 'nearest' });
        return;
    }
    const body = row.closest('.documents-grid__body');
    if (!body || attempt >= 3) return;
    body.scrollBy(0, step * row.offsetHeight * 4);
    requestAnimationFrame(() => {
        if (row.isConnected) moveRowFocus(row, step, attempt + 1);
    });
}

function onKeyDown(root, dotNetRef, event) {
    const target = event.target;

    // Back and Forward along the documents read, from the list and from a document alike.
    if (event.altKey && (event.key === 'ArrowLeft' || event.key === 'ArrowRight')) {
        event.preventDefault();
        dotNetRef.invokeMethodAsync('OnShortcutAsync', event.key === 'ArrowLeft' ? 'back' : 'forward');
        return;
    }

    // "/" goes to the search box from anywhere on the page, as in most document tools. Typing there while a
    // document is open shows the list.
    if (event.key === '/' && !isTyping(target) && !event.ctrlKey && !event.altKey && !event.metaKey) {
        const search = document.getElementById(SEARCH_ID);
        if (search && !search.disabled) {
            event.preventDefault();
            search.focus();
            search.select();
        }
        return;
    }

    if (isReading(root)) {
        if (event.key === 'Escape' && !isTyping(target)) {
            event.preventDefault();
            dotNetRef.invokeMethodAsync('OnShortcutAsync', 'return');
        } else if (event.altKey && event.key === 'ArrowUp') {
            event.preventDefault();
            dotNetRef.invokeMethodAsync('OnShortcutAsync', 'previous');
        } else if (event.altKey && event.key === 'ArrowDown') {
            event.preventDefault();
            dotNetRef.invokeMethodAsync('OnShortcutAsync', 'next');
        }
        return;
    }

    const row = target instanceof HTMLElement ? target.closest(ROW) : null;
    if (!row) return;

    switch (event.key) {
        case 'ArrowDown':
            event.preventDefault();
            moveRowFocus(row, 1, 0);
            break;
        case 'ArrowUp':
            event.preventDefault();
            if (!row.previousElementSibling || !row.previousElementSibling.matches(ROW)) {
                const body = row.closest('.documents-grid__body');
                if (body && body.scrollTop === 0) {
                    const search = document.getElementById(SEARCH_ID);
                    if (search) search.focus();
                    break;
                }
            }
            moveRowFocus(row, -1, 0);
            break;
        case 'Enter':
        case ' ':
            event.preventDefault();
            row.click();
            break;
        default:
            break;
    }
}

// ---- Outline: the heading the reader is at ----
// The mark is a class this script sets on the outline button. The server renders the buttons with a class that
// never changes, so a render does not take the mark away; a new document renders new buttons and is marked anew.

const OUTLINE_ITEM = '.documents-reader__outline-item[data-heading-id]';
const OUTLINE_CURRENT = 'documents-reader__outline-item--current';
// A heading counts as reached a little before it touches the top edge of the pane.
const OUTLINE_REACHED_PX = 72;

function currentOutlineItem(root) {
    const viewer = root.querySelector('.documents-reader__viewer .markdown-diff-viewer');
    const items = root.querySelectorAll(OUTLINE_ITEM);
    if (!viewer || items.length === 0 || viewer.getClientRects().length === 0) return null;

    const top = viewer.getBoundingClientRect().top;
    // At the end of the document the last headings can not reach the top: the last one found is the place.
    const atEnd = viewer.scrollTop > 0 && viewer.scrollTop + viewer.clientHeight >= viewer.scrollHeight - 2;
    let current = null;
    for (const item of items) {
        const heading = viewer.querySelector(`[id="${CSS.escape(item.dataset.headingId)}"]`);
        if (!heading) continue;
        if (!atEnd && heading.getBoundingClientRect().top - top > OUTLINE_REACHED_PX) break;
        current = item;
    }

    return current;
}

function syncOutline(root) {
    const current = currentOutlineItem(root);
    const marked = root.querySelector('.' + OUTLINE_CURRENT);
    if (marked === current) return;
    if (marked) {
        marked.classList.remove(OUTLINE_CURRENT);
        marked.removeAttribute('aria-current');
    }
    if (current) {
        current.classList.add(OUTLINE_CURRENT);
        current.setAttribute('aria-current', 'location');
        // A long outline follows the document.
        current.scrollIntoView({ block: 'nearest' });
    }
}

function scheduleOutlineSync(root, state) {
    if (state.outlineFrame) return;
    state.outlineFrame = requestAnimationFrame(() => {
        state.outlineFrame = 0;
        syncOutline(root);
    });
}

// ---- Outline: its width ----
// The width is a variable on the page element, which the server never restyles, so it outlives every render of
// the outline. It is stored in the browser.

const OUTLINE_WIDTH_KEY = 'graymoon.documents.outline-width';
const OUTLINE_WIDTH_VARIABLE = '--documents-outline-width';
const OUTLINE_MIN_PX = 160;
const OUTLINE_MAX_SHARE = 0.6;

function applyStoredOutlineWidth(root) {
    try {
        const stored = parseFloat(window.localStorage.getItem(OUTLINE_WIDTH_KEY) || '');
        if (Number.isFinite(stored) && stored >= OUTLINE_MIN_PX) {
            root.style.setProperty(OUTLINE_WIDTH_VARIABLE, stored + 'px');
        }
    } catch {
        /* storage unavailable: the default width is used */
    }
}

function bindOutlineResize(root, state) {
    let body = null;

    state.outlineDown = (event) => {
        const handle = event.target instanceof Element ? event.target.closest('.documents-reader__outline-handle') : null;
        if (!handle || event.button !== 0) return;
        body = handle.parentElement;
        document.body.style.userSelect = 'none';
        event.preventDefault();
    };
    state.outlineMove = (event) => {
        if (!body) return;
        const rect = body.getBoundingClientRect();
        const width = Math.max(OUTLINE_MIN_PX, Math.min(rect.width * OUTLINE_MAX_SHARE, rect.right - event.clientX));
        root.style.setProperty(OUTLINE_WIDTH_VARIABLE, Math.round(width) + 'px');
    };
    state.outlineUp = () => {
        if (!body) return;
        body = null;
        document.body.style.userSelect = '';
        try {
            const width = parseFloat(root.style.getPropertyValue(OUTLINE_WIDTH_VARIABLE));
            if (Number.isFinite(width)) window.localStorage.setItem(OUTLINE_WIDTH_KEY, String(width));
        } catch {
            /* storage unavailable: the width lasts until the page is left */
        }
    };

    root.addEventListener('mousedown', state.outlineDown);
    document.addEventListener('mousemove', state.outlineMove);
    document.addEventListener('mouseup', state.outlineUp);
}

function unbindOutlineResize(root, state) {
    root.removeEventListener('mousedown', state.outlineDown);
    document.removeEventListener('mousemove', state.outlineMove);
    document.removeEventListener('mouseup', state.outlineUp);
    document.body.style.userSelect = '';
}

export function init(root, dotNetRef) {
    if (!root) return;
    const handler = (event) => onKeyDown(root, dotNetRef, event);
    // Document level: Escape and the Alt shortcuts must work while the focus is in the rendered document.
    document.addEventListener('keydown', handler);

    const state = { handler, outlineFrame: 0 };
    applyStoredOutlineWidth(root);
    bindOutlineResize(root, state);
    // Scroll does not bubble: capture it for the document pane, wherever it is rendered inside the page.
    state.scrollHandler = (event) => {
        if (event.target instanceof Element && event.target.classList.contains('markdown-diff-viewer')) {
            scheduleOutlineSync(root, state);
        }
    };
    root.addEventListener('scroll', state.scrollHandler, true);
    // A new document, diagrams that finish drawing, the outline shown or hidden: the place is worked out again.
    state.observer = new MutationObserver(() => scheduleOutlineSync(root, state));
    state.observer.observe(root, { childList: true, subtree: true });
    states.set(root, state);
}

export function dispose(root) {
    const state = root ? states.get(root) : null;
    if (!state) return;
    document.removeEventListener('keydown', state.handler);
    root.removeEventListener('scroll', state.scrollHandler, true);
    unbindOutlineResize(root, state);
    state.observer.disconnect();
    if (state.outlineFrame) cancelAnimationFrame(state.outlineFrame);
    states.delete(root);
}

export function focusFirstRow(root) {
    const row = root ? root.querySelector(ROW) : null;
    if (row) row.focus({ preventScroll: true });
}

// The grid was only hidden while a document was read, so the row is still rendered where the user left it.
export function focusRow(root, path) {
    if (!root) return;
    requestAnimationFrame(() => {
        const row = root.querySelector(`${ROW}[data-doc-path="${CSS.escape(path)}"]`);
        if (row) {
            row.focus({ preventScroll: true });
            row.scrollIntoView({ block: 'nearest' });
        } else {
            const body = root.querySelector('.documents-grid__body');
            const first = body ? body.querySelector(ROW) : null;
            if (first) first.focus({ preventScroll: true });
        }
    });
}

// The tree rows are virtualized, so the row may not be rendered and cannot be looked up: the tree is scrolled to
// where the row is, from its index and the fixed row height. The call arrives before the tree has rendered its
// new rows (or, when the tree was just shown, before it exists), so it waits a few frames for the tree to be as
// high as its rows. toTop puts the row at the top of the panel; the browser stops at the end of the list.
const TREE_REVEAL_FRAMES = 40;
const treeReveals = new WeakMap();

export function revealTreeRow(root, index, rowCount, rowHeight, toTop) {
    if (!root || index < 0) return;
    const request = {};
    // A newer request replaces one that is still waiting.
    treeReveals.set(root, request);
    let frames = 0;
    const step = () => {
        if (treeReveals.get(root) !== request || !root.isConnected) return;
        const tree = root.querySelector('.documents-tree');
        if ((!tree || tree.scrollHeight < rowCount * rowHeight) && ++frames < TREE_REVEAL_FRAMES) {
            requestAnimationFrame(step);
            return;
        }
        treeReveals.delete(root);
        if (!tree) return;
        const top = index * rowHeight;
        if (toTop || top < tree.scrollTop) {
            tree.scrollTop = top;
        } else if (top + rowHeight > tree.scrollTop + tree.clientHeight) {
            tree.scrollTop = top + rowHeight - tree.clientHeight;
        }
    };
    requestAnimationFrame(step);
}

export async function copyText(text) {
    try {
        await navigator.clipboard.writeText(text);
    } catch {
        // Clipboard access can be refused (no focus, no permission); there is nothing to fall back to.
    }
}

export function readPreference(key) {
    try {
        return window.localStorage.getItem(key);
    } catch {
        return null;
    }
}

export function writePreference(key, value) {
    try {
        window.localStorage.setItem(key, value);
    } catch {
        // Storage can be full or switched off; the preference then lasts for this page only.
    }
}
