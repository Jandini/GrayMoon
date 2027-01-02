// Rendered markdown preview host for Git Changes. Uses the same co-located .razor.js +
// IJSObjectReference pattern as GitDiffViewer so each instance can be set/cleared/disposed
// independently. Mermaid is lazy-loaded from /mermaid/mermaid.min.js on first diagram.

const viewers = new Map();
let mermaidReadyPromise = null;

// Document zoom: Ctrl+wheel (and Ctrl +/-/0 with focus in the preview) scales only the rendered
// document, not the page. One level for every preview in this browser tab, kept in sessionStorage
// so it survives a page reload (F5); the reset icon in the preview chrome and Ctrl+0 go back to 100%.
const PREVIEW_ZOOM_STORAGE_KEY = 'graymoon.git-changes.md-preview-zoom';
const PREVIEW_ZOOM_MIN = 0.5;
const PREVIEW_ZOOM_MAX = 3;
const PREVIEW_ZOOM_STEP = 1.1;
const MERMAID_REFIT_EVENT = 'gm-mermaid-refit';
let previewZoom = null;

function clampPreviewZoom(value) {
    if (!Number.isFinite(value) || value <= 0) {
        return 1;
    }

    const clamped = Math.min(PREVIEW_ZOOM_MAX, Math.max(PREVIEW_ZOOM_MIN, value));
    // Snap to 100% when a wheel step lands next to it, so zooming in and back out ends at exactly 1.
    return Math.abs(clamped - 1) < 0.03 ? 1 : Math.round(clamped * 100) / 100;
}

function getPreviewZoom() {
    if (previewZoom === null) {
        previewZoom = 1;
        try {
            const stored = parseFloat(window.sessionStorage.getItem(PREVIEW_ZOOM_STORAGE_KEY) || '');
            if (Number.isFinite(stored)) {
                previewZoom = clampPreviewZoom(stored);
            }
        } catch {
            /* storage unavailable - zoom still works, it is just not remembered */
        }
    }

    return previewZoom;
}

function applyPreviewZoom(entry) {
    const zoom = getPreviewZoom();
    const el = entry.el;
    // Keep the reading position: the text re-wraps, so restore the same relative offset.
    const ratio = el.scrollHeight > 0 ? el.scrollTop / el.scrollHeight : 0;
    el.style.zoom = zoom === 1 ? '' : String(zoom);
    for (const frame of el.querySelectorAll('.mermaid-panzoom')) {
        sizeMermaidFrame(frame);
        frame.dispatchEvent(new Event(MERMAID_REFIT_EVENT));
    }
    el.scrollTop = ratio * el.scrollHeight;
}

function setPreviewZoom(value) {
    const next = clampPreviewZoom(value);
    if (next === getPreviewZoom()) {
        return;
    }

    previewZoom = next;
    try {
        window.sessionStorage.setItem(PREVIEW_ZOOM_STORAGE_KEY, String(next));
    } catch {
        /* ignore - see getPreviewZoom */
    }

    for (const entry of viewers.values()) {
        applyPreviewZoom(entry);
    }
}

function onPreviewWheel(e) {
    // Chromium reports a touchpad pinch as Ctrl+wheel too. Without preventDefault the browser
    // (or WebView2) zooms the whole page.
    if (!e.ctrlKey || e.altKey || e.deltaY === 0) {
        return;
    }

    e.preventDefault();
    setPreviewZoom(getPreviewZoom() * (e.deltaY < 0 ? PREVIEW_ZOOM_STEP : 1 / PREVIEW_ZOOM_STEP));
}

const MERMAID_CONFIG = {
    startOnLoad: false,
    theme: 'dark',
    securityLevel: 'strict',
    // Otherwise parse failures inject Mermaid's bomb SVG into document.body
    // and leave it there after we catch and show our own caption.
    suppressErrorRendering: true,
};

function configureMermaid(api) {
    api.initialize({ ...MERMAID_CONFIG });
}

function ensureMermaidLoaded() {
    const existingApi = resolveMermaidApi();
    if (existingApi) {
        try {
            configureMermaid(existingApi);
        } catch {
            /* ignore - keep using whatever config is already active */
        }
        return Promise.resolve(existingApi);
    }

    if (mermaidReadyPromise) {
        return mermaidReadyPromise;
    }

    mermaidReadyPromise = new Promise((resolve, reject) => {
        const finishOk = (api) => {
            try {
                configureMermaid(api);
            } catch (err) {
                mermaidReadyPromise = null;
                reject(err);
                return;
            }
            window.mermaid = api;
            resolve(api);
        };

        const finishErr = (err) => {
            mermaidReadyPromise = null;
            reject(err instanceof Error ? err : new Error(String(err)));
        };

        const existing = document.querySelector('script[data-graymoon-mermaid]');
        if (existing) {
            const api = resolveMermaidApi();
            if (api) {
                finishOk(api);
                return;
            }
            // Prior tag present but API missing - remove and retry a fresh load.
            existing.remove();
        }

        // Monaco registers an AMD `define`. Some Mermaid bundles mis-detect it and never
        // assign window.mermaid. Hide AMD only while this classic script evaluates.
        const previousDefine = Object.getOwnPropertyDescriptor(window, 'define');
        const hideAmd = () => {
            try {
                Object.defineProperty(window, 'define', {
                    configurable: true,
                    writable: true,
                    value: undefined,
                });
            } catch {
                try { window.define = undefined; } catch { /* ignore */ }
            }
        };
        const restoreAmd = () => {
            try {
                if (previousDefine) {
                    Object.defineProperty(window, 'define', previousDefine);
                } else {
                    delete window.define;
                }
            } catch {
                /* ignore */
            }
        };

        hideAmd();

        const script = document.createElement('script');
        // Root-absolute so Blazor routes like /workspaces/1/changes do not resolve to
        // /workspaces/1/mermaid/... (base href="/" also helps; absolute is unambiguous).
        // The vendored bundle carries one local patch (label wrapping on fractional display
        // scaling); see MermaidBundleWrapPatchTests before replacing the file.
        script.src = '/mermaid/mermaid.min.js';
        script.async = true;
        script.dataset.graymoonMermaid = '1';
        script.onload = () => {
            restoreAmd();
            const api = resolveMermaidApi();
            if (!api) {
                finishErr(new Error('mermaid.js loaded but window.mermaid is missing'));
                return;
            }
            finishOk(api);
        };
        script.onerror = () => {
            restoreAmd();
            finishErr(new Error('Failed to load mermaid.js'));
        };
        document.head.appendChild(script);
    });

    return mermaidReadyPromise;
}

function resolveMermaidApi() {
    if (window.mermaid && typeof window.mermaid.initialize === 'function' && typeof window.mermaid.render === 'function') {
        return window.mermaid;
    }

    const bundled = globalThis.__esbuild_esm_mermaid_nm?.mermaid;
    if (!bundled) {
        return null;
    }

    const api = bundled.default && typeof bundled.default.initialize === 'function'
        ? bundled.default
        : (typeof bundled.initialize === 'function' ? bundled : null);

    if (api) {
        window.mermaid = api;
    }

    return api;
}

/** Mermaid.render creates temporary #id / #d{id} nodes; remove leftovers after render returns.
 * Must run before assigning the returned SVG into the page - that SVG reuses the same id. */
function cleanupMermaidScratch(id) {
    if (!id) {
        return;
    }
    try {
        document.getElementById(id)?.remove();
        document.getElementById(`d${id}`)?.remove();
    } catch {
        /* ignore */
    }
}

function collectChangeNodes(root) {
    return Array.from(root.querySelectorAll('ins, del'));
}

function flashChange(node) {
    node.classList.add('markdown-diff-change-flash');
    window.setTimeout(() => node.classList.remove('markdown-diff-change-flash'), 900);
}

