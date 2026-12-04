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
    const reader = root.querySelector('.documents-reader');
    return !!reader && reader.style.display !== 'none';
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

export function init(root, dotNetRef) {
    if (!root) return;
    const handler = (event) => onKeyDown(root, dotNetRef, event);
    // Document level: Escape and the Alt shortcuts must work while the focus is in the rendered document.
    document.addEventListener('keydown', handler);
    states.set(root, { handler });
}

export function dispose(root) {
    const state = root ? states.get(root) : null;
    if (!state) return;
    document.removeEventListener('keydown', state.handler);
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

export function revealTreeRow(root, path) {
    if (!root) return;
    requestAnimationFrame(() => {
        const row = root.querySelector(`.documents-tree [data-tree-path="${CSS.escape(path)}"]`);
        if (row) row.scrollIntoView({ block: 'nearest' });
    });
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
