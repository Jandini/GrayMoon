// Draws Mermaid diagrams of documents from the history of a repository. Mermaid loads what a diagram names (an image
// shape, HTML in a label, a style) while it draws, so the result is too late to look at. It runs in a frame that can load
// nothing: the sandbox gives it an origin of its own, away from this page, and its policy allows only this copy of
// Mermaid, inline styles, and images and fonts that are written as data. What comes back is text from a place nobody
// vouches for: it is shown as an image, which runs and loads nothing, and never becomes a part of the page.

const MERMAID_SRC = '/mermaid/mermaid.min.js';
const DRAW_TIMEOUT_MS = 15000;
const MAX_SVG_CHARS = 8 * 1024 * 1024;
const MAX_ERROR_CHARS = 500;

function randomId() {
    return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}

/** Runs in the frame, from its text: it can use nothing of this file. */
function frameMain() {
    let blocked = false;
    let reported = null;
    // 'inline' and 'eval' are not addresses: nothing of the diagram is missing without them.
    document.addEventListener('securitypolicyviolation', (e) => {
        blocked = blocked || /^(https?|wss?|ftp|file)\b/i.test(e.blockedURI);
        if (e.blockedURI === 'gm-end') {
            reported?.();
        }
    });

    // Reports come in the order of what was asked for. The policy refuses this address too, whose scheme nobody knows, so when its report is there
    // all earlier ones are, and a frame without its policy never answers.
    const everythingReported = () => new Promise((resolve) => {
        reported = resolve;
        new Image().src = 'gm-end:x';
    });

    // Mermaid gives up on a diagram when an image of it cannot be loaded. It gets an empty one, and the rest is drawn.
    const decode = HTMLImageElement.prototype.decode;
    HTMLImageElement.prototype.decode = function () {
        return decode.call(this).catch(() => {
            this.src = 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="80" height="80"/>');
            return decode.call(this);
        });
    };

    async function draw({ id, source, config }) {
        blocked = false;
        const host = document.body.appendChild(document.createElement('div'));
        try {
            window.mermaid.initialize(config);
            host.innerHTML = (await window.mermaid.render('gm-diagram', source)).svg;
            const svg = host.querySelector('svg');
            // Some kinds of diagram have no viewBox. Without one an image could not be scaled.
            if (!svg.hasAttribute('viewBox')) {
                const { x, y, width, height } = svg.getBBox();
                svg.setAttribute('viewBox', `${x} ${y} ${width} ${height}`);
            }
            const box = svg.viewBox.baseVal;
            // An image has the size that is written in it; "100%" is none.
            svg.setAttribute('width', box.width);
            svg.setAttribute('height', box.height);
            svg.style.maxWidth = '';
            // What the styles name is asked for with the layout.
            svg.getBoundingClientRect();
            await everythingReported();
            return { id, svg: new XMLSerializer().serializeToString(svg), blocked };
        } catch (err) {
            return { id, error: String(err?.message ?? err) };
        } finally {
            host.remove();
        }
    }

    window.addEventListener('message', (e) => {
        if (e.source === window.parent) {
            e.ports[0].onmessage = async (request) => window.parent.postMessage(await draw(request.data), '*');
        }
    }, { once: true });
}

function frameDocument() {
    const nonce = randomId();
    const policy = [
        "default-src 'none'",
        `script-src 'nonce-${nonce}'`,
        "style-src 'unsafe-inline'",
        'img-src data:',
        'font-src data:',
        "base-uri 'none'",
        "form-action 'none'",
    ].join('; ');
    return `<!DOCTYPE html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="${policy}">`
        + `<script nonce="${nonce}" src="${MERMAID_SRC}"></script><script nonce="${nonce}">(${frameMain})()</script></head><body></body></html>`;
}

/** The answer to one request, checked. Everything else the frame says is an error. */
function readAnswer(data) {
    if (typeof data.svg === 'string' && data.svg.startsWith('<svg') && data.svg.length <= MAX_SVG_CHARS) {
        return { svg: data.svg, blocked: data.blocked === true };
    }
    throw new Error(typeof data.error === 'string' ? data.error.slice(0, MAX_ERROR_CHARS) : 'The diagram could not be drawn.');
}

/** @returns An image of the SVG. It loads nothing and runs nothing, whatever is in it. */
async function toImage(svg) {
    const image = document.createElement('img');
    image.className = 'mermaid-image';
    image.alt = 'Diagram';
    image.draggable = false;
    await new Promise((resolve, reject) => {
        image.onload = resolve;
        image.onerror = () => reject(new Error('The diagram could not be shown.'));
        image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg);
    });
    return image;
}

/**
 * A frame that draws one diagram after the other. It is there from the first diagram until close().
 * @param config Of Mermaid.
 */
export function openDiagramFrame(config) {
    let frame = null;
    // Ends in the document that was loaded first. A message to the window would go to whatever is in the frame.
    let requests = null;
    let cancel = null;
    let isClosed = false;

    function removeFrame() {
        requests?.close();
        requests = null;
        frame?.remove();
        frame = null;
    }

    function openFrame() {
        const opened = document.createElement('iframe');
        opened.setAttribute('sandbox', 'allow-scripts');
        opened.setAttribute('aria-hidden', 'true');
        opened.tabIndex = -1;
        // Invisible and not "display: none", because Mermaid measures its labels; and inside of the window, because the
        // browser slows down the timers of a frame outside of it, which some layouts of Mermaid wait for.
        opened.style.cssText = `position:fixed;left:0;top:0;width:${document.body.clientWidth || 1200}px;height:800px;border:0;visibility:hidden;`;
        opened.srcdoc = frameDocument();
        // What is asked before the document is there waits in the channel.
        const { port1, port2 } = new MessageChannel();
        opened.onload = () => {
            opened.onload = () => {
                // Another document. No policy can forbid a frame to go somewhere else, so this one is over.
                if (frame === opened) {
                    removeFrame();
                    cancel?.('The diagram could not be drawn.');
                }
            };
            opened.contentWindow.postMessage(null, '*', [port2]);
        };
        frame = opened;
        requests = port1;
        document.body.appendChild(opened);
    }

    function ask(source) {
        const id = randomId();
        return new Promise((resolve, reject) => {
            const onMessage = (e) => {
                if (frame && e.source === frame.contentWindow && e.origin === 'null' && e.data?.id === id) {
                    finish(resolve, e.data);
                }
            };
            const timer = setTimeout(() => {
                // It may hang for good: the next diagram gets a new one.
                removeFrame();
                finish(reject, new Error('The diagram took too long to draw.'));
            }, DRAW_TIMEOUT_MS);
            const finish = (settle, value) => {
                clearTimeout(timer);
                window.removeEventListener('message', onMessage);
                cancel = null;
                settle(value);
            };
            cancel = (message) => finish(reject, new Error(message));
            window.addEventListener('message', onMessage);
            if (!frame) {
                openFrame();
            }
            requests.postMessage({ id, source, config });
        });
    }

    return {
        /** @returns The image, and whether something the diagram names was not loaded. Fails with a message for the reader. */
        async draw(source) {
            if (isClosed) {
                throw new Error('The document is no longer shown.');
            }
            const { svg, blocked } = readAnswer(await ask(source));
            return { image: await toImage(svg), blocked };
        },
        close() {
            isClosed = true;
            removeFrame();
            cancel?.('The document is no longer shown.');
        },
    };
}