function attachPanZoom(container, content, options = {}) {
    let scale = 1;
    let translateX = 0;
    let translateY = 0;
    let isPanning = false;
    let startX = 0;
    let startY = 0;
    const minScale = 0.25;
    const maxScale = 8;
    // directInteract: lightbox mode - wheel zooms and drag pans without Alt.
    const {
        onExpand = null,
        onClose = null,
        showExpand = true,
        host = null,
        directInteract = false,
        onLink = null,
    } = options;
    // A press that starts a pan captures the pointer, so the browser sends no click to a link under it.
    let panAnchor = null;
    let panMoved = false;
    let panDownX = 0;
    let panDownY = 0;
    let suppressClick = false;
    const diagramHost = host || content.querySelector('.mermaid') || content;

    const apply = () => {
        content.style.transform = `translate(${translateX}px, ${translateY}px) scale(${scale})`;
    };

    const clearTextSelection = () => {
        const sel = window.getSelection?.();
        if (sel && sel.rangeCount > 0) {
            sel.removeAllRanges();
        }
    };

    const fit = () => {
        fitSvgToContainer(container, diagramHost);
        scale = 1;
        translateX = 0;
        translateY = 0;
        apply();
    };

    // Pointer coordinates are viewport pixels; translate() runs in the container's own pixels,
    // which differ while the document zoom is not 100%.
    const localScale = () => {
        const width = container.offsetWidth;
        return width > 0 ? container.getBoundingClientRect().width / width || 1 : 1;
    };

    const zoomBy = (factor, clientX, clientY) => {
        const rect = container.getBoundingClientRect();
        const local = localScale();
        const cx = ((clientX ?? (rect.left + rect.width / 2)) - rect.left) / local;
        const cy = ((clientY ?? (rect.top + rect.height / 2)) - rect.top) / local;
        const prev = scale;
        scale = Math.min(maxScale, Math.max(minScale, scale * factor));
        translateX = cx - (cx - translateX) * (scale / prev);
        translateY = cy - (cy - translateY) * (scale / prev);
        apply();
    };

    const controls = document.createElement('div');
    controls.className = 'mermaid-panzoom-controls';
    const expandBtn = showExpand
        ? '<button type="button" class="mermaid-panzoom-btn" data-act="expand" title="Expand diagram" aria-label="Expand diagram"><i class="bi bi-arrows-fullscreen" aria-hidden="true"></i></button>'
        : '';
    controls.innerHTML =
        '<button type="button" class="mermaid-panzoom-btn" data-act="in" title="Zoom in" aria-label="Zoom in"><i class="bi bi-zoom-in" aria-hidden="true"></i></button>' +
        '<button type="button" class="mermaid-panzoom-btn" data-act="out" title="Zoom out" aria-label="Zoom out"><i class="bi bi-zoom-out" aria-hidden="true"></i></button>' +
        '<button type="button" class="mermaid-panzoom-btn" data-act="reset" title="Reset view" aria-label="Reset view"><i class="bi bi-arrow-counterclockwise" aria-hidden="true"></i></button>' +
        expandBtn;

    controls.addEventListener('click', (e) => {
        const btn = e.target.closest('[data-act]');
        if (!btn) {
            return;
        }
        e.preventDefault();
        e.stopPropagation();
        const act = btn.getAttribute('data-act');
        if (act === 'in') {
            zoomBy(1.2);
        } else if (act === 'out') {
            zoomBy(1 / 1.2);
        } else if (act === 'reset') {
            fit();
        } else if (act === 'expand' && typeof onExpand === 'function') {
            onExpand();
        }
    });

    container.appendChild(controls);
    container.classList.add('mermaid-panzoom--ready');
    if (directInteract) {
        container.classList.add('mermaid-panzoom--direct');
    }
    content.style.transformOrigin = '0 0';
    // Prevent accidental text selection while dragging / panning the diagram.
    container.style.userSelect = 'none';
    container.style.webkitUserSelect = 'none';
    container.addEventListener('selectstart', (e) => e.preventDefault());
    // The document zoom changes the frame's size in its own pixels; fit the diagram again.
    container.addEventListener(MERMAID_REFIT_EVENT, () => fit());

    requestAnimationFrame(() => {
        fit();
        // Second pass after layout settles (lightbox flex height especially).
        requestAnimationFrame(fit);
    });

    container.addEventListener(
        'wheel',
        (e) => {
            if (!directInteract && !e.altKey) {
                return;
            }
            e.preventDefault();
            clearTextSelection();
            const factor = e.deltaY < 0 ? 1.1 : 1 / 1.1;
            zoomBy(factor, e.clientX, e.clientY);
        },
        { passive: false },
    );

    container.addEventListener('pointerdown', (e) => {
        if (e.target.closest('.mermaid-panzoom-controls')) {
            return;
        }
        const canPan = directInteract || e.altKey;
        if (!canPan || e.button !== 0) {
            return;
        }
        e.preventDefault();
        clearTextSelection();
        isPanning = true;
        panAnchor = e.target.closest?.('a') ?? null;
        panMoved = false;
        panDownX = e.clientX;
        panDownY = e.clientY;
        const local = localScale();
        startX = e.clientX / local - translateX;
        startY = e.clientY / local - translateY;
        container.setPointerCapture(e.pointerId);
        container.classList.add('mermaid-panzoom--dragging');
    });

    container.addEventListener('pointermove', (e) => {
        if (!isPanning) {
            return;
        }
        e.preventDefault();
        clearTextSelection();
        if (!panMoved && Math.hypot(e.clientX - panDownX, e.clientY - panDownY) > PAN_CLICK_SLOP_PX) {
            panMoved = true;
        }
        const local = localScale();
        translateX = e.clientX / local - startX;
        translateY = e.clientY / local - startY;
        apply();
    });

    const endPan = (e) => {
        if (!isPanning) {
            return;
        }
        isPanning = false;
        container.classList.remove('mermaid-panzoom--dragging');
        clearTextSelection();
        try {
            container.releasePointerCapture(e.pointerId);
        } catch {
            // ignore
        }

        // Released where it was pressed: that was a click on the link, not a pan.
        const anchor = e.type === 'pointerup' && !panMoved ? panAnchor : null;
        panAnchor = null;
        // Whatever click the browser still sends for this press must not follow the link a second time.
        suppressClick = true;
        setTimeout(() => {
            suppressClick = false;
        }, 0);
        if (anchor && typeof onLink === 'function') {
            onLink(anchor);
        }
    };

    container.addEventListener('pointerup', endPan);
    container.addEventListener('pointercancel', endPan);
    container.addEventListener(
        'click',
        (e) => {
            if (suppressClick && !e.target.closest('.mermaid-panzoom-controls')) {
                e.preventDefault();
                e.stopPropagation();
            }
        },
        true,
    );

    container.addEventListener('dblclick', (e) => {
        if (e.target.closest('.mermaid-panzoom-controls')) {
            return;
        }
        if (typeof onClose === 'function') {
            e.preventDefault();
            onClose();
            return;
        }
        if (typeof onExpand === 'function') {
            e.preventDefault();
            onExpand();
        }
    });

    return { fit };
}

function getSvgNaturalSize(svg) {
    try {
        const viewBox = svg.viewBox?.baseVal;
        if (viewBox && viewBox.width > 0 && viewBox.height > 0) {
            return { width: viewBox.width, height: viewBox.height };
        }
    } catch {
        // ignore
    }

    try {
        const box = svg.getBBox();
        if (box.width > 0 && box.height > 0) {
            return { width: box.width, height: box.height };
        }
    } catch {
        // ignore
    }

    const attrW = parseFloat(svg.getAttribute('width') || '');
    const attrH = parseFloat(svg.getAttribute('height') || '');
    if (Number.isFinite(attrW) && Number.isFinite(attrH) && attrW > 0 && attrH > 0) {
        return { width: attrW, height: attrH };
    }

    return null;
}

/** What was drawn: the SVG itself, or the image of one that was drawn in the frame. */
function drawingIn(host) {
    return host?.querySelector?.('svg, img.mermaid-image') || (host?.tagName === 'svg' ? host : null);
}

/** Scale the SVG to fill the container while preserving aspect ratio (CSS object-fit: contain). */
function fitSvgToContainer(container, host) {
    const svg = drawingIn(host);
    if (!svg || !container) {
        return;
    }

    const natural = svg.tagName === 'IMG' ? { width: svg.naturalWidth, height: svg.naturalHeight } : getSvgNaturalSize(svg);
    if (!natural) {
        return;
    }

    const style = window.getComputedStyle(container);
    const padX = (parseFloat(style.paddingLeft) || 0) + (parseFloat(style.paddingRight) || 0);
    const padY = (parseFloat(style.paddingTop) || 0) + (parseFloat(style.paddingBottom) || 0);
    // Inside a zoomed document, fit against the frame as it is at 100%: its width in own pixels
    // shrinks as the zoom grows, and its height may be capped to the pane. The diagram then keeps
    // its 100% size in own pixels, so on screen it grows and shrinks with the text around it.
    const zoom = container.closest('.markdown-diff-viewer') ? getPreviewZoom() : 1;
    const baseH = zoom === 1 ? NaN : parseFloat(container.dataset.mermaidBaseHeight || '');
    const frameW = container.clientWidth * zoom;
    const frameH = Number.isFinite(baseH) && baseH > 0 ? baseH : container.clientHeight;
    const availW = Math.max(40, frameW - padX - 16);
    const availH = Math.max(40, frameH - padY - 16);
    if (availW <= 0 || availH <= 0) {
        return;
    }

    const fitScale = Math.min(availW / natural.width, availH / natural.height);
    const displayW = Math.max(1, Math.floor(natural.width * fitScale));
    const displayH = Math.max(1, Math.floor(natural.height * fitScale));

    svg.setAttribute('width', String(displayW));
    svg.setAttribute('height', String(displayH));
    svg.style.cssText = `width:${displayW}px;height:${displayH}px;max-width:none;max-height:none;display:block;flex-shrink:0;`;
}

function sizeMermaidFrame(wrap) {
    const vh = window.innerHeight || 800;
    // Tall default frame; diagram is then fit-to-fill this box.
    let preferred = Math.max(340, Math.min(580, Math.round(vh * 0.48)));
    // fitSvgToContainer sizes the diagram against this height, whatever the frame is capped to.
    wrap.dataset.mermaidBaseHeight = String(preferred);
    // The height is in the frame's own pixels, so the frame grows and shrinks with the document.
    // Zoomed in, stop at the visible pane: a frame taller than the pane could not be seen whole.
    const viewer = wrap.closest('.markdown-diff-viewer');
    const zoom = viewer ? getPreviewZoom() : 1;
    if (viewer && zoom > 1) {
        const paneHeight = viewer.getBoundingClientRect().height / zoom;
        if (paneHeight > 0) {
            preferred = Math.max(120, Math.min(preferred, Math.round(paneHeight - 24)));
        }
    }
    wrap.style.minHeight = `${preferred}px`;
    wrap.style.height = `${preferred}px`;
    // The stylesheet's 260px minimum would push the centered diagram out of a shorter frame.
    const content = wrap.querySelector('.mermaid-panzoom__content');
    if (content) {
        content.style.minHeight = preferred < 260 ? '0' : '';
    }
}

