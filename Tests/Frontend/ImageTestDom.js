"use strict";

/**
 * Emulates the small DOM surface needed to exercise production image modules without network or packages.
 */
class ImageTestNode {
    /**
     * Creates an independent element and its browser-like state.
     *
     * @param {string} tag - HTML tag name to create.
     */
    constructor(tag = "div") {
        this.tagName = tag.toUpperCase();
        this.dataset = {};
        this.attrs = {};
        this.events = {};
        this.children = [];
        this.parentElement = null;
        this.className = "";
        this.hidden = false;
        this.open = false;
        this.disabled = false;
        this.complete = false;
        this.naturalWidth = 0;
        this.clientWidth = 200;
        this.offsetWidth = 80;
        this.offsetLeft = 0;
        this.classList = {
            add: (...names) => this.classes(names, true),
            remove: (...names) => this.classes(names, false),
            contains: name => this.className.split(" ").includes(name)
        };
    }

    /**
     * Updates reusable class names.
     *
     * @param {string[]} names - Class names to update.
     * @param {boolean} add - Whether to add rather than remove the supplied class names.
     * @returns {void} Does not return a value.
     */
    classes(names, add) {
        const set = new Set(this.className.split(" ").filter(Boolean));

        for (const name of names) {
            add ? set.add(name) : set.delete(name);
        }

        this.className = [...set].join(" ");
    }

    /**
     * Resolves attribute names to their data-set equivalents.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {string} The corresponding dataset property name.
     */
    dataKey(name) {
        return name.slice(5).replace(/-([a-z])/g, (_all, letter) => letter.toUpperCase());
    }

    /**
     * Records semantic attributes.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    setAttribute(name, value) {
        if (name.startsWith("data-")) {
            this.dataset[this.dataKey(name)] = String(value);
        } else {
            this.attrs[name] = String(value);
        }
    }

    /**
     * Reads semantic attributes.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {string|null} The stored attribute value, or null when absent.
     */
    getAttribute(name) {
        if (name.startsWith("data-")) {
            return this.dataset[this.dataKey(name)] ?? null;
        }

        return this.attrs[name] ?? null;
    }

    /**
     * Checks explicit attributes and native dialog open state.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {boolean} Whether the attribute is present.
     */
    hasAttribute(name) {
        return name === "open" ? this.open : this.getAttribute(name) !== null;
    }

    /**
     * Removes attributes.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {void} Does not return a value.
     */
    removeAttribute(name) {
        delete this.attrs[name];
    }

    /**
     * Matches the limited selectors used by production image modules.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {boolean} Whether this node matches the supported selector.
     */
    matches(selector) {
        const tag = selector.match(/^[a-z]+/i)?.[0];

        if (tag && this.tagName !== tag.toUpperCase()) return false;

        for (const match of selector.matchAll(/\.([\w-]+)/g)) {
            if (!this.classList.contains(match[1])) return false;
        }

        for (const match of selector.matchAll(/\[([^=\]]+)(?:="([^"]*)")?\]/g)) {
            if (!this.hasAttribute(match[1])) return false;

            if (match[2] !== undefined && this.getAttribute(match[1]) !== match[2]) {
                return false;
            }
        }

        return true;
    }

    /**
     * Finds descendants in document order.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {ImageTestNode[]} Matching fixture descendants in their returned order.
     */
    querySelectorAll(selector) {
        const result = [];

        for (const child of this.children) {
            if (child.matches(selector)) {
                result.push(child);
            }

            result.push(...child.querySelectorAll(selector));
        }

        return result;
    }

    /**
     * Gets the first matching descendant.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {ImageTestNode|null} The matching fixture node, or the fixture-specific missing value.
     */
    querySelector(selector) {
        return this.querySelectorAll(selector)[0] || null;
    }

    /**
     * Finds a closest matching ancestor.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {ImageTestNode|null} The matching fixture node or null.
     */
    closest(selector) {
        return this.matches(selector) ? this : this.parentElement?.closest(selector) || null;
    }

    /**
     * Adds nodes without interpreting text as HTML.
     *
     * @param {...ImageTestNode} nodes - Nodes to append in their supplied order.
     * @returns {void} Does not return a value.
     */
    append(...nodes) {
        for (const item of nodes) {
            item.parentElement = this;
            this.children.push(item);
        }
    }

    /**
     * Replaces dynamic content.
     *
     * @param {...ImageTestNode} nodes - Nodes to append in their supplied order.
     * @returns {void} Does not return a value.
     */
    replaceChildren(...nodes) {
        for (const child of this.children) {
            child.parentElement = null;
        }

        this.children = [];
        this.append(...nodes);
    }

