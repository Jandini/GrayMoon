/**
 * Draggable vertical splitter for two-panel layouts (Git Changes). A container with class
 * "graymoon-splitter" holds two children ("graymoon-splitter__left" / "graymoon-splitter__right")
 * and a drag handle ("graymoon-splitter__handle") between them. Left panel width is persisted in
 * localStorage per container id (and, when present, per "data-workspace-id"), mirroring
 * resizable-columns.js's storage convention.
 *
 * The saved width is a percentage, so it naturally stays proportional as the window/container is
 * resized (the "keep responsive until the user picks their own position" requirement) while a
 * user-set width always wins over the CSS default once one has been saved.
 *
 * Splitters with the same "data-width-of" have one width (the map, the review of a commit, Changes and Documents): it is kept under that
 * name in place of the id, and a drag of one reaches the others that are in the page.
 *
 * "data-min-width-percent" on the container replaces the least width, for a left panel that is narrow by nature.
 */
(function () {
    const STORAGE_PREFIX = 'graymoon-splitter-width-';
    const DEFAULT_MIN_WIDTH_PERCENT = 20;
    const MAX_WIDTH_PERCENT = 70;

    function getStorageKey(container) {
        const workspaceId = container.dataset.workspaceId;
        const baseId = container.dataset.widthOf || container.id || 'default';
        return STORAGE_PREFIX + baseId + (workspaceId ? '-workspace-' + workspaceId : '');
    }

    function clampPercent(container, percent) {
        const min = parseFloat(container.dataset.minWidthPercent) || DEFAULT_MIN_WIDTH_PERCENT;
        return Math.max(min, Math.min(MAX_WIDTH_PERCENT, percent));
    }

    function readSavedPercent(container, key) {
        try {
            const raw = localStorage.getItem(key);
            if (!raw) return null;
            const parsed = parseFloat(raw);
            if (!Number.isFinite(parsed)) return null;
            return clampPercent(container, parsed);
        } catch (_) {
            return null;
        }
    }

    /** What a percentage in the style is a part of: the width without the frame. */
    function innerWidthOf(container) {
        return container.getBoundingClientRect().width - (container.offsetWidth - container.clientWidth);
    }

    function applyWidth(left, percent) {
        left.style.setProperty('flex-basis', percent + '%', 'important');
        left.style.setProperty('width', percent + '%', 'important');
    }

    function applySavedOrDefaultWidth(container, left) {
        const key = getStorageKey(container);
        const savedPercent = readSavedPercent(container, key);
        if (savedPercent !== null) {
            applyWidth(left, savedPercent);
        } else {
            left.style.removeProperty('flex-basis');
            left.style.removeProperty('width');
        }
    }

    function initSplitter(container) {
        const left = container.querySelector('.graymoon-splitter__left');
        const handle = container.querySelector('.graymoon-splitter__handle');
        if (!left || !handle) return;

        // Re-apply whenever this is a brand-new container OR the same container was reused for a
        // different workspace (e.g. Blazor keeps the DOM node in place across SPA navigation
        // between workspaces since the markup is structurally identical). Skipping this check
        // whenever the workspace id is unchanged keeps drag-in-progress reflows from re-reading
        // localStorage on every mutation.
        const workspaceKey = container.dataset.workspaceId || '';
        if (container.dataset.splitterInit === '1' && container.dataset.splitterAppliedWorkspace === workspaceKey) {
            return;
        }
        container.dataset.splitterInit = '1';
        container.dataset.splitterAppliedWorkspace = workspaceKey;

        applySavedOrDefaultWidth(container, left);

        if (container.dataset.splitterDragBound === '1') return;
        container.dataset.splitterDragBound = '1';

        // The document outlives the splitter, so it is listened to only during a drag. The listener of the handle goes with the handle.
        function endDrag() {
            document.removeEventListener('mousemove', onMove);
            document.removeEventListener('mouseup', onUp);
            document.body.style.userSelect = '';
        }

        function onMove(e) {
            if (!container.isConnected) { endDrag(); return; } // the page was left under the hand
            const rect = container.getBoundingClientRect();
            applyWidth(left, clampPercent(container, ((e.clientX - rect.left) / innerWidthOf(container)) * 100));
        }

        function onUp() {
            endDrag();
            if (!container.isConnected) return;
            try {
                // What is shown, which the least width of the stylesheet can make wider than the hand asked for. The dragged one gets it too,
                // or it would be narrower than the others once the window is wider.
                const percent = clampPercent(container, (left.getBoundingClientRect().width / innerWidthOf(container)) * 100);
                applyWidth(left, percent);
                const key = getStorageKey(container);
                if (container.dataset.widthOf) {
                    document.querySelectorAll('.graymoon-splitter').forEach(function (other) {
                        const side = other !== container && getStorageKey(other) === key ? other.querySelector('.graymoon-splitter__left') : null;
                        if (side) applyWidth(side, clampPercent(other, percent));
                    });
                }
                localStorage.setItem(key, String(percent));
            } catch (_) { /* ignore */ }
        }

        handle.addEventListener('mousedown', function (e) {
            endDrag(); // a button that was let go outside of the window was not heard
            document.addEventListener('mousemove', onMove);
            document.addEventListener('mouseup', onUp);
            document.body.style.userSelect = 'none';
            e.preventDefault();
        });
    }

    function clearCommitMessageInlineSizing() {
        document.querySelectorAll('.git-changes-workspace-commit__message').forEach((el) => {
            el.style.removeProperty('height');
            el.style.removeProperty('overflow-y');
        });
    }

    // Ctrl/Cmd+Enter in the commit textarea clicks the one primary Commit button (Commit Staged when
    // staged files exist, otherwise Commit All), marked data-primary-commit - never the AI segments or
    // the provider menu that share its control. Capture-phase preventDefault stops the newline before
    // Blazor Server can see the key; a C# @onkeydown handler would be too late and would also
    // round-trip every keystroke.
    function initCommitMessageShortcut(el) {
        if (el.dataset.commitShortcutInit === '1') return;
        el.dataset.commitShortcutInit = '1';
        el.addEventListener('keydown', function (e) {
            if (e.repeat || !((e.ctrlKey || e.metaKey) && e.key === 'Enter')) return;
            e.preventDefault();
            const button = el.closest('.git-changes-workspace-commit')
                ?.querySelector('button[data-primary-commit]:not([disabled])');
            button?.click();
        }, true);
    }

    // The Commit control is beside a message of one line and below a longer one (git-changes.css). What counts is the whole width, not the
    // place that is left beside the control: so a box of one line never has the control below it. A new text from the server comes with a new
    // box, so the text is only measured then, while it is typed and when the width changes.
    let measure = null;

    function placeCommitControl(el) {
        const composer = el.closest('.git-changes-workspace-commit__composer');
        if (!composer || composer.clientWidth === 0) return;
        const style = window.getComputedStyle(el);
        measure = measure || document.createElement('canvas').getContext('2d');
        measure.font = style.font;
        const room = composer.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
        composer.toggleAttribute('data-message-long', el.value.includes('\n') || measure.measureText(el.value).width > room);
    }

    function initCommitControlPlace(el) {
        if (el.dataset.commitPlaceInit === '1') return;
        el.dataset.commitPlaceInit = '1';
        el.addEventListener('input', function () { placeCommitControl(el); });
        const observer = new ResizeObserver(function () {
            if (el.isConnected) placeCommitControl(el);
            else observer.disconnect();
        });
        observer.observe(el.closest('.git-changes-workspace-commit__composer'));
        placeCommitControl(el);
    }

    function initAll() {
        document.querySelectorAll('.graymoon-splitter').forEach(initSplitter);
        clearCommitMessageInlineSizing();
        document.querySelectorAll('.git-changes-workspace-commit__message').forEach(initCommitMessageShortcut);
        document.querySelectorAll('.git-changes-workspace-commit__message').forEach(initCommitControlPlace);
    }

    document.addEventListener('DOMContentLoaded', initAll);
    initAll();

    const observer = new MutationObserver(initAll);
    observer.observe(document.body, { childList: true, subtree: true });
})();