function cleanHeadingTitle(text) {
    let t = (text || '').replace(/\s+/g, ' ').trim();
    // Strip leading/trailing punctuation and markdown leftovers (# : - | ·).
    t = t.replace(/^[\s#.:\-\u2013\u2014|·•*]+/u, '').replace(/[\s#.:\-\u2013\u2014|·•*]+$/u, '').trim();
    return t || 'Diagram';
}

/** Walk a few previous siblings for the nearest heading to title the lightbox. */
function findPrecedingHeadingTitle(fromEl) {
    let el = fromEl?.previousElementSibling || null;
    for (let i = 0; el && i < 10; i++, el = el.previousElementSibling) {
        if (/^H[1-6]$/i.test(el.tagName)) {
            return cleanHeadingTitle(el.textContent || '');
        }
    }

    const parent = fromEl?.parentElement;
    if (parent) {
        el = parent.previousElementSibling;
        for (let i = 0; el && i < 6; i++, el = el.previousElementSibling) {
            if (/^H[1-6]$/i.test(el.tagName)) {
                return cleanHeadingTitle(el.textContent || '');
            }
        }
    }

    return 'Diagram';
}

function closeMermaidLightbox() {
    const existing = document.getElementById('gm-mermaid-lightbox');
    if (!existing) {
        return;
    }
    existing.remove();
    document.body.classList.remove('gm-mermaid-lightbox-open');
    document.removeEventListener('keydown', onMermaidLightboxKeydown, true);
}

function onMermaidLightboxKeydown(e) {
    if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        closeMermaidLightbox();
    }
}

/** @param image What the frame drew, for a document whose diagrams are drawn there: it is not drawn again. */
async function openMermaidLightbox(entry, source, title, image = null) {
    closeMermaidLightbox();

    let mermaid;
    try {
        mermaid = image ? null : await ensureMermaidLoaded();
    } catch (err) {
        return;
    }

    const label = cleanHeadingTitle(title) || 'Diagram';
    const overlay = document.createElement('div');
    overlay.id = 'gm-mermaid-lightbox';
    overlay.className = 'mermaid-lightbox';
    overlay.setAttribute('role', 'dialog');
    overlay.setAttribute('aria-modal', 'true');
    overlay.setAttribute('aria-label', label);

    const titleEl = document.createElement('div');
    titleEl.className = 'mermaid-lightbox__title';
    titleEl.textContent = label;

    const closeBtn = document.createElement('button');
    closeBtn.type = 'button';
    closeBtn.className = 'mermaid-lightbox__close';
    closeBtn.title = 'Close';
    closeBtn.setAttribute('aria-label', 'Close');
    closeBtn.innerHTML = '<i class="bi bi-x-lg" aria-hidden="true"></i>';

    const stage = document.createElement('div');
    stage.className = 'mermaid-panzoom mermaid-panzoom--lightbox';
    const content = document.createElement('div');
    content.className = 'mermaid-panzoom__content';
    const host = document.createElement('div');
    host.className = 'mermaid';
    content.appendChild(host);
    stage.appendChild(content);

    overlay.appendChild(titleEl);
    overlay.appendChild(closeBtn);
    overlay.appendChild(stage);
    document.body.appendChild(overlay);
    document.body.classList.add('gm-mermaid-lightbox-open');
    document.addEventListener('keydown', onMermaidLightboxKeydown, true);

    closeBtn.addEventListener('click', (e) => {
        e.preventDefault();
        closeMermaidLightbox();
    });

    try {
        if (image) {
            host.appendChild(image.cloneNode());
        } else {
            await drawInPage(mermaid, `gm-mermaid-lb-${Math.random().toString(36).slice(2)}`, source, host);
        }
        // Keyboard activation of a diagram link; a mouse press is a pan and goes through onLink.
        overlay.addEventListener('click', (e) => onPreviewLinkClick(entry, e));
        attachPanZoom(stage, content, {
            showExpand: false,
            host,
            directInteract: true,
            onClose: closeMermaidLightbox,
            onLink: (anchor) => activateLink(entry, anchor),
        });
        closeBtn.focus();
    } catch (err) {
        const pre = document.createElement('pre');
        pre.className = 'mermaid-fallback';
        pre.textContent = source;
        const caption = document.createElement('div');
        caption.className = 'mermaid-error';
        caption.textContent = err?.message ? `Mermaid: ${err.message}` : 'Mermaid diagram failed to render.';
        stage.replaceWith(caption, pre);
        wrapCodeBlock(pre);
    }
}

async function drawInPage(mermaid, id, source, host) {
    let svg;
    try {
        ({ svg } = await mermaid.render(id, source));
    } finally {
        // Strip Mermaid's temporary nodes before we insert the returned SVG
        // (the SVG string reuses the same id - cleaning after insert removes the diagram).
        cleanupMermaidScratch(id);
    }
    host.innerHTML = svg;
    openSafeLinks(host);
}

/** The frame that draws the diagrams of a document from history. Null when another document was set while it was loaded. */
async function openFrameFor(entry) {
    const version = entry.contentVersion;
    const { openDiagramFrame } = await import('/js/diagram-frame.js');
    if (version !== entry.contentVersion) {
        return null;
    }
    const frame = openDiagramFrame({ ...MERMAID_CONFIG });
    entry.diagramFrames.add(frame);
    return frame;
}

function closeDiagramFrame(entry, frame) {
    frame.close();
    entry.diagramFrames.delete(frame);
}

/** More than one is open when an update starts while another one still draws. */
function closeDiagramFrames(entry) {
    for (const frame of [...entry.diagramFrames]) {
        closeDiagramFrame(entry, frame);
    }
}

/** Map the diff wrappers onto Mermaid frames so Old/New keep red/green after pre→panzoom swap. */
function resolveMermaidDiffKind(node) {
    if (node.closest('ins.diffins, ins.diffmod, .markdown-diff-all-ins')) {
        return 'added';
    }
    if (node.closest('del.diffdel, del.diffmod, .markdown-diff-all-del')) {
        return 'removed';
    }
    return null;
}

/**
 * @param isIsolated Of the document that the fences are from. Another one can be on screen before all of them are drawn.
 * @param root Where the fences are: the document on screen, or blocks that are prepared to replace a part of it.
 */
async function renderMermaidIn(entry, isIsolated, root = entry.el) {
    const nodes = Array.from(root.querySelectorAll('pre.mermaid'));
    if (nodes.length === 0) {
        return;
    }

    let mermaid = null;
    let frame = null;
    try {
        if (isIsolated) {
            frame = await openFrameFor(entry);
            if (!frame) {
                return;
            }
        } else {
            mermaid = await ensureMermaidLoaded();
        }
    } catch (err) {
        for (const node of nodes) {
            const caption = document.createElement('div');
            caption.className = 'mermaid-error';
            caption.textContent = err?.message
                ? `Mermaid library failed to load: ${err.message}`
                : 'Mermaid library failed to load.';
            node.insertAdjacentElement('afterend', caption);
        }
        return;
    }

    // Each fence is independent: a parse/render failure replaces only that frame with
    // an error caption + source fallback; later diagrams still render.
    for (const node of nodes) {
        const source = node.textContent ?? '';
        const wrap = document.createElement('div');
        wrap.className = 'mermaid-panzoom';
        const diffKind = resolveMermaidDiffKind(node);
        if (diffKind) {
            wrap.classList.add(`mermaid-panzoom--${diffKind}`);
            wrap.dataset.mermaidDiff = diffKind;
        }
        wrap.dataset.mermaidSource = source;
        const content = document.createElement('div');
        content.className = 'mermaid-panzoom__content';
        const host = document.createElement('div');
        host.className = 'mermaid';
        content.appendChild(host);
        wrap.appendChild(content);
        node.replaceWith(wrap);

        try {
            let image = null;
            if (frame) {
                const drawn = await frame.draw(source);
                image = drawn.image;
                host.appendChild(image);
                if (drawn.blocked) {
                    const note = document.createElement('div');
                    note.className = 'text-muted small';
                    note.textContent = 'This diagram names something that is not part of the commit. It was not loaded.';
                    wrap.insertAdjacentElement('afterend', note);
                }
            } else {
                await drawInPage(mermaid, `gm-mermaid-${Math.random().toString(36).slice(2)}`, source, host);
            }
            sizeMermaidFrame(wrap);
            attachPanZoom(wrap, content, {
                showExpand: true,
                host,
                // Looked up when it is needed: an update may have changed the heading, or drawn the diagram apart from it.
                onExpand: () => openMermaidLightbox(entry, source, findPrecedingHeadingTitle(wrap), image),
                onLink: (anchor) => activateLink(entry, anchor),
            });
        } catch (err) {
            const pre = document.createElement('pre');
            pre.className = 'mermaid-fallback';
            pre.textContent = source;
            const caption = document.createElement('div');
            caption.className = 'mermaid-error';
            caption.textContent = err?.message ? `Mermaid: ${err.message}` : 'Mermaid diagram failed to render.';
            wrap.replaceWith(caption, pre);
            wrapCodeBlock(pre);
        }
    }

    if (frame) {
        closeDiagramFrame(entry, frame);
    }
}

const XLINK_NS = 'http://www.w3.org/1999/xlink';
const LINK_SCHEME = /^[a-z][a-z0-9+.-]*:/i;
const PAN_CLICK_SLOP_PX = 4;

/** The address of a document link, or of the SVG link Mermaid draws around a node that has a click target. */
function linkHref(a) {
    return (a.getAttribute('href') ?? a.getAttributeNS(XLINK_NS, 'href') ?? '').trim();
}

/**
 * external: a scheme or a host, opened by the browser in a new tab. heading: only "#id", a heading of the
 * document shown. file: a path; the page decides whether it is a markdown file of the repository.
 */
function linkKind(href) {
    if (!href) {
        return 'none';
    }
    if (href.startsWith('#')) {
        return 'heading';
    }
    if (href.startsWith('//') || LINK_SCHEME.test(href)) {
        return 'external';
    }
    return 'file';
}

/** Only external links leave the page; heading and file links are followed by onPreviewLinkClick. */
function openSafeLinks(root) {
    for (const a of root.querySelectorAll('a')) {
        if (linkKind(linkHref(a)) === 'external') {
            a.setAttribute('target', '_blank');
            a.setAttribute('rel', 'noopener noreferrer');
        } else {
            a.removeAttribute('target');
        }
    }
}

// ---- Reading position per document (Documents page) ----
// A caller that names the document it shows (positionKey) gets the position kept per document: another document
// starts at the top, or where it was left when the caller asks for that (Back and Forward). The same document
// again keeps its place. A caller that names none (the Changes preview) is not affected.

const MAX_REMEMBERED_POSITIONS = 200;

/** Stores where the named document on screen is scrolled to. */
function rememberPosition(entry) {
    if (entry.positionKey === null) {
        return;
    }
    // Deleted first, so the map stays ordered by last use and the oldest entry is the one dropped.
    entry.positions.delete(entry.positionKey);
    entry.positions.set(entry.positionKey, entry.scrollTop);
    if (entry.positions.size > MAX_REMEMBERED_POSITIONS) {
        entry.positions.delete(entry.positions.keys().next().value);
    }
}

function setScrollTop(entry, top) {
    entry.el.scrollTop = top;
    entry.scrollTop = entry.el.scrollTop;
}

/** Scrolls the document to the heading with this id (already decoded). False when it has none. */
function scrollToHeadingIn(entry, headingId) {
    if (!headingId) {
        return false;
    }
    const target = entry.el.querySelector(`[id="${CSS.escape(headingId)}"]`);
    if (!target) {
        return false;
    }
    target.scrollIntoView({ block: 'start' });
    return true;
}

/** Follows a heading or file link inside the Preview. False for a link the browser has to open itself. */
function followLink(entry, anchor, event) {
    const href = linkHref(anchor);
    const kind = linkKind(href);
    if (kind !== 'heading' && kind !== 'file') {
        return false;
    }

    event?.preventDefault();
    if (kind === 'heading') {
        let headingId = href.slice(1);
        try {
            headingId = decodeURIComponent(headingId);
        } catch {
            // not percent-encoding: the id is used as written
        }
        closeMermaidLightbox();
        scrollToHeadingIn(entry, headingId);
        return true;
    }

    // The page resolves the path against the file shown and replaces the document when it can be opened.
    entry.dotNetRef?.invokeMethodAsync('OpenLinkAsync', href).catch(() => {});
    return true;
}

/** A link of a diagram whose press was taken by pan: there is no browser click to open an external link. */
function activateLink(entry, anchor) {
    if (followLink(entry, anchor, null)) {
        return;
    }
    const href = linkHref(anchor);
    if (linkKind(href) === 'external') {
        window.open(href, '_blank', 'noopener,noreferrer');
    }
}

function onPreviewLinkClick(entry, e) {
    if (e.defaultPrevented || e.button !== 0) {
        return;
    }
    const anchor = e.target.closest?.('a');
    if (anchor) {
        followLink(entry, anchor, e);
    }
}

const CODE_COPY_DONE_MS = 1200;

/** The text of one code block: the fence content, without the copy button. */
function codeBlockText(pre) {
    const text = (pre.querySelector('code') ?? pre).textContent ?? '';
    // Markdig ends a fence with a line break; the clipboard should hold the code as typed.
    return text.endsWith('\n') ? text.slice(0, -1) : text;
}

async function copyCodeBlock(pre, button) {
    try {
        await navigator.clipboard.writeText(codeBlockText(pre));
    } catch {
        window.graymoonShowToast?.('Could not copy to clipboard.');
        return;
    }
    window.graymoonShowToast?.('Copied!');
    const icon = button.querySelector('i');
    if (!icon) {
        return;
    }
    icon.className = 'bi bi-check2';
    clearTimeout(button._gmCopyTimer);
    button._gmCopyTimer = setTimeout(() => {
        icon.className = 'bi bi-clipboard';
    }, CODE_COPY_DONE_MS);
}

/**
 * Puts one code block in a frame with a copy icon in its top-right corner (shown on hover, see git-changes.css).
 * The icon is outside the pre, so it stays in the corner while the code scrolls and is never part of the copied text.
 * The pre keeps its place under any ins/del diff wrapper, so its red/green colors are unchanged.
 */
function wrapCodeBlock(pre) {
    if (!pre || !pre.parentNode || pre.parentElement?.classList.contains('markdown-code-block')) {
        return;
    }
    const frame = document.createElement('div');
    frame.className = 'markdown-code-block';
    pre.replaceWith(frame);
    frame.appendChild(pre);

    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'mermaid-panzoom-btn markdown-code-copy';
    button.title = 'Copy code';
    button.setAttribute('aria-label', 'Copy code');
    button.innerHTML = '<i class="bi bi-clipboard" aria-hidden="true"></i>';
    button.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        copyCodeBlock(pre, button);
    });
    frame.appendChild(button);
}

