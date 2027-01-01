// The part of the browser's DOM that MarkdownDiffViewer.razor.js uses, for MarkdownViewerUpdateTests. A block of the
// viewer is 20 high (a diagram as high as its style says) and the pane is 100 high.
/** Changes of the page itself; what is built apart from it does not count. */
var gmWrites = 0;
var gmFrameQueue = [];
var gmSelectionHandlers = [];
var gmSelected = null;

class GmNode {
    constructor(type) { this.nodeType = type; this.childNodes = []; this.parentNode = null; }
    get parentElement() { return this.parentNode; }
    get isConnected() { return this === document.body || (!!this.parentNode && this.parentNode.isConnected); }
    sibling(step) { return this.parentNode ? this.parentNode.childNodes[this.parentNode.childNodes.indexOf(this) + step] ?? null : null; }
    get nextSibling() { return this.sibling(1); }
    get previousSibling() { return this.sibling(-1); }
    elementSibling(step) {
        let node = this.sibling(step);
        while (node && node.nodeType !== 1) node = node.sibling(step);
        return node;
    }
    get nextElementSibling() { return this.elementSibling(1); }
    get previousElementSibling() { return this.elementSibling(-1); }
    remove() {
        if (!this.parentNode) return;
        if (this.isConnected) gmWrites++;
        this.parentNode.childNodes.splice(this.parentNode.childNodes.indexOf(this), 1);
        this.parentNode = null;
    }
    insertBefore(node, before) {
        node.remove();
        if (this.isConnected) gmWrites++;
        if (before && before.parentNode !== this) throw new Error('insertBefore: not a child');
        this.childNodes.splice(before ? this.childNodes.indexOf(before) : this.childNodes.length, 0, node);
        node.parentNode = this;
        return node;
    }
    appendChild(node) { return this.insertBefore(node, null); }
    replaceWith(...nodes) {
        if (!this.parentNode) return;
        for (const node of nodes) this.parentNode.insertBefore(node, this);
        this.remove();
    }
    contains(node) { return node === this || (!!node && this.contains(node.parentNode)); }
    get textContent() { return this.nodeType === 3 ? this.nodeValue : this.nodeType === 8 ? '' : this.childNodes.map((n) => n.textContent).join(''); }
    set textContent(value) { this.innerHTML = ''; this.appendChild(gmTextNode(value)); }
}

function gmTextNode(value) { const node = new GmNode(3); node.nodeValue = value; return node; }