/*
 * Esc on the Changes page, one listener at a time: it restores the file tree of the working changes when review-expand has hidden it, and it goes back from
 * the review of a commit and gives the page header back while the map has the whole page.
 */
(function () {
    let handler = null;

    window.graymoonGitChangesBindDiffReviewEscape = function (dotNetRef) {
        window.graymoonGitChangesUnbindDiffReviewEscape();
        handler = function (e) {
            if (e.key !== 'Escape' || e.repeat) {
                return;
            }
            // Mermaid lightbox, markdown Find, and Bootstrap dialogs own Escape first.
            if (document.getElementById('gm-mermaid-lightbox')) {
                return;
            }
            const findWidget = document.querySelector('.markdown-find-widget:not([hidden])');
            if (findWidget && findWidget.getClientRects().length > 0) {
                return;
            }
            if (document.querySelector('.modal.show')) {
                return;
            }
            const target = e.target;
            if (target && typeof target.closest === 'function'
                && target.closest('textarea, input:not([type="checkbox"]):not([type="radio"]), select, [contenteditable="true"]')) {
                return;
            }
            e.preventDefault();
            e.stopPropagation();
            dotNetRef.invokeMethodAsync('CollapseDiffReviewFromEscapeAsync');
        };
        document.addEventListener('keydown', handler, true);
    };

    // What the App lays over the page: dialogs, menus, the overlay of a job. A closed one can stay in the page, hidden by its style.
    const OVER_THE_PAGE = '.modal.show, [aria-modal="true"], dialog[open], .loading-overlay.show, .dropdown-menu.show, [role="menu"], .markdown-find-widget:not([hidden])';

    function firstVisible(selector) {
        return Array.from(document.querySelectorAll(selector)).find(function (one) {
            return one.getClientRects().length > 0 && window.getComputedStyle(one).visibility === 'visible';
        });
    }

    function within(e, selector) {
        return e.target && typeof e.target.closest === 'function' ? e.target.closest(selector) : null;
    }

    function editorOf(widget) {
        return widget && window.monaco ? window.monaco.editor.getEditors().find(function (one) {
            const node = one.getDomNode();
            return node && node.contains(widget);
        }) : undefined;
    }

    /**
     * Heard last, from anywhere in the page, and at the window, because the map hears its keys at the document and came there before or after this: a widget of the editor, the find box of a document, a diagram in full size, an open menu and a drag in the map take the key for
     * themselves and stop it or mark it as used. The dialogs do not, so the page is asked for them. The text area of the editor marks
     * every Escape, used or not; what a command of the editor used is stopped, so one that comes from there was not used. The other parts of the editor mark
     * only what they used. A field in which a text is being composed uses the key, and the search box while it has a text to clear.
     */
    window.graymoonGitChangesBindReviewEscape = function (dotNetRef) {
        window.graymoonGitChangesUnbindDiffReviewEscape();
        handler = function (e) {
            if (e.key !== 'Escape' || e.repeat || (e.defaultPrevented && !within(e, '.git-diff-viewer textarea')) || e.isComposing || e.keyCode === 229 || e.ctrlKey || e.altKey || e.shiftKey || e.metaKey) {
                return;
            }
            const search = within(e, '.filter-search-input');
            if (firstVisible(OVER_THE_PAGE) || within(e, 'select') || (search && search.value !== '')) {
                return;
            }
            e.preventDefault();
            // The find box of the editor hears the key only while the focus is in its own side of the diff.
            const editor = editorOf(firstVisible('.monaco-editor .find-widget.visible'));
            if (editor) {
                editor.trigger('graymoon', 'closeFindWidget', null);
                return;
            }
            dotNetRef.invokeMethodAsync('BackFromEscapeAsync');
        };
        window.addEventListener('keydown', handler);
    };

    window.graymoonGitChangesUnbindDiffReviewEscape = function () {
        if (handler) {
            document.removeEventListener('keydown', handler, true);
            window.removeEventListener('keydown', handler);
            handler = null;
        }
    };
})();