/** Every fenced code block gets the copy icon. A Mermaid fence is a diagram with its own controls; its source fallback is wrapped where it is created. */
function attachCodeCopy(root) {
    for (const pre of root.querySelectorAll('pre:not(.mermaid)')) {
        wrapCodeBlock(pre);
    }
}

// Syntax highlighting of fenced code (highlight.js, vendored under wwwroot/highlight). The core file holds the
// "common" languages; these four are added on top. Loaded on first use, like Mermaid.
const HIGHLIGHT_CORE_SRC = '/highlight/highlight.min.js';
const HIGHLIGHT_EXTRA_LANGUAGES = ['powershell', 'fsharp', 'dockerfile', 'dos'];
// Usual fence names highlight.js does not know by itself.
const HIGHLIGHT_EXTRA_ALIASES = { dos: ['batch'] };
const FENCE_LANGUAGE_PREFIX = 'language-';
let highlightReadyPromise = null;

function loadHighlightScript(src) {
    return new Promise((resolve, reject) => {
        const script = document.createElement('script');
        // Root-absolute for the same reason as the Mermaid bundle.
        script.src = src;
        script.dataset.graymoonHighlight = '1';
        script.onload = () => resolve();
        script.onerror = () => reject(new Error(`Failed to load ${src}`));
        document.head.appendChild(script);
    });
}

function resolveHighlightApi() {
    const api = window.hljs;
    return api && typeof api.highlight === 'function' && typeof api.getLanguage === 'function' ? api : null;
}

function ensureHighlightLoaded() {
    if (highlightReadyPromise) {
        return highlightReadyPromise;
    }

    highlightReadyPromise = (async () => {
        if (!resolveHighlightApi()) {
            await loadHighlightScript(HIGHLIGHT_CORE_SRC);
        }
        const api = resolveHighlightApi();
        if (!api) {
            throw new Error('highlight.js loaded but window.hljs is missing');
        }
        // The language files register themselves on window.hljs, so they load after the core.
        await Promise.all(HIGHLIGHT_EXTRA_LANGUAGES
            .filter((name) => !api.getLanguage(name))
            .map((name) => loadHighlightScript(`/highlight/languages/${name}.min.js`)));
        for (const [languageName, aliases] of Object.entries(HIGHLIGHT_EXTRA_ALIASES)) {
            if (api.getLanguage(languageName)) {
                api.registerAliases(aliases, { languageName });
            }
        }
        return api;
    })().catch((err) => {
        // A failed load is retried on the next document; the code stays plain until then.
        highlightReadyPromise = null;
        throw err;
    });

    return highlightReadyPromise;
}

/** The language a fence was tagged with (Markdig writes it as a "language-xxx" class), or null. */
function fenceLanguage(code) {
    for (const cls of code.classList) {
        if (cls.startsWith(FENCE_LANGUAGE_PREFIX) && cls.length > FENCE_LANGUAGE_PREFIX.length) {
            return cls.slice(FENCE_LANGUAGE_PREFIX.length);
        }
    }
    return null;
}

/**
 * Colors every fenced code block that names a language highlight.js knows. A fence without a language, or with one
 * outside the set, stays plain: the language is never guessed. Mermaid fences are diagrams and are left alone.
 * The colors come from hljs-* classes (git-changes.css); the text of the block does not change, so copy and find
 * work as before.
 */
async function highlightCodeIn(root) {
    const blocks = [];
    for (const code of root.querySelectorAll('pre:not(.mermaid) > code')) {
        const language = fenceLanguage(code);
        // Markup inside the code (none today: a fence is one diff block) would be lost by re-rendering it.
        if (language && code.children.length === 0 && !code.classList.contains('hljs')) {
            blocks.push({ code, language });
        }
    }
    if (blocks.length === 0) {
        return;
    }

    let hljs;
    try {
        hljs = await ensureHighlightLoaded();
    } catch (err) {
        console.warn('Markdown preview: syntax highlighting is unavailable.', err);
        return;
    }

    for (const { code, language } of blocks) {
        if (!code.isConnected || !hljs.getLanguage(language)) {
            continue;
        }
        try {
            const result = hljs.highlight(code.textContent ?? '', { language, ignoreIllegals: true });
            code.innerHTML = result.value;
            code.classList.add('hljs');
        } catch {
            // Leave this block plain; the others are still highlighted.
        }
    }
}

function attachBrokenImageFallbacks(root) {
    for (const img of root.querySelectorAll('img[src]')) {
        if (img.dataset.gmImgFallback === '1') {
            continue;
        }
        img.dataset.gmImgFallback = '1';
        img.addEventListener('error', () => {
            if (!img.isConnected) {
                return;
            }
            const label = (img.getAttribute('alt') || 'image').trim() || 'image';
            const chip = document.createElement('span');
            chip.className = 'markdown-img-fallback';
            chip.textContent = label;
            if (img.getAttribute('src')) {
                chip.title = img.getAttribute('src');
            }
            img.replaceWith(chip);
        });
    }
}

const FIND_MARK = 'markdown-find-match';
const FIND_MARK_CURRENT = 'markdown-find-match--current';
const FIND_SKIP_SELECTOR = 'script, style, textarea, input, title, desc, .mermaid-panzoom-controls, .markdown-code-copy, .markdown-find-widget';
const FIND_TYPE_DELAY_MS = 400;
const SVG_NS = 'http://www.w3.org/2000/svg';

let findKeyListener = null;

