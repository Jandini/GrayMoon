/**
 * Keeps the workspace name in the top bar clear of the controls on the right. The name is centered on the
 * whole window (MainLayout.razor.css), so CSS alone cannot tell when it reaches them:
 *  - The name never runs under the Worker badge: the title strip gets equal padding on both sides, so the
 *    name stays centered and ends with an ellipsis before the badge.
 *  - The GitHub icon and version are hidden while the name would overlap them, and come back when it fits.
 *    They are hidden with visibility (header-version--hidden), so they keep their place and the badge
 *    does not move; the name's width never depends on them, so hiding them cannot start a resize loop.
 */
(function () {
    const ROW = '.top-row-main';
    const STRIP = '.top-row-workspace-title';
    const TITLE = '.top-row-workspace-title__text';
    const TRAILING = '.top-row-main-trailing';
    const VERSION = '.header-version';
    const HIDDEN = 'header-version--hidden';
    const GAP = 12;

    const resizeObserver = new ResizeObserver(schedule);
    let observedRow = null;
    let rowObserver = null;
    let scheduled = false;

    function schedule() {
        if (scheduled) return;
        scheduled = true;
        requestAnimationFrame(function () {
            scheduled = false;
            fit();
        });
    }

    function setPadding(strip, px) {
        const value = px > 0 ? Math.ceil(px) + 'px' : '';
        if (strip.style.paddingInline !== value)
            strip.style.paddingInline = value;
    }

    function setVersionHidden(version, hidden) {
        if (version.classList.contains(HIDDEN) !== hidden)
            version.classList.toggle(HIDDEN, hidden);
    }

    // Left edge of the trailing controls other than the GitHub icon and version (the Worker badge).
    function badgeLeft(trailing, version) {
        let left = Infinity;
        for (let i = 0; i < trailing.children.length; i++) {
            const child = trailing.children[i];
            if (child === version)
                continue;
            const rect = child.getBoundingClientRect();
            if (rect.width > 0)
                left = Math.min(left, rect.left);
        }
        return left === Infinity ? trailing.getBoundingClientRect().right : left;
    }

    function watch(row) {
        if (observedRow === row)
            return;
        if (rowObserver)
            rowObserver.disconnect();
        resizeObserver.disconnect();
        observedRow = row;
        resizeObserver.observe(row);
        const trailing = row.querySelector(TRAILING);
        if (trailing)
            resizeObserver.observe(trailing);
        // The name changes when another workspace opens; the badge changes with the Worker state.
        rowObserver = new MutationObserver(function (mutations) {
            for (let i = 0; i < mutations.length; i++) {
                const m = mutations[i];
                if (m.type === 'attributes' && m.target.matches && (m.target.matches(STRIP) || m.target.matches(VERSION)))
                    continue; // our own writes
                schedule();
                return;
            }
        });
        rowObserver.observe(row, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ['class', 'style'] });
    }

    function fit() {
        const row = document.querySelector(ROW);
        if (!row)
            return;
        watch(row);

        const strip = row.querySelector(STRIP);
        const trailing = row.querySelector(TRAILING);
        const version = trailing ? trailing.querySelector(VERSION) : null;
        if (!strip || !trailing)
            return;

        const stripRect = strip.getBoundingClientRect();
        if (stripRect.width <= 0)
            return; // top bar hidden

        const title = strip.querySelector(TITLE);
        if (!title) {
            setPadding(strip, 0);
            if (version)
                setVersionHidden(version, false);
            return;
        }

        const reserved = stripRect.right - (badgeLeft(trailing, version) - GAP);
        setPadding(strip, Math.min(reserved, stripRect.width / 2));

        if (version) {
            const titleRect = title.getBoundingClientRect();
            const versionRect = version.getBoundingClientRect();
            setVersionHidden(version, titleRect.width > 0 && titleRect.right > versionRect.left - GAP);
        }
    }

    function start() {
        window.addEventListener('resize', schedule);
        new MutationObserver(function () {
            if (document.querySelector(ROW) !== observedRow)
                schedule();
        }).observe(document.body, { childList: true, subtree: true });
        if (window.Blazor && typeof window.Blazor.addEventListener === 'function')
            window.Blazor.addEventListener('enhancedload', schedule);
        if (document.fonts && document.fonts.ready)
            document.fonts.ready.then(schedule);
        fit();
    }

    if (document.body)
        start();
    else
        document.addEventListener('DOMContentLoaded', start);
})();