    /**
     * Removes only this node.
     *
     * @returns {void} Does not return a value.
     */
    remove() {
        if (this.parentElement) {
            this.parentElement.children.splice(this.parentElement.children.indexOf(this), 1);
        }

        this.parentElement = null;
    }

    /**
     * Tests collection membership.
     *
     * @param {ImageTestNode} item - Node whose membership should be checked.
     * @returns {boolean} Whether the node belongs to this subtree.
     */
    contains(item) {
        return item === this || this.children.some(child => child.contains(item));
    }

    /**
     * Checks whether focus restoration remains valid.
     *
     * @returns {boolean} Whether the node is connected to the fixture document.
     */
    get isConnected() {
        return document.body.contains(this);
    }

    /**
     * Records actual event listeners.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {Function} handler - Handler registered for the event.
     * @returns {void} Does not return a value.
     */
    addEventListener(name, handler) {
        (this.events[name] ||= []).push(handler);
    }

    /**
     * Dispatches a controllable native-like event.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {object} details - Additional event properties to dispatch.
     * @returns {object} The dispatched event and its observable cancellation state.
     */
    emit(name, details = {}) {
        const event = {
            target: this,
            currentTarget: this,

            /**
             * Records cancellation on the synthetic event.
             *
             * @returns {void} Does not return a value.
             */
            preventDefault() {
                this.prevented = true;
            },

            /**
             * Records stopped propagation on the synthetic event.
             *
             * @returns {void} Does not return a value.
             */
            stopPropagation() {
                this.stopped = true;
            },
            ...details
        };

        for (const handler of this.events[name] || []) {
            handler(event);
        }

        return event;
    }

    /**
     * Captures keyboard focus.
     *
     * @returns {void} Does not return a value.
     */
    focus() {
        document.activeElement = this;
    }

    /**
     * Opens a modal without loading external resources.
     *
     * @returns {void} Does not return a value.
     */
    showModal() {
        this.open = true;
    }

    /**
     * Emulates Escape and explicit close feedback.
     *
     * @returns {void} Does not return a value.
     */
    close() {
        this.open = false;
        this.emit("close");
    }

    /**
     * Records horizontal-only scrolling.
     *
     * @param {object} value - Native-shaped horizontal scroll options to record.
     * @returns {void} Does not return a value.
     */
    scrollTo(value) {
        this.lastScroll = value;
    }

    /**
     * Provides geometry for deterministic drag boundaries.
     *
     * @returns {object} The fixed geometry used by interaction tests.
     */
    getBoundingClientRect() {
        return {
            left: 0,
            top: 0,
            width: 100,
            height: 100,
            bottom: 100
        };
    }

    /**
     * Records touch capture.
     *
     * @param {number} id - Identifier of the affected record.
     * @returns {void} Does not return a value.
     */
    setPointerCapture(id) {
        this.captured = id;
    }

    /**
     * Safely stores literal text.
     *
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    set textContent(value) {
        this.text = String(value);
        this.children = [];
    }

    /**
     * Reads rendered names and feedback.
     *
     * @returns {string} The combined literal text of this node and its descendants.
     */
    get textContent() {
        return (this.text || "") + this.children.map(child => child.textContent).join("");
    }
}

const document = {
    body: new ImageTestNode("body"),
    activeElement: null,
    createElement: tag => new ImageTestNode(tag),
    querySelectorAll: selector => document.body.querySelectorAll(selector),
    querySelector: selector => document.body.querySelector(selector)
};
const window = {
    events: {},

    /**
     * Records a listener for controlled event dispatch.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {Function} handler - Handler registered for the event.
     * @returns {void} Does not return a value.
     */
    addEventListener(name, handler) {
        (this.events[name] ||= []).push(handler);
    }
};

/**
 * Provides observable read cancellation without performing network operations.
 */
window.AbortController = class {
    /**
     * Creates one independent request lifetime.
     */
    constructor() {
        this.signal = { aborted: false };
    }

    /**
     * Marks only this lifetime as cancelled.
     *
     * @returns {void} Does not return a value.
     */
    abort() {
        this.signal.aborted = true;
    }
};

/**
 * Loads actual repository source under macOS JavaScriptCore or Node.
 *
 * @param {string} path - Repository file or route path to use.
 * @returns {void} Does not return a value.
 */
function runImageSource(path) {
    if (typeof load === "function") {
        load(path);
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync(path, "utf8"));
    }
}