function escapeRegExp(value) {
    return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function buildFindRegex(query, matchCase, wholeWord, useRegex) {
    if (!query) {
        return { regex: null, error: false };
    }

    let source = query;
    if (useRegex) {
        try {
            // Validate before wrapping so a bad pattern surfaces as Invalid, not a throw.
            new RegExp(query);
        } catch {
            return { regex: null, error: true };
        }
    } else {
        source = escapeRegExp(query);
    }

    if (wholeWord) {
        source = `\\b(?:${source})\\b`;
    }

    try {
        return { regex: new RegExp(source, matchCase ? 'g' : 'gi'), error: false };
    } catch {
        return { regex: null, error: true };
    }
}

function isSvgTextContext(node) {
    const parent = node.parentElement;
    return !!parent && parent.namespaceURI === SVG_NS;
}

function createFindHighlight(text, inSvg) {
    if (inSvg) {
        const tspan = document.createElementNS(SVG_NS, 'tspan');
        tspan.setAttribute('class', FIND_MARK);
        tspan.textContent = text;
        return tspan;
    }

    const mark = document.createElement('mark');
    mark.className = FIND_MARK;
    mark.textContent = text;
    return mark;
}

function unwrapFindMarks(root) {
    const marks = root.querySelectorAll(`mark.${FIND_MARK}, tspan.${FIND_MARK}`);
    for (const mark of marks) {
        const parent = mark.parentNode;
        if (!parent) {
            continue;
        }

        while (mark.firstChild) {
            parent.insertBefore(mark.firstChild, mark);
        }

        parent.removeChild(mark);
        parent.normalize();
    }
}

function collectFindTextNodes(root) {
    const nodes = [];
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, {
        acceptNode(node) {
            if (!node.nodeValue) {
                return NodeFilter.FILTER_REJECT;
            }

            const parent = node.parentElement;
            if (!parent || parent.closest(FIND_SKIP_SELECTOR)) {
                return NodeFilter.FILTER_REJECT;
            }

            return NodeFilter.FILTER_ACCEPT;
        },
    });

    let node;
    while ((node = walker.nextNode())) {
        nodes.push(node);
    }

    return nodes;
}

function highlightFindMatches(root, regex) {
    unwrapFindMarks(root);
    const marks = [];
    const textNodes = collectFindTextNodes(root);

    for (const node of textNodes) {
        const text = node.nodeValue;
        regex.lastIndex = 0;
        const matches = [];
        let match;
        while ((match = regex.exec(text)) !== null) {
            if (!match[0]) {
                if (regex.lastIndex === match.index) {
                    regex.lastIndex += 1;
                }
                continue;
            }

            matches.push({ start: match.index, end: match.index + match[0].length });
            if (regex.lastIndex === match.index) {
                regex.lastIndex += 1;
            }
        }

        if (matches.length === 0) {
            continue;
        }

        const inSvg = isSvgTextContext(node);
        const frag = document.createDocumentFragment();
        let last = 0;
        for (const range of matches) {
            if (range.start > last) {
                frag.appendChild(document.createTextNode(text.slice(last, range.start)));
            }

            const mark = createFindHighlight(text.slice(range.start, range.end), inSvg);
            frag.appendChild(mark);
            marks.push(mark);
            last = range.end;
        }

        if (last < text.length) {
            frag.appendChild(document.createTextNode(text.slice(last)));
        }

        node.parentNode.replaceChild(frag, node);
    }

    return marks;
}

function selectedPreviewText(entry) {
    const selection = window.getSelection();
    if (!selection || selection.isCollapsed || !selection.rangeCount) {
        return '';
    }

    const anchor = selection.anchorNode;
    if (!anchor || !entry.el.contains(anchor)) {
        return '';
    }

    return (selection.toString() || '').replace(/\s+/g, ' ').trim().slice(0, 200);
}

function isPreviewSurfaceVisible(entry) {
    if (!entry?.el?.isConnected) {
        return false;
    }

    const container = entry.el.closest('.git-diff-markdown-container');
    if (container) {
        if (container.style.display === 'none') {
            return false;
        }

        const style = window.getComputedStyle(container);
        if (style.display === 'none' || style.visibility === 'hidden') {
            return false;
        }
    }

    const host = entry.wrap || entry.el;
    return host.getClientRects().length > 0;
}

function visibleFindEntry() {
    for (const entry of viewers.values()) {
        if (isPreviewSurfaceVisible(entry)) {
            return entry;
        }
    }

    return null;
}

function updateFindUi(entry) {
    if (!entry.widget) {
        return;
    }

    const matches = entry.findMarks || [];
    const label = entry.widget.querySelector('.markdown-find-widget__matches');
    if (label) {
        if (entry.findError) {
            label.textContent = 'Invalid';
            label.classList.add('is-error');
        } else if (!entry.findQuery) {
            label.textContent = '';
            label.classList.remove('is-error');
        } else if (matches.length === 0) {
            label.textContent = 'No results';
            label.classList.add('is-error');
        } else {
            label.textContent = `${entry.findIndex + 1} of ${matches.length}`;
            label.classList.remove('is-error');
        }
    }

    if (entry.findInput) {
        entry.findInput.classList.toggle('is-error', !!entry.findError);
        if (entry.findInput.value !== entry.findQuery) {
            entry.findInput.value = entry.findQuery;
        }
    }

    entry.widget.classList.toggle('is-no-results', !!entry.findQuery && !entry.findError && matches.length === 0);
    for (const btn of entry.widget.querySelectorAll('[data-opt]')) {
        const on = btn.dataset.opt === 'case' ? entry.findMatchCase
            : btn.dataset.opt === 'word' ? entry.findWholeWord
                : entry.findRegex;
        btn.classList.toggle('is-active', on);
        btn.setAttribute('aria-pressed', on ? 'true' : 'false');
    }
}

function revealFindMatch(entry, index, { smooth = true } = {}) {
    const marks = entry.findMarks || [];
    for (let i = 0; i < marks.length; i++) {
        marks[i].classList.toggle(FIND_MARK_CURRENT, i === index);
    }

    const current = marks[index];
    if (!current) {
        return;
    }

    try {
        current.scrollIntoView({ block: 'center', behavior: smooth ? 'smooth' : 'auto' });
    } catch {
        /* ignore - preview must stay usable even if a match node is odd */
    }
}

function cancelFindDebounce(entry) {
    if (entry.findDebounce) {
        clearTimeout(entry.findDebounce);
        entry.findDebounce = null;
    }
}

function scheduleFind(entry) {
    cancelFindDebounce(entry);
    entry.findDebounce = window.setTimeout(() => {
        entry.findDebounce = null;
        applyFind(entry, { reveal: true, smooth: false });
    }, FIND_TYPE_DELAY_MS);
}

function applyFind(entry, { reveal = true, smooth = true } = {}) {
    cancelFindDebounce(entry);
    if (!entry.findOpen) {
        unwrapFindMarks(entry.el);
        entry.findMarks = [];
        entry.findIndex = -1;
        updateFindUi(entry);
        return;
    }

    const { regex, error } = buildFindRegex(
        entry.findQuery,
        entry.findMatchCase,
        entry.findWholeWord,
        entry.findRegex);
    entry.findError = error;
    entry.findMarks = !error && regex ? highlightFindMatches(entry.el, regex) : [];
    entry.findIndex = entry.findMarks.length > 0 ? 0 : -1;
    updateFindUi(entry);
    if (reveal && entry.findIndex >= 0) {
        revealFindMatch(entry, entry.findIndex, { smooth });
    }
}

function findStep(entry, delta) {
    if (entry.findDebounce) {
        applyFind(entry, { reveal: false });
    }

    const marks = entry.findMarks || [];
    if (marks.length === 0) {
        return;
    }

    const next = (entry.findIndex + delta + marks.length) % marks.length;
    entry.findIndex = next;
    updateFindUi(entry);
    revealFindMatch(entry, next);
}

function findNext(entry) {
    findStep(entry, 1);
}

function findPrevious(entry) {
    findStep(entry, -1);
}

function closeFind(entry) {
    cancelFindDebounce(entry);
    entry.findOpen = false;
    unwrapFindMarks(entry.el);
    entry.findMarks = [];
    entry.findIndex = -1;
    if (entry.widget) {
        entry.widget.hidden = true;
    }

    updateFindUi(entry);
    try {
        entry.el.focus({ preventScroll: true });
    } catch {
        /* ignore */
    }
}

function openFind(entry, { seedFromSelection = true } = {}) {
    ensureFindWidget(entry);
    if (seedFromSelection) {
        const seeded = selectedPreviewText(entry);
        if (seeded) {
            entry.findQuery = seeded;
        }
    }

    entry.findOpen = true;
    entry.widget.hidden = false;
    applyFind(entry, { reveal: true });
    requestAnimationFrame(() => {
        entry.findInput?.focus();
        entry.findInput?.select();
    });
}

function bindFindWidget(entry, widget) {
    widget.addEventListener('input', (e) => {
        if (e.target === entry.findInput) {
            entry.findQuery = entry.findInput.value;
            scheduleFind(entry);
        }
    });

    widget.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') {
            e.preventDefault();
            const pending = !!entry.findDebounce;
            if (pending) {
                applyFind(entry, { reveal: true, smooth: false });
                return;
            }

            if (e.shiftKey) {
                findPrevious(entry);
            } else {
                findNext(entry);
            }
            return;
        }

        if (e.altKey && !e.ctrlKey && !e.metaKey) {
            const key = e.key.toLowerCase();
            if (key === 'c') {
                e.preventDefault();
                entry.findMatchCase = !entry.findMatchCase;
                applyFind(entry, { reveal: true });
            } else if (key === 'w') {
                e.preventDefault();
                entry.findWholeWord = !entry.findWholeWord;
                applyFind(entry, { reveal: true });
            } else if (key === 'r') {
                e.preventDefault();
                entry.findRegex = !entry.findRegex;
                applyFind(entry, { reveal: true });
            }
        }
    });

    widget.addEventListener('click', (e) => {
        const btn = e.target.closest('button');
        if (!btn || !widget.contains(btn)) {
            return;
        }

        if (btn.dataset.nav === 'next') {
            findNext(entry);
            return;
        }

        if (btn.dataset.nav === 'prev') {
            findPrevious(entry);
            return;
        }

        if (btn.dataset.act === 'close') {
            closeFind(entry);
            return;
        }

        if (btn.dataset.opt === 'case') {
            entry.findMatchCase = !entry.findMatchCase;
            applyFind(entry, { reveal: true });
        } else if (btn.dataset.opt === 'word') {
            entry.findWholeWord = !entry.findWholeWord;
            applyFind(entry, { reveal: true });
        } else if (btn.dataset.opt === 'regex') {
            entry.findRegex = !entry.findRegex;
            applyFind(entry, { reveal: true });
        }
    });
}

