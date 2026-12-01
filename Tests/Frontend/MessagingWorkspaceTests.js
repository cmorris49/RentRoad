"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
runImageSource("Tests/Frontend/MessagingResourceFixture.js");
runImageSource("wwwroot/js/localized-ui.js");
let checks = 0;

/**
 * Requires route, draft, subscription and viewport contracts to remain coherent under asynchronous
 *   navigation.
 *
 * @param {boolean} value - Condition that must hold for the assertion to pass.
 * @param {string} label - Accessible label or assertion description.
 * @returns {void} Does not return a value.
 */
function check(value, label) {
    if (!value) {
        throw new Error(label);
    }

    checks++;
}

/**
 * Provides URL resolution for deterministic JavaScriptCore tests without relying on a browser engine.
 */
var URL = class {
    /**
     * Resolves only ordinary absolute or root-relative test routes, preserving native origin/path
     *   comparisons.
     *
     * @param {string} value - Address to resolve against the fixture base URL.
     * @param {string} base - Base address for relative route resolution.
     */
    constructor(value, base) {
        const baseOrigin = base?.match(/^https?:\/\/[^/]+/)?.[0];

        this.href = /^https?:/.test(value) ? value : baseOrigin + value;
        this.origin = this.href.match(/^https?:\/\/[^/]+/)[0];
        this.pathname = this.href.slice(this.origin.length).split(/[?#]/)[0];
    }
};

window.location = { href: "https://rentroad.test/demo/messages/1", origin: "https://rentroad.test" };
window.history = {
    pushes: [],
    replacements: [],

    /**
     * Records forward navigation without accessing the browser.
     *
     * @param {unknown} _state - Unused history state supplied by the caller.
     * @param {string} _title - Unused history title supplied by the caller.
     * @param {string} url - Endpoint or address to use.
     * @returns {void} Does not return a value.
     */
    pushState(_state, _title, url) {
        this.pushes.push(url);
        window.location.href = url;
    },

    /**
     * Records replacement navigation without accessing the browser.
     *
     * @param {unknown} _state - Unused history state supplied by the caller.
     * @param {string} _title - Unused history title supplied by the caller.
     * @param {string} url - Endpoint or address to use.
     * @returns {void} Does not return a value.
     */
    replaceState(_state, _title, url) {
        this.replacements.push(url);
        window.location.href = url;
    }
};
window.AbortController = class {
    /**
     * Owns only cancellation state for a read-only navigation request.
     */
    constructor() {
        this.signal = { aborted: false };
    }

    /**
     * Records cancellation without touching a send operation.
     *
     * @returns {void} Does not return a value.
     */
    abort() {
        this.signal.aborted = true;
    }
};

/**
 * Supplies an isolated timer handle without starting a real interval.
 *
 * @returns {number} The controlled fixture result.
 */
window.setInterval = () => 1;

/**
 * Records or accepts timer disposal without a real interval.
 *
 * @returns {void} Does not return a value.
 */
window.clearInterval = () => { };

/**
 * Executes the supplied animation callback synchronously within the fixture.
 *
 * @param {Function} callback - Callback executed or retained by the fixture.
 * @returns {unknown} The controlled fixture result.
 */
window.requestAnimationFrame = callback => callback();
document.visibilityState = "visible";
document.documentElement = { lang: "en" };

/**
 * Registers only the fixture event behavior required by this scenario.
 *
 * @returns {void} Does not return a value.
 */
document.addEventListener = () => { };
document.body.style = {
    values: {},

    /**
     * Records a CSS property on the isolated style fixture.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    setProperty(name, value) {
        this.values[name] = value;
    }
};
Object.defineProperty(ImageTestNode.prototype, "childNodes", {
    /**
     * Returns the fixture child nodes exposed to the workspace.
     *
     * @returns {ImageTestNode[]} The fixture child nodes.
     */
    get() {
        return this.children;
    }
});
const lifecycle = [];

/**
 * Isolates the workspace coordinator from already-tested message persistence/retry/history internals.
 */
class PageFixture {
    /**
     * Binds actual textarea/button nodes from the supplied panel.
     *
     * @param {object} root - Isolated root supplied by the fixture.
     * @param {object} config - Server-provided configuration for this component.
     */
    constructor(root, config) {
        this.root = root;
        this.config = config;
        this.input = root.querySelector("[data-message-input]");
        this.sendButton = root.querySelector("[data-send]");
        this.pending = null;
        this.sending = false;
        this.disposed = false;
    }

    /**
     * Captures authorization/subscription intent without introducing a second connection.
     *
     * @returns {Promise<void>} Resolves when this operation completes.
     */
    async start() {
        lifecycle.push("join:" + this.config.conversationId);
        this.input.disabled = false;
        this.sendButton.disabled = false;
    }

    /**
     * Captures release ordering required before the next conversation activates.
     *
     * @returns {Promise<void>} Resolves when this operation completes.
     */
    async deactivate() {
        this.disposed = true;
        lifecycle.push("leave:" + this.config.conversationId);
    }

    /**
     * Represents the existing safe image fallback hook.
     *
     * @returns {void} Does not return a value.
     */
    prepareImages() { }

    /**
     * Represents existing absolute timestamp localization.
     *
     * @returns {void} Does not return a value.
     */
    localizeTimes() { }

    /**
     * Represents the independently tested observed-boundary algorithm.
     *
     * @returns {void} Does not return a value.
     */
    observeVisible() {
        this.observed = true;
    }

    /**
     * Records active-page recovery intent without faking persisted messages.
     *
     * @returns {Promise<void>} Resolves when this operation completes.
     */
    async resume() {
        this.resumed = true;
    }

    /**
     * Records independent sidebar refresh intent.
     *
     * @returns {Promise<void>} Resolves when this operation completes.
     */
    async refreshInbox() {
        this.refreshed = true;
    }

    /**
     * Captures accessible connection feedback.
     *
     * @param {string} key - Resource or entry key to resolve.
     * @param {boolean} retry - Whether to offer an explicit retry action.
     * @returns {void} Does not return a value.
     */
    connectionStatus(key, retry) {
        this.status = [key, retry];
    }
}

window.RentRoadMessaging = { MessagingPage: PageFixture };
runImageSource("wwwroot/js/messaging-workspace.js");
const Workspace = window.RentRoadMessagingWorkspace;

/**
 * Creates an element with the data hook used by compiled Razor.
 *
 * @param {string} name - Name of the requested field, attribute, or event.
 * @param {string} tag - HTML tag name to create.
 * @returns {ImageTestNode} The configured fixture node.
 */
function node(name, tag = "div") {
    const result = new ImageTestNode(tag);

    result.setAttribute("data-" + name, "");

    return result;
}

/**
 * Builds an active pane independently for each authorized synthetic route response.
 *
 * @returns {ImageTestNode} The configured conversation panel.
 */
function panel() {
    const result = node("active-panel");
    const input = node("message-input", "textarea");

    input.value = "";
    result.append(input, node("send", "button"), node("pending-help"), node("conversation-heading", "h2"));

    return result;
}

/**
 * Creates a server-configured participant context without private Identity or blob fields.
 *
 * @param {number} id - Identifier of the affected record.
 * @param {boolean} owner - Whether the fixture represents the listing owner.
 * @returns {object} The controlled participant and route configuration.
 */
function config(id = 1, owner = false) {
    return {
        conversationId: id,
        isOwner: owner,
        participantName: "Person " + id,
        listingTitle: "Listing " + id,
        inboxUrl: "/demo/messages",
        workspaceUrl: "/demo/messages",
        realtime: { hubUrl: "/demo/hubs/messages" }
    };
}

/**
 * Creates paged links whose normal href remains functional without enhancement.
 *
 * @returns {ImageTestNode} The configured inbox panel.
 */
function inbox() {
    const result = node("inbox-content");

    for (const id of [1, 3]) {
        const row = node("conversation-id", "li");

        row.dataset.conversationId = String(id);
        const link = node("workspace-link", "a");

        link.href = "https://rentroad.test/demo/messages/" + id;
        row.append(link);
        result.append(row);
    }

    return result;
}

/**
 * Produces an isolated shared shell with a sidebar and replaceable active panel.
 *
 * @returns {object} The isolated nodes and state exposed by the fixture.
 */
function fixture() {
    document.body.replaceChildren();
    lifecycle.length = 0;
    window.history.pushes = [];
    window.history.replacements = [];
    window.location.href = "https://rentroad.test/demo/messages/1";
    const root = new ImageTestNode();
    const sidebar = node("conversation-sidebar");
    const heading = new ImageTestNode("header");

    heading.className = "messages-sidebar-header";
    heading.append(new ImageTestNode("h1"));
    sidebar.append(heading, inbox());
    root.append(node("current-selection"), node("page-error"), sidebar, panel());
    document.body.append(root);
    const workspace = new Workspace(root, config());

    workspace.prepareSidebar();

    return { root, workspace };
}

const pages = {};

/**
 * Supplies inert parsed Razor fragments and safe JSON exactly at the workspace HTTP boundary.
 */
var DOMParser = class {
    /**
     * Returns controlled compiled-view-shaped documents without interpreting untrusted message markup.
     *
     * @param {string} key - Resource or entry key to resolve.
     * @returns {object} The registered server-page fixture.
     */
    parseFromString(key) {
        return pages[key];
    }
};

/**
 * Records a safe route response that requires no new backend endpoint or client authorization assumptions.
 *
 * @param {string} key - Resource or entry key to resolve.
 * @param {number} id - Identifier of the affected record.
 * @param {boolean} owner - Whether the fixture represents the listing owner.
 * @returns {void} Does not return a value.
 */
function serverPage(key, id, owner = false) {
    const pane = panel();
    const list = inbox();
    const data = config(id, owner);
    const payload = { textContent: JSON.stringify(data) };

    pages[key] = {
        title: "Conversation · RentRoad",
        getElementById: () => payload,
        querySelector: selector => selector === "[data-active-panel]"
            ? pane
            : selector === "[data-inbox-content]" ? list : null
    };
}

/**
 * Exercises route switching, draft identities, race protection, accessibility and mobile viewport
 *   coordination.
 *
 * @returns {Promise<void>} Resolves when this operation completes.
 */
async function run() {
    let f = fixture();

    await f.workspace.activate(config(), false);
    check(
        f.root.classList.contains("has-active-conversation"),
        "Direct conversation initializes the selected panel");
    check(
        f.root.querySelector('[data-conversation-id="1"]').classList.contains("is-selected"),
        "Active sidebar row is highlighted");
    f.workspace.current.input.value = "  Exact unsent text\nline two  ";
    const token = { content: f.workspace.current.input.value, clientMessageId: "same-guid" };

    f.workspace.current.pending = token;
    serverPage("three", 3);
    let options;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @param {string} _url - Unused endpoint supplied by the caller.
     * @param {object} input - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async (_url, input) => {
        options = input;

        return { ok: true, text: async () => "three" };
    };
    await f.workspace.navigate("/demo/messages/3");
    check(
        options.credentials === "same-origin" && options.cache === "no-store" && options.redirect === "error",
        "Panel fetch uses existing authorized no-store MVC route");
    check(
        lifecycle.join() === "join:1,leave:1,join:3",
        "Old authorized subscription is released before the next starts");
    check(
        f.workspace.current.config.conversationId === 3 && f.workspace.current.input.value === "",
        "Another conversation gets only its own composition");
    check(
        window.history.pushes.length === 1 && window.history.pushes[0].endsWith("/messages/3"),
        "Enhanced selection preserves a direct browser URL");
    check(
        document.activeElement === f.root.querySelector("[data-conversation-heading]"),
        "Keyboard focus moves to the selected participant heading");
    serverPage("one", 1);

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({ ok: true, text: async () => "one" });
    await f.workspace.navigate("/demo/messages/1");
    check(f.workspace.current.input.value === token.content, "Switching back restores exact draft whitespace");
    check(
        f.workspace.current.pending === token && f.workspace.current.input.readOnly,
        "Uncertain submission retains the same GUID object and locked exact text");
    check(
        f.workspace.current.sendButton.textContent === window.RentRoadText("Messages.RetrySend"),
        "Retry state remains explicit and localized");
    const pushes = window.history.pushes.length;

    serverPage("three", 3);

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({ ok: true, text: async () => "three" });
    await f.workspace.navigate("/demo/messages/3", false);
    check(
        window.history.pushes.length === pushes && f.workspace.current.config.conversationId === 3,
        "Browser Back/Forward activates without creating another history entry");
    check(
        !JSON.stringify([...f.workspace.drafts.keys()]).includes("Person"),
        "Draft cache keys contain no exposed participant identity fields");

    for (const id of [1, 3, 1, 3, 1, 3]) {
        serverPage("revisit", id);
        window.fetch = async () => ({ ok: true, text: async () => "revisit" });
        const opened = await f.workspace.navigate("/demo/messages/" + id);

        check(opened && f.workspace.current.config.conversationId === id,
            "Repeated A/B revisits successfully restore the selected consumer");
        check(f.root.querySelector("[data-page-error]").hidden,
            "Restoring cached drafts does not call the removed counter API or display false errors");
    }

    const repeatedLifecycle = lifecycle.slice(1);

    check(repeatedLifecycle.every((value, index) => value.startsWith(index % 2 ? "join:" : "leave:")),
        "Every replaced consumer is released before the next subscription starts");

    f.workspace.current.sending = true;
    const current = f.workspace.current;
    const before = window.history.pushes.length;

    await f.workspace.navigate("/demo/messages/1");
    check(
        f.workspace.current === current && window.history.pushes.length === before,
        "An in-flight send cannot be detached or regenerated by navigation");
    check(
        f.root.querySelector("[data-page-error]").textContent === window.RentRoadText("Messages.WaitForSend"),
        "Busy navigation explains the preserved send");
    f.workspace.current.sending = false;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({ ok: false, status: 404 });
    await f.workspace.navigate("/demo/messages/999");
    check(
        f.workspace.current === current && !current.disposed,
        "Unavailable target does not replace current authorized content");
    check(
        f.root.querySelector("[data-page-error]").textContent === window.RentRoadText("Conversations.NotAvailable"),
        "Unavailable conversations produce safe feedback");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({ ok: false, status: 401 });
    await f.workspace.navigate("/demo/messages/1", false);
    check(
        window.history.replacements.at(-1) === f.workspace.currentUrl,
        "Rejected popstate restores the URL matching the visible authorized panel");
    check(
        f.root.querySelector("[data-page-error]").textContent === window.RentRoadText("Messages.SessionExpired"),
        "Authentication expiry is not interpreted as chat markup");
    let externalCalled = false;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => {
        externalCalled = true;
    };
    await f.workspace.navigate("https://unrelated.test/messages/1");
    await f.workspace.navigate("/demo/listings/1");
    check(!externalCalled, "Enhancement cannot fetch arbitrary external or non-messaging navigation");

    f = fixture();
    await f.workspace.activate(config(), false);
    let release;

    serverPage("three", 3);
    serverPage("one", 1);

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async url => url.endsWith("/3")
        ? await new Promise(resolve => {
            release = resolve;
        })
        : { ok: true, text: async () => "one" };
    const slow = f.workspace.navigate("/demo/messages/3");

    await f.workspace.navigate("/demo/messages/1");
    release({ ok: true, text: async () => "three" });
    await slow;
    check(
        f.workspace.current.config.conversationId === 1 && window.history.pushes.length === 1,
        "Late navigation response cannot overwrite a newer selection");
    window.fetch = async () => {
        const error = new Error();

        error.name = "AbortError";
        throw error;
    };
    const cancelled = await f.workspace.navigate("/demo/messages/3");

    check(!cancelled && f.root.querySelector("[data-page-error]").hidden,
        "Cancelled navigation keeps the active panel without a false failure notification");

    const snapshot = {
        content: "Original participant draft",
        pending: token,
        isOwner: false
    };

    f.workspace.drafts.set(1, snapshot);
    await f.workspace.activate(config(1, true), false);
    check(f.workspace.current.input.value === "", "Drafts do not cross an owner/renter account-context change");
    await f.workspace.activate(config(99), false);
    check(
        !f.root.querySelector("[data-current-selection]").hidden,
        "Direct conversation outside the paged inbox still has a visible selected-context indicator");
    await f.workspace.activate(config(null), false);
    check(
        !f.root.classList.contains("has-active-conversation") && !f.workspace.current,
        "Mobile Back to Messages restores the full inbox state");

    f = fixture();
    await f.workspace.activate(config(), false);
    window.innerHeight = 800;
    window.visualViewport = {
        height: 420,
        offsetTop: 25,
        scale: 1
    };
    document.activeElement = f.workspace.current.input;
    const form = node("message-form", "form");
    const input = f.workspace.current.input;

    form.append(input);
    f.root.append(form);
    f.workspace.resize();
    check(
        document.body.style.values["--messages-viewport-height"] === "420px"
        && document.body.style.values["--messages-viewport-top"] === "25px",
        "Visual viewport resizing/panning is passed to the CSS shell");
    check(
        document.body.classList.contains("messages-keyboard-open"),
        "Focused mobile keyboard compacts the navbar instead of hiding the composer");
    window.visualViewport.height = 800;
    f.workspace.resize();
    check(
        !document.body.classList.contains("messages-keyboard-open"),
        "Closing the keyboard restores normal navigation height");
    window.visualViewport.scale = 2;
    window.visualViewport.height = 300;
    f.workspace.resize();
    check(
        !document.body.classList.contains("messages-keyboard-open"),
        "Pinch zoom is not mistaken for a keyboard transition");
    f.workspace.captureDraft();
    let lastDisposed = f.workspace.current;

    f.workspace.stop();
    check(
        f.workspace.disposed && lastDisposed.disposed && f.workspace.sidebar.disposed,
        "Workspace exit releases both active chat and sidebar refresh");

    if (typeof print === "function") {
        print(checks + " messaging workspace checks passed.");
    } else {
        console.log(checks + " messaging workspace checks passed.");
    }
}

run().catch(error => {
    if (typeof print === "function") {
        print(String(error) + "\n" + error.stack);
        quit(1);
    } else {
        console.error(error);
        process.exitCode = 1;
    }
});