class GmElement extends GmNode {
    constructor(tag) {
        super(1);
        this.tagName = tag.toUpperCase();
        this.attributes = {};
        this.style = {};
        this.dataset = {};
        this.scroll = 0;
        const element = this;
        this.classList = {
            get names() { return (element.attributes.class ?? '').split(' ').filter(Boolean); },
            contains(name) { return this.names.includes(name); },
            add(name) { if (!this.contains(name)) element.attributes.class = [...this.names, name].join(' '); },
            remove(name) { element.attributes.class = this.names.filter((n) => n !== name).join(' '); },
            toggle(name, on) { if (on) this.add(name); else this.remove(name); },
        };
    }
    get className() { return this.attributes.class ?? ''; }
    set className(value) { this.attributes.class = value; }
    getAttribute(name) { return this.attributes[name] ?? null; }
    setAttribute(name, value) { this.attributes[name] = value; }
    removeAttribute(name) { delete this.attributes[name]; }
    addEventListener() {}
    removeEventListener() {}
    dispatchEvent() {}
    get outerHTML() {
        const tag = this.tagName.toLowerCase();
        const attributes = Object.entries(this.attributes).map(([name, value]) => ` ${name}="${value}"`).join('');
        return `<${tag}${attributes}>${this.childNodes.map((n) => n.outerHTML ?? n.nodeValue).join('')}</${tag}>`;
    }
    set innerHTML(html) {
        const target = this.content ?? this;
        for (const node of [...target.childNodes]) node.remove();
        let open = target;
        for (const [, close, tag, attributes, text] of html.matchAll(/<(\/?)([a-z0-9]+)([^>]*)>|([^<]+)/g)) {
            if (text !== undefined) {
                open.appendChild(gmTextNode(text));
            } else if (close) {
                open = open.parentNode;
            } else {
                const element = new GmElement(tag);
                for (const [, name, value] of attributes.matchAll(/([a-z-]+)="([^"]*)"/g)) element.attributes[name] = value;
                open.appendChild(element);
                if (tag !== 'input') open = element;
            }
        }
    }
    // Simple selectors only: tag, classes and one attribute, separated by commas. Any other one matches nothing.
    matches(selector) {
        return selector.split(',').some((part) => {
            const match = /^([a-z0-9]*)((?:\.[\w-]+)*)(?:\[([a-z]+)\])?$/.exec(part.trim());
            return !!match
                && (!match[1] || match[1].toUpperCase() === this.tagName)
                && match[2].split('.').filter(Boolean).every((name) => this.classList.contains(name))
                && (!match[3] || this.attributes[match[3]] !== undefined);
        });
    }
    closest(selector) { return this.matches(selector) ? this : this.parentNode?.closest?.(selector) ?? null; }
    querySelectorAll(selector) {
        return this.childNodes.filter((n) => n.nodeType === 1).flatMap((n) => [...(n.matches(selector) ? [n] : []), ...n.querySelectorAll(selector)]);
    }
    querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
    get layoutHeight() { return this.style.height ? parseFloat(this.style.height) : 20; }
    get scrollHeight() { return this.childNodes.filter((n) => n.nodeType === 1).reduce((sum, n) => sum + n.layoutHeight, 0); }
    get scrollTop() { return this.scroll; }
    set scrollTop(value) { this.scroll = Math.max(0, Math.min(value, Math.max(0, this.scrollHeight - 100))); }
    getBoundingClientRect() {
        if (this === gmViewer || this.classList.contains('markdown-diff-viewer')) return { top: 0, bottom: 100, left: 0, width: 500, height: 100 };
        let top = -(this.parentNode?.scrollTop ?? 0);
        for (let node = this.previousElementSibling; node; node = node.previousElementSibling) top += node.layoutHeight;
        return { top, bottom: top + this.layoutHeight, left: 0, width: 500, height: this.layoutHeight };
    }
}

var window = globalThis;
var gmViewer = null;
var NodeFilter = { SHOW_TEXT: 4, FILTER_REJECT: 2, FILTER_ACCEPT: 1 };
var Event = class { constructor(type) { this.type = type; } };
var document = {
    body: new GmElement('body'),
    createElement(tag) {
        const element = new GmElement(tag);
        if (tag === 'template') element.content = new GmElement('fragment');
        return element;
    },
    createComment(value) { const node = new GmNode(8); node.nodeValue = value; return node; },
    getElementById(id) { return id === 'viewer' ? gmViewer : null; },
    addEventListener(type, handler) { if (type === 'selectionchange') gmSelectionHandlers.push(handler); },
    removeEventListener(type, handler) { gmSelectionHandlers = gmSelectionHandlers.filter((h) => h !== handler); },
};
var getSelection = () => (gmSelected
    ? { isCollapsed: false, rangeCount: 1, getRangeAt: () => ({ intersectsNode: (n) => n.contains(gmSelected) || gmSelected.contains(n) }) }
    : { isCollapsed: true, rangeCount: 0 });
var getComputedStyle = () => ({});
var setTimeout = () => 0;
var clearTimeout = () => {};
var requestAnimationFrame = (callback) => { gmFrameQueue.push(callback); return 0; };
var console = { warn() {} };

const gmWrap = new GmElement('div');
document.body.appendChild(gmWrap);
gmViewer = new GmElement('div');
gmViewer.className = 'markdown-diff-viewer';
gmWrap.appendChild(gmViewer);

var gmPage = { calls: [], invokeMethodAsync(name) { this.calls.push(name); return Promise.resolve(); } };
var gmMermaid = {
    drawn: 0,
    wait: null,
    async render(id, source) {
        await this.wait;
        if (source === 'broken') throw new Error('Parse error');
        this.drawn++;
        return { svg: '<b>' + source + '</b>' };
    },
};

function gmBlocks() { return gmViewer.childNodes.filter((n) => n.nodeType === 1); }
function gmText() { return gmBlocks().map((n) => n.textContent).join('|'); }
function gmStagings() { return gmWrap.querySelectorAll('.markdown-update-staging').length; }
function gmSelect(node) { gmSelected = node; for (const handler of [...gmSelectionHandlers]) handler(); }
function gmFrames() { while (gmFrameQueue.length > 0) gmFrameQueue.shift()(); }