function ensureFindWidget(entry) {
    if (entry.widget?.isConnected) {
        return entry.widget;
    }

    const wrap = entry.el.closest('.markdown-diff-viewer-wrap') || entry.el.parentElement;
    entry.wrap = wrap;
    const widget = document.createElement('div');
    widget.className = 'markdown-find-widget';
    widget.hidden = !entry.findOpen;
    widget.setAttribute('role', 'search');
    widget.setAttribute('aria-label', 'Find');
    widget.innerHTML = `
        <div class="markdown-find-widget__row">
            <div class="markdown-find-widget__input-wrap">
                <input type="text" class="markdown-find-widget__input" placeholder="Find" aria-label="Find" autocomplete="off" autocorrect="off" autocapitalize="off" spellcheck="false" />
                <span class="markdown-find-widget__matches" aria-live="polite"></span>
            </div>
            <button type="button" class="markdown-find-widget__opt" data-opt="case" title="Match Case (Alt+C)" aria-label="Match Case" aria-pressed="false">Aa</button>
            <button type="button" class="markdown-find-widget__opt" data-opt="word" title="Match Whole Word (Alt+W)" aria-label="Match Whole Word" aria-pressed="false">ab</button>
            <button type="button" class="markdown-find-widget__opt" data-opt="regex" title="Use Regular Expression (Alt+R)" aria-label="Use Regular Expression" aria-pressed="false">.*</button>
            <button type="button" class="markdown-find-widget__nav" data-nav="prev" title="Previous Match (Shift+Enter)" aria-label="Previous Match"><i class="bi bi-chevron-up" aria-hidden="true"></i></button>
            <button type="button" class="markdown-find-widget__nav" data-nav="next" title="Next Match (Enter)" aria-label="Next Match"><i class="bi bi-chevron-down" aria-hidden="true"></i></button>
            <button type="button" class="markdown-find-widget__close" data-act="close" title="Close (Escape)" aria-label="Close"><i class="bi bi-x" aria-hidden="true"></i></button>
        </div>`;
    wrap.appendChild(widget);
    entry.widget = widget;
    entry.findInput = widget.querySelector('.markdown-find-widget__input');
    bindFindWidget(entry, widget);
    updateFindUi(entry);
    return widget;
}

function refreshFindAfterContent(entry) {
    if (!entry.findOpen) {
        entry.findMarks = [];
        entry.findIndex = -1;
        return;
    }

    ensureFindWidget(entry);
    applyFind(entry, { reveal: true });
}

function isFindTargetInPreview(target, entry) {
    if (!target || typeof target.closest !== 'function') {
        return false;
    }

    if (target.closest('.markdown-diff-viewer-wrap') || target.closest('.git-diff-markdown-container')) {
        return true;
    }

    return !!(entry && target.closest('.git-diff-chrome, .changes-viewer__bar') && isPreviewSurfaceVisible(entry));
}

function onFindDocumentKeydown(e) {
    const entry = visibleFindEntry();
    if (!entry) {
        return;
    }

    if (document.getElementById('gm-mermaid-lightbox') || document.querySelector('.modal.show')) {
        return;
    }

    const target = e.target;
    const inFind = !!(target && typeof target.closest === 'function' && target.closest('.markdown-find-widget'));
    const inPreview = inFind || isFindTargetInPreview(target, entry);
    const inOtherField = !!(target && typeof target.closest === 'function'
        && target.closest('textarea, input, select, [contenteditable="true"]')
        && !inFind);

    if (e.key === 'Escape' && entry.findOpen) {
        e.preventDefault();
        e.stopPropagation();
        closeFind(entry);
        return;
    }

    const modifier = e.ctrlKey || e.metaKey;
    // Ctrl +/-/0 with focus in the preview zooms the document; elsewhere the browser zooms the page.
    if (modifier && !e.altKey && inPreview && !inOtherField) {
        const zoomKey = e.key === '+' || e.key === '=' ? PREVIEW_ZOOM_STEP
            : e.key === '-' || e.key === '_' ? 1 / PREVIEW_ZOOM_STEP
            : e.key === '0' ? 0
            : null;
        if (zoomKey !== null) {
            e.preventDefault();
            e.stopPropagation();
            setPreviewZoom(zoomKey === 0 ? 1 : getPreviewZoom() * zoomKey);
            return;
        }
    }

    if (modifier && !e.altKey && !e.shiftKey && (e.key === 'f' || e.key === 'F')) {
        if (inOtherField || (!inPreview && !entry.findOpen)) {
            return;
        }

        e.preventDefault();
        e.stopPropagation();
        openFind(entry, { seedFromSelection: true });
        return;
    }

    if (e.key === 'F3') {
        if (inOtherField || (!inPreview && !entry.findOpen)) {
            return;
        }

        if (!entry.findOpen && !entry.findQuery) {
            return;
        }

        e.preventDefault();
        if (!entry.findOpen) {
            openFind(entry, { seedFromSelection: false });
        }

        if (e.shiftKey) {
            findPrevious(entry);
        } else {
            findNext(entry);
        }
    }
}

function ensureFindKeyListener() {
    if (findKeyListener) {
        return;
    }

    findKeyListener = onFindDocumentKeydown;
    document.addEventListener('keydown', findKeyListener, true);
}

function releaseFindKeyListener() {
    if (!findKeyListener) {
        return;
    }

    document.removeEventListener('keydown', findKeyListener, true);
    findKeyListener = null;
}

export async function init(elementId, dotNetRef) {
    const el = document.getElementById(elementId);
    if (!el) {
        return false;
    }

    if (viewers.has(elementId)) {
        return true;
    }

    const entry = {
        el,
        dotNetRef: dotNetRef ?? null,
        contentVersion: 0,
        isIsolated: true,
        diagramFrames: new Set(),
        onLinkClick: null,
        changeIndex: -1,
        findOpen: false,
        findQuery: '',
        findMatchCase: false,
        findWholeWord: false,
        findRegex: false,
        findError: false,
        findIndex: -1,
        findMarks: [],
        findDebounce: null,
        widget: null,
        findInput: null,
        wrap: null,
        positionKey: null,
        positions: new Map(),
        scrollTop: 0,
        onScroll: null,
        blocks: [],
        drawing: null,
        updateVersion: 0,
        onSelectionChange: null,
    };
    viewers.set(elementId, entry);
    entry.onLinkClick = (e) => onPreviewLinkClick(entry, e);
    el.addEventListener('click', entry.onLinkClick);
    // Followed as it happens: a hidden element reports 0, so the position can not be read when it is needed.
    entry.onScroll = () => {
        entry.scrollTop = el.scrollTop;
    };
    el.addEventListener('scroll', entry.onScroll, { passive: true });
    el.addEventListener('wheel', onPreviewWheel, { passive: false });
    applyPreviewZoom(entry);
    ensureFindWidget(entry);
    ensureFindKeyListener();
    return true;
}

/** Zoom icons in the page chrome: same steps as Ctrl+wheel; anything but in / out is back to 100%. */
export function zoomPreview(action) {
    const zoom = getPreviewZoom();
    setPreviewZoom(action === 'in' ? zoom * PREVIEW_ZOOM_STEP
        : action === 'out' ? zoom / PREVIEW_ZOOM_STEP
        : 1);
}

/**
 * @param positionKey Names the document (the Documents page passes its path). Null: the scroll position is left alone.
 * @param restorePosition True: a document that was shown before starts where it was left, not at the top.
 * @param isolateDiagrams False only for a document of the working tree. All others have their diagrams drawn where they can load nothing.
 */
export async function setHtml(elementId, html, headingId, positionKey, restorePosition, isolateDiagrams) {
    const entry = viewers.get(elementId);
    if (!entry) {
        return;
    }

    const version = ++entry.contentVersion;
    const isIsolated = isolateDiagrams !== false;
    entry.isIsolated = isIsolated;
    stopWaitingForSelection(entry);
    closeMermaidLightbox();
    closeDiagramFrames(entry);
    // Another document: where the one on screen was left is stored, and this one starts at the top.
    let startTop = null;
    if (typeof positionKey === 'string' && positionKey !== entry.positionKey) {
        rememberPosition(entry);
        startTop = restorePosition ? (entry.positions.get(positionKey) ?? 0) : 0;
        entry.positionKey = positionKey;
    }
    entry.el.innerHTML = html || '';
    if (startTop !== null) {
        setScrollTop(entry, 0);
    }
    trackBlocks(entry);
    entry.changeIndex = -1;
    openSafeLinks(entry.el);
    attachBrokenImageFallbacks(entry.el);
    attachCodeCopy(entry.el);

    if (!html || !html.trim()) {
        entry.el.innerHTML = NOTHING_TO_PREVIEW;
        refreshFindAfterContent(entry);
        return;
    }

    let drawn;
    const drawing = new Promise((resolve) => {
        drawn = resolve;
    });
    entry.drawing = drawing;
    try {
        await Promise.all([highlightCodeIn(entry.el), renderMermaidIn(entry, isIsolated)]);
        refreshFindAfterContent(entry);
        // After the diagrams: they change the height of everything above the heading or the stored place.
        if (version === entry.contentVersion) {
            if (headingId) {
                scrollToHeadingIn(entry, headingId);
            } else if (startTop) {
                setScrollTop(entry, startTop);
            }
        }
    } finally {
        if (entry.drawing === drawing) {
            entry.drawing = null;
        }
        drawn();
    }
}

