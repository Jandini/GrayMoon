/**
 * Positions WorkspaceRepositories header action menus with position:fixed so they
 * do not expand article.content scrollable overflow (overflow-x:hidden forces
 * overflow-y:auto on that scrollport). Scoped to .workspace-repository-actions-menu, and to
 * the folder list and tooltip of the feature selector's tool buttons for the same reason.
 */
(function () {
    const HEADER_SEL = '.workspace-repos-header';
    const MENU_SEL = '.workspace-repository-actions-menu';
    const TOOL_LAYER_SEL = '.workspace-feature-selector__tool-menu, .workspace-feature-selector__tool-hint';
    const GAP = 2;
    const MARGIN = 8;

    function positionMenu(menu) {
        const group = menu.closest('.btn-group');
        if (!group) return;

        const anchor = group.getBoundingClientRect();
        const menuHeight = menu.offsetHeight || 0;
        // The feature menu sizes to its own items (and at least the context button).
        // It must not track the tool buttons, which change width while the menu is open.
        let minWidth = Math.max(menu.offsetWidth || 0, anchor.width);
        if (menu.classList.contains('workspace-feature-selector__menu')) {
            menu.style.minWidth = '0px';
            const contentWidth = menu.offsetWidth || 0;
            const trigger = group.querySelector('.workspace-feature-selector__trigger');
            const triggerWidth = trigger ? trigger.getBoundingClientRect().width : 0;
            minWidth = Math.max(contentWidth, triggerWidth);
        }
        menu.style.minWidth = minWidth + 'px';

        let top = anchor.bottom + GAP;
        if (top + menuHeight > window.innerHeight - MARGIN && anchor.top - menuHeight - GAP >= MARGIN) {
            top = anchor.top - menuHeight - GAP;
        }
        menu.style.top = top + 'px';

        if (menu.classList.contains('branch-menu-list-end')) {
            menu.style.left = 'auto';
            menu.style.right = (window.innerWidth - anchor.right) + 'px';
            return;
        }

        menu.style.right = 'auto';
        let left = anchor.left;
        const maxLeft = window.innerWidth - minWidth - MARGIN;
        if (left > maxLeft) left = Math.max(MARGIN, maxLeft);
        if (left < MARGIN) left = MARGIN;
        menu.style.left = left + 'px';
    }

    function positionOpenMenus() {
        document.querySelectorAll(HEADER_SEL + ' ' + MENU_SEL).forEach(positionMenu);
    }

    let observedHeader = null;
    const observer = new MutationObserver(function () {
        requestAnimationFrame(positionOpenMenus);
    });

    function ensureObserver() {
        const header = document.querySelector(HEADER_SEL);
        if (!header) return;
        if (observedHeader === header) return;
        if (observedHeader) observer.disconnect();
        observedHeader = header;
        observer.observe(header, { childList: true, subtree: true });
    }

    document.addEventListener('click', function () {
        ensureObserver();
        requestAnimationFrame(positionOpenMenus);
    }, true);

    window.addEventListener('resize', positionOpenMenus);

    // Tool button layers open on hover, not on a click, and only one is open at a time.
    let observedButton = null;
    const buttonObserver = new ResizeObserver(positionToolLayer);

    // The fit script can hide the button of an open layer and show it again.
    function observeButton(button) {
        if (observedButton === button) return;
        buttonObserver.disconnect();
        observedButton = button;
        if (button) buttonObserver.observe(button);
    }

    function positionToolLayer() {
        const layer = document.querySelector(TOOL_LAYER_SEL);
        const button = layer ? layer.parentElement.querySelector('button') : null;
        observeButton(button);
        if (!button) return;

        const anchor = button.getBoundingClientRect();
        if (anchor.width === 0) return;

        const viewWidth = document.documentElement.clientWidth;
        const viewHeight = document.documentElement.clientHeight;
        // The sidebar covers the layer, so the layer stays inside the content area.
        const minLeft = document.querySelector('article.content').getBoundingClientRect().left + MARGIN;
        let top = anchor.bottom;
        let left = anchor.left;
        if (layer.classList.contains('workspace-feature-selector__tool-menu')) {
            // Height first: the list is wider when it has a scrollbar.
            const space = Math.max(0, viewHeight - anchor.bottom - MARGIN);
            layer.style.maxHeight = Math.min(viewHeight / 3, space) + 'px';
            layer.style.maxWidth = (viewWidth - MARGIN - minLeft) + 'px';
            // One pixel over the button, so the pointer never leaves both on its way to the list.
            top -= 1;
        } else {
            left += (anchor.width - layer.offsetWidth) / 2;
        }

        const maxLeft = viewWidth - MARGIN - layer.getBoundingClientRect().width;
        layer.style.top = top + 'px';
        layer.style.left = Math.max(minLeft, Math.min(left, maxLeft)) + 'px';
    }

    // Not in requestAnimationFrame: the layer must be in place before its first paint.
    new MutationObserver(positionToolLayer).observe(document.body, { childList: true, subtree: true });
    document.addEventListener('scroll', positionToolLayer, true);
    window.addEventListener('resize', positionToolLayer);
})();