// ---- Update in place ----
// The document on screen changed on disk. Only its changed blocks (paragraph, heading, list, table, code, diagram)
// are replaced: the others keep their elements, and with them diagrams, colors, images, zoom and selection. The
// changed ones are drawn out of sight first and put in place in one step, so nothing flashes and nothing moves.

const NOTHING_TO_PREVIEW = '<p class="markdown-diff-empty text-muted">Nothing to preview.</p>';
const BLOCK_MARKER = 'gm-block';
const MERMAID_FENCE = /<pre\b[^>]*\bmermaid\b/;
const UPDATE_FADE_CLASS = 'markdown-update-fade';
const UPDATE_FADE_MS = 1500;
const UPDATE_IMAGE_WAIT_MS = 2000;
// Above this many comparisons (about 2,000 changed blocks on each side) everything between the equal ends is replaced.
const MAX_BLOCK_COMPARISONS = 4000000;

function isBlockMarker(node) {
    return node.nodeType === 8 && node.nodeValue === BLOCK_MARKER;
}

/** The top-level nodes of a rendered document with their HTML as it was rendered. White space belongs to the block before it. */
function splitBlocks(parent) {
    const blocks = [];
    for (const node of Array.from(parent.childNodes)) {
        if (node.nodeType === 1) {
            blocks.push({ html: node.outerHTML, node });
        } else if (node.nodeType === 3 && node.nodeValue.trim()) {
            blocks.push({ html: node.nodeValue, node });
        }
    }
    return blocks;
}

/**
 * Puts a marker (a comment, invisible to layout and stylesheets) before each block. What is drawn later replaces
 * elements, so a block is known as "the nodes between two markers", never by its element.
 */
function markBlocks(parent, blocks) {
    return blocks.map(({ html, node }) => {
        const marker = document.createComment(BLOCK_MARKER);
        parent.insertBefore(marker, node);
        return { html, marker };
    });
}

/** Remembers the blocks of a document that was just set, before diagrams and colors change its HTML. */
function trackBlocks(entry) {
    // Only a named document is ever updated in place.
    entry.blocks = entry.positionKey === null ? [] : markBlocks(entry.el, splitBlocks(entry.el));
}

function blockNodes(block) {
    const nodes = [];
    for (let node = block.marker.nextSibling; node && !isBlockMarker(node); node = node.nextSibling) {
        nodes.push(node);
    }
    return nodes;
}

/** For each new block the index of the old block it is, in order, or -1 when it is new (longest common subsequence). */
function matchBlocks(before, after) {
    const kept = new Array(after.length).fill(-1);
    let start = 0;
    while (start < before.length && start < after.length && before[start] === after[start]) {
        kept[start] = start;
        start++;
    }
    let endBefore = before.length;
    let endAfter = after.length;
    while (endBefore > start && endAfter > start && before[endBefore - 1] === after[endAfter - 1]) {
        kept[--endAfter] = --endBefore;
    }

    const rows = endBefore - start;
    const columns = endAfter - start;
    if (rows === 0 || columns === 0 || rows * columns > MAX_BLOCK_COMPARISONS) {
        return kept;
    }

    const width = columns + 1;
    const lengths = new Uint32Array((rows + 1) * width);
    for (let i = rows - 1; i >= 0; i--) {
        for (let j = columns - 1; j >= 0; j--) {
            lengths[i * width + j] = before[start + i] === after[start + j]
                ? lengths[(i + 1) * width + j + 1] + 1
                : Math.max(lengths[(i + 1) * width + j], lengths[i * width + j + 1]);
        }
    }
    for (let i = 0, j = 0; i < rows && j < columns;) {
        if (before[start + i] === after[start + j]) {
            kept[start + j++] = start + i++;
        } else if (lengths[(i + 1) * width + j] >= lengths[i * width + j + 1]) {
            i++;
        } else {
            j++;
        }
    }
    return kept;
}

/** The changed places: the old blocks that go, the new ones that come, and the kept block they stand before (null: the end). */
function changedPlaces(oldBlocks, newBlocks, kept) {
    const places = [];
    let removed = [];
    let added = [];
    let next = 0;
    const close = (before) => {
        if (removed.length > 0 || added.length > 0) {
            places.push({ removed, added, before });
            removed = [];
            added = [];
        }
    };
    newBlocks.forEach((block, index) => {
        if (kept[index] < 0) {
            added.push(block);
            return;
        }
        while (next < kept[index]) {
            removed.push(oldBlocks[next++]);
        }
        close(oldBlocks[next++]);
    });
    while (next < oldBlocks.length) {
        removed.push(oldBlocks[next++]);
    }
    close(null);
    return places;
}

/** An invisible copy of the viewer's box: diagrams and code are drawn in it with the width, zoom and styles of the document. */
function createStaging(entry) {
    const staging = document.createElement('div');
    staging.className = 'markdown-diff-viewer markdown-body markdown-update-staging';
    staging.setAttribute('aria-hidden', 'true');
    const zoom = getPreviewZoom();
    const box = entry.el.getBoundingClientRect();
    staging.style.zoom = entry.el.style.zoom;
    staging.style.width = `${box.width / zoom}px`;
    staging.style.height = `${box.height / zoom}px`;
    entry.el.parentElement.appendChild(staging);
    return staging;
}

/** An image has its height only once it is decoded. One that does not answer is not waited for longer than a moment. */
function decodeImagesIn(root) {
    const images = Array.from(root.querySelectorAll('img[src]'));
    if (images.length === 0) {
        return Promise.resolve();
    }
    return Promise.race([
        Promise.all(images.map((img) => img.decode().catch(() => {}))),
        new Promise((resolve) => setTimeout(resolve, UPDATE_IMAGE_WAIT_MS)),
    ]);
}

function heldSelection(entry) {
    const selection = window.getSelection?.();
    if (!selection || selection.isCollapsed || !selection.rangeCount) {
        return null;
    }
    const range = selection.getRangeAt(0);
    return range.intersectsNode(entry.el) ? range : null;
}

/** True when the update would take away text the user has selected. */
function isSelectionInTheWay(entry, places) {
    const range = heldSelection(entry);
    if (!range) {
        return false;
    }
    // With search open the matches are marked again in every block, which breaks a selection anywhere.
    return entry.findOpen
        || places.some((place) => place.removed.some((block) => blockNodes(block).some((node) => range.intersectsNode(node))));
}

function stopWaitingForSelection(entry) {
    if (entry.onSelectionChange) {
        document.removeEventListener('selectionchange', entry.onSelectionChange);
        entry.onSelectionChange = null;
    }
}

/** Asks the page for the update again once nothing is selected. The page reads the document then, so it is the current one. */
function waitForSelection(entry) {
    stopWaitingForSelection(entry);
    entry.onSelectionChange = () => {
        if (!heldSelection(entry)) {
            stopWaitingForSelection(entry);
            entry.dotNetRef?.invokeMethodAsync('ResumeUpdateAsync').catch(() => {});
        }
    };
    document.addEventListener('selectionchange', entry.onSelectionChange);
}

function elementsOf(nodes) {
    return nodes.filter((node) => node.nodeType === 1);
}

function findIn(nodes, selector) {
    return elementsOf(nodes).flatMap((node) => [
        ...(node.matches(selector) ? [node] : []),
        ...node.querySelectorAll(selector),
    ]);
}

/**
 * The block that must not move: the first unchanged one on screen. When none is on screen, the nearest one above, so
 * that what changed above it still does not move the text.
 */
function findAnchor(entry, keptBlocks) {
    const view = entry.el.getBoundingClientRect();
    let anchor = null;
    for (const block of keptBlocks) {
        const [node] = elementsOf(blockNodes(block));
        const box = node?.getBoundingClientRect();
        if (!box || box.height === 0) {
            continue;
        }
        if (box.bottom > view.top) {
            return box.top < view.bottom ? { node, top: box.top } : anchor;
        }
        anchor = { node, top: box.top };
    }
    return anchor;
}

function restoreAnchor(entry, anchor, scrollTop) {
    if (!anchor) {
        entry.el.scrollTop = scrollTop;
    }
    // The second pass takes what rounding left over.
    for (let pass = 0; anchor && pass < 2; pass++) {
        const moved = anchor.node.getBoundingClientRect().top - anchor.top;
        if (Math.abs(moved) < 0.5) {
            break;
        }
        entry.el.scrollTop += moved / getPreviewZoom();
    }
    entry.scrollTop = entry.el.scrollTop;
}

function blockMarkerOf(entry, node) {
    let top = node;
    while (top && top.parentNode !== entry.el) {
        top = top.parentNode;
    }
    while (top && !isBlockMarker(top)) {
        top = top.previousSibling;
    }
    return top;
}

/** Which match is the current one, as "the n-th match of its block": the numbers change when text above it does. */
function rememberFindMatch(entry) {
    const current = entry.findMarks[entry.findIndex];
    if (!entry.findOpen || !current) {
        return null;
    }
    const marker = blockMarkerOf(entry, current);
    const inBlock = entry.findMarks.filter((mark) => blockMarkerOf(entry, mark) === marker);
    return { marker, ordinal: inBlock.indexOf(current), index: entry.findIndex };
}

/** Finds the matches again after an update, without scrolling to one. */
function refreshFindInPlace(entry, remembered) {
    // Text typed a moment ago is searched for by its own timer.
    if (!entry.findOpen || entry.findDebounce) {
        entry.findMarks = [];
        entry.findIndex = -1;
        return;
    }
    applyFind(entry, { reveal: false });
    if (!remembered || entry.findMarks.length === 0) {
        return;
    }
    const inBlock = entry.findMarks.filter((mark) => blockMarkerOf(entry, mark) === remembered.marker);
    const same = inBlock[Math.min(remembered.ordinal, inBlock.length - 1)];
    entry.findIndex = same ? entry.findMarks.indexOf(same) : Math.min(remembered.index, entry.findMarks.length - 1);
    entry.findMarks[entry.findIndex].classList.add(FIND_MARK_CURRENT);
    updateFindUi(entry);
}

/** A half-written diagram can not be drawn: the last good one takes its place until the next version can. */
function keepLastGoodDiagrams(removedNodes, addedNodes) {
    const before = findIn(removedNodes, '.mermaid-panzoom, .mermaid-error');
    const after = findIn(addedNodes, '.mermaid-panzoom, .mermaid-error');
    // Another number of diagrams: which one is which is not known.
    if (before.length !== after.length) {
        return;
    }
    after.forEach((failed, index) => {
        const good = before[index];
        if (!failed.matches('.mermaid-error') || !good.matches('.mermaid-panzoom--ready')) {
            return;
        }
        // The error is two elements, the caption and the source below it.
        failed.nextElementSibling?.remove();
        failed.replaceWith(good);
    });
}

function fadeIn(node) {
    // Code has an opaque background of its own inside its frame.
    const target = node.matches('.markdown-code-block') ? node.querySelector('pre') : node;
    target.classList.add(UPDATE_FADE_CLASS);
    window.setTimeout(() => target.classList.remove(UPDATE_FADE_CLASS), UPDATE_FADE_MS + 100);
}

/** Replaces the changed blocks. Runs without a pause, so the browser paints the document only before and after it. */
function swapBlocks(entry, newBlocks, kept, places, isOtherVersion) {
    const el = entry.el;
    const oldBlocks = entry.blocks;
    const scrollTop = el.scrollTop;
    const anchor = findAnchor(entry, kept.filter((index) => index >= 0).map((index) => oldBlocks[index]));
    const remembered = rememberFindMatch(entry);
    const change = collectChangeNodes(el)[entry.changeIndex];
    unwrapFindMarks(el);
    // The browser would correct the scroll position as well, on top of restoreAnchor.
    el.style.overflowAnchor = 'none';

    if (oldBlocks.length === 0) {
        el.innerHTML = '';
    }
    const inserted = [];
    for (const place of places) {
        const removedNodes = place.removed.flatMap((block) => [block.marker, ...blockNodes(block)]);
        if (!isOtherVersion) {
            keepLastGoodDiagrams(removedNodes, place.added.flatMap(blockNodes));
        }
        // A diagram that is kept has left the document already.
        for (const node of removedNodes.filter((node) => node.parentNode === el)) {
            node.remove();
        }
        const addedNodes = place.added.flatMap((block) => [block.marker, ...blockNodes(block)]);
        for (const node of addedNodes) {
            el.insertBefore(node, place.before?.marker ?? null);
        }
        inserted.push(...elementsOf(addedNodes));
    }

    entry.blocks = newBlocks.map((block, index) => (kept[index] < 0 ? block : oldBlocks[kept[index]]));
    if (entry.blocks.length === 0) {
        el.innerHTML = NOTHING_TO_PREVIEW;
    }

    for (const frame of findIn(inserted, '.mermaid-panzoom')) {
        sizeMermaidFrame(frame);
        frame.dispatchEvent(new Event(MERMAID_REFIT_EVENT));
    }
    refreshFindInPlace(entry, remembered);
    const changes = collectChangeNodes(el);
    entry.changeIndex = change?.isConnected ? changes.indexOf(change) : Math.min(entry.changeIndex, changes.length - 1);
    restoreAnchor(entry, anchor, scrollTop);
    if (!isOtherVersion) {
        inserted.forEach(fadeIn);
    }
    requestAnimationFrame(() => requestAnimationFrame(() => {
        el.style.overflowAnchor = '';
    }));
}

/**
 * Shows a new version of the document on screen by replacing only the blocks that changed.
 * @param isolateDiagrams As for setHtml. A diagram that was drawn in the other way is drawn again.
 * @param isOtherVersion True: not a newer text of what is read, but the same file at another commit. It is shown also when a selection is
 * lost by it, nothing fades in, and a diagram that cannot be drawn does not keep the one of the version before.
 * @returns True when the document shows this HTML. False when it does not: another document or a newer version was
 * set meanwhile, or selected text would be lost. In the last case the page is asked for the update again.
 */
export async function updateHtml(elementId, html, positionKey, isolateDiagrams, isOtherVersion) {
    const entry = viewers.get(elementId);
    if (!entry || entry.positionKey === null || entry.positionKey !== positionKey) {
        return false;
    }

    const isIsolated = isolateDiagrams !== false;
    const update = ++entry.updateVersion;
    const content = entry.contentVersion;
    const isCurrent = () => viewers.get(elementId) === entry
        && update === entry.updateVersion && content === entry.contentVersion;
    stopWaitingForSelection(entry);
    // The document may still be drawing its own diagrams.
    await entry.drawing;
    if (!isCurrent()) {
        return false;
    }

    // Parsed without loading anything: the images of an unchanged block are not fetched again.
    const template = document.createElement('template');
    template.innerHTML = html || '';
    const blocks = splitBlocks(template.content);
    const isDrawnAgain = isIsolated !== entry.isIsolated;
    const kept = matchBlocks(
        entry.blocks.map((block) => (isDrawnAgain && MERMAID_FENCE.test(block.html) ? null : block.html)), blocks.map((block) => block.html));
    if (blocks.length === entry.blocks.length && !kept.includes(-1)) {
        entry.isIsolated = isIsolated;
        return true;
    }

    const staging = createStaging(entry);
    try {
        const changed = blocks.filter((_, index) => kept[index] < 0);
        for (const { node } of changed) {
            staging.appendChild(node);
        }
        const drawn = new Map(changed.map((block, index) => [block, index]));
        const marked = markBlocks(staging, changed);
        const newBlocks = blocks.map((block) => (drawn.has(block) ? marked[drawn.get(block)] : block));
        openSafeLinks(staging);
        attachBrokenImageFallbacks(staging);
        attachCodeCopy(staging);
        await Promise.all([highlightCodeIn(staging), renderMermaidIn(entry, isIsolated, staging), decodeImagesIn(staging)]);
        if (!isCurrent()) {
            return false;
        }

        const places = changedPlaces(entry.blocks, newBlocks, kept);
        if (!isOtherVersion && isSelectionInTheWay(entry, places)) {
            waitForSelection(entry);
            return false;
        }
        if (isOtherVersion) {
            closeMermaidLightbox();
        }
        entry.isIsolated = isIsolated;
        swapBlocks(entry, newBlocks, kept, places, isOtherVersion);
        return true;
    } finally {
        staging.remove();
    }
}

/** Scrolls the document shown to one of its headings (the id as the page resolved it). */
export function scrollToHeading(elementId, headingId) {
    const entry = viewers.get(elementId);
    if (entry) {
        scrollToHeadingIn(entry, headingId);
    }
}

/** @param forgetPositions True when the documents that were read are gone (another Workspace or Feature). */
export function clear(elementId, forgetPositions) {
    const entry = viewers.get(elementId);
    if (!entry) {
        return;
    }

    rememberPosition(entry);
    entry.positionKey = null;
    if (forgetPositions) {
        entry.positions.clear();
    }
    entry.contentVersion++;
    stopWaitingForSelection(entry);
    entry.blocks = [];
    closeMermaidLightbox();
    closeDiagramFrames(entry);
    cancelFindDebounce(entry);
    unwrapFindMarks(entry.el);
    entry.el.innerHTML = '';
    entry.changeIndex = -1;
    entry.findMarks = [];
    entry.findIndex = -1;
    updateFindUi(entry);
}

// Both return false, without moving, when already on the last (next) / first (previous) change and
// wrap is off, so the caller can continue into the adjacent file instead of circling in this one.
export function goToNextChange(elementId, wrap) {
    const entry = viewers.get(elementId);
    if (!entry) {
        return false;
    }

    const nodes = collectChangeNodes(entry.el).filter((n) => n.isConnected);
    if (nodes.length === 0 || (!wrap && entry.changeIndex >= nodes.length - 1)) {
        return false;
    }

    entry.changeIndex = (entry.changeIndex + 1) % nodes.length;
    const node = nodes[entry.changeIndex];
    try {
        node.scrollIntoView({ block: 'center', behavior: 'smooth' });
        flashChange(node);
    } catch {
        /* ignore - preview must stay usable even if a change node is odd */
    }

    return true;
}

export function goToPreviousChange(elementId, wrap) {
    const entry = viewers.get(elementId);
    if (!entry) {
        return false;
    }

    const nodes = collectChangeNodes(entry.el).filter((n) => n.isConnected);
    if (nodes.length === 0 || (!wrap && entry.changeIndex === 0)) {
        return false;
    }

    entry.changeIndex = entry.changeIndex <= 0 ? nodes.length - 1 : entry.changeIndex - 1;
    const node = nodes[entry.changeIndex];
    try {
        node.scrollIntoView({ block: 'center', behavior: 'smooth' });
        flashChange(node);
    } catch {
        /* ignore - preview must stay usable even if a change node is odd */
    }

    return true;
}

export function dispose(elementId) {
    const entry = viewers.get(elementId);
    if (!entry) {
        return;
    }

    entry.contentVersion++;
    stopWaitingForSelection(entry);
    closeMermaidLightbox();
    closeDiagramFrames(entry);
    cancelFindDebounce(entry);
    unwrapFindMarks(entry.el);
    entry.widget?.remove();
    entry.el.removeEventListener('click', entry.onLinkClick);
    entry.el.removeEventListener('scroll', entry.onScroll);
    entry.dotNetRef = null;
    entry.el.removeEventListener('wheel', onPreviewWheel);
    entry.el.innerHTML = '';
    viewers.delete(elementId);
    if (viewers.size === 0) {
        releaseFindKeyListener();
    }
}
