"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
runImageSource("Tests/Frontend/MessagingResourceFixture.js");
runImageSource("wwwroot/js/localized-ui.js");
document.documentElement = { lang: "en" };
document.visibilityState = "visible";

/**
 * Supplies the controlled document-focus state.
 *
 * @returns {boolean} The controlled fixture result.
 */
document.hasFocus = () => true;

/**
 * Registers only the fixture event behavior required by this scenario.
 *
 * @returns {void} Does not return a value.
 */
document.addEventListener = () => { };

/**
 * Represents a native event inside this isolated JavaScriptCore fixture.
 */
var Event = class {
    /**
     * Retains the event type consumed by actual page listeners.
     *
     * @param {string} type - MIME type or synthetic event type.
     */
    constructor(type) {
        this.type = type;
    }
};

/**
 * Dispatches the synthetic event to recorded window listeners.
 *
 * @param {object} event - Synthetic event dispatched to fixture listeners.
 * @returns {void} Does not return a value.
 */
window.dispatchEvent = event => {
    for (const listener of window.events[event.type] || []) {
        listener(event);
    }
};
/**
 * Accepts disposal of a controlled poll without creating native timers.
 *
 * @returns {void} Does not return a value.
 */
window.clearInterval = () => { };
window.innerHeight = 900;
window.location = { href: "https://rentroad.test/demo/messages/1" };

/**
 * Executes the supplied animation callback synchronously within the fixture.
 *
 * @param {Function} callback - Callback executed or retained by the fixture.
 * @returns {unknown} The controlled fixture result.
 */
window.requestAnimationFrame = callback => callback();
window.crypto = { randomUUID: () => "11111111-1111-4111-8111-111111111111" };

/**
 * Supplies the controlled confirmation choice.
 *
 * @returns {boolean} The controlled fixture result.
 */
window.confirm = () => true;

/**
 * Inserts a fixture node before its sibling, appending it when the sibling is absent.
 *
 * @param {ImageTestNode} node - Node to insert into the fixture.
 * @param {ImageTestNode} next - Sibling that should follow the inserted node.
 * @returns {void} Does not return a value.
 */
ImageTestNode.prototype.insertBefore = function (node, next) {
    node.parentElement = this;
    const index = this.children.indexOf(next);

    if (index < 0) {
        this.children.push(node);
    } else {
        this.children.splice(index, 0, node);
    }
};
runImageSource("wwwroot/js/messaging.js");
const { MessagingPage, MessagingFailure } = window.RentRoadMessaging;
let checks = 0;

/**
 * Requires meaningful frontend state transitions to hold without contacting providers or Azure.
 *
 * @param {boolean} value - Condition that must hold for the assertion to pass.
 * @param {string} message - Text describing the result.
 * @returns {void} Does not return a value.
 */
function check(value, message) {
    if (!value) {
        throw new Error(message);
    }

    checks++;
}

/**
 * Creates production-contract DOM with independently controlled viewport and persistence results.
 *
 * @param {object[]} initial - Initial persisted message projections.
 * @returns {object} The isolated nodes and state exposed by the fixture.
 */
function fixture(initial = []) {
    document.body.replaceChildren();
    document.visibilityState = "visible";

    /**
     * Supplies the controlled document-focus state.
     *
     * @returns {boolean} The controlled fixture result.
     */
    document.hasFocus = () => true;
    const root = new ImageTestNode();

    document.body.append(root);
    const selectors = [
        "history",
        "message-list",
        "message-input",
        "send",
        "message-form",
        "load-older",
        "refresh-history",
        "latest",
        "empty-history",
        "connection-status",
        "reconnect",
        "send-status",
        "pending-help",
        "new-submission",
        "character-count",
        "history-status",
        "arrival-status",
        "read-feedback",
        "unread-count"
    ];
    const nodes = {};

    for (const name of selectors) {
        const node = new ImageTestNode();

        node.setAttribute("data-" + name, "");
        nodes[name] = node;
        root.append(node);
    }

    nodes["message-input"].value = "";
    const token = new ImageTestNode("input");

    token.setAttribute("name", "__RequestVerificationToken");
    token.value = "USER-BOUND-TOKEN";
    nodes["message-form"].append(token);
    nodes.history.clientHeight = 500;
    nodes.history.scrollHeight = 900;
    nodes.history.scrollTop = 400;

    /**
     * Supplies fixed viewport geometry for message visibility checks.
     *
     * @returns {object} The controlled fixture result.
     */
    nodes.history.getBoundingClientRect = () => ({
        top: 100,
        bottom: 600,
        height: 500
    });
    const page = new MessagingPage(
        root,
        {
            conversationId: 1,
            mode: "conversation",
            maximumLength: 2000,
            history: {
                messages: initial,
                hasMore: false,
                nextCursor: null
            },
            antiforgeryHeaderName: "RequestVerificationToken",
            endpoints: {
                sendUrl: "/demo/messages/1/send",
                historyUrl: "/demo/messages/1/history",
                readUrl: "/demo/messages/1/read",
                unreadCountUrl: "/demo/messages/unread-count?conversationId=1"
            },
            realtime: {
                hubUrl: "/demo/hubs/messages",
                joinMethod: "JoinConversation",
                leaveMethod: "LeaveConversation",
                messageAvailableEvent: "MessageAvailable",
                conversationUpdatedEvent: "ConversationUpdated"
            }
        });

    /**
     * Creates a deterministic history route and cursor key for the fixture.
     *
     * @param {string} direction - Requested history direction.
     * @param {number} cursor - Persisted message boundary encoded into the fixture key.
     * @returns {string} The controlled fixture result.
     */
    page.historyUrl = (direction = "latest", cursor = 0) => `${direction}:${cursor}`;

    /**
     * Leaves viewport observation under the test scenario’s explicit control.
     *
     * @returns {void} Does not return a value.
     */
    page.observeVisible = () => { };

    /**
     * Records or suppresses recovery according to the current isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    page.recover = async () => { };

    /**
     * Suppresses unrelated unread requests in this isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    page.refreshUnread = async () => { };

    return {
        page,
        nodes,
        root
    };
}

/**
 * Builds only safe persisted message projections, using server IDs as authoritative ordering.
 *
 * @param {number} id - Identifier of the affected record.
 * @param {boolean} mine - Whether the message belongs to the current participant.
 * @param {string} content - Persisted message text to include in the projection.
 * @returns {object} A persisted-message projection with deterministic fixture values.
 */
function message(id, mine = false, content = "Message " + id) {
    return {
        messageId: id,
        conversationId: 1,
        content,
        senderDisplayName: "Other <b>person</b>",
        isMine: mine,
        sentAtUtc: "2026-11-11T18:00:00Z",
        readAtUtc: null,
        isRead: false,
        clientMessageId: mine ? "11111111-1111-4111-8111-111111111111" : null
    };
}

/**
 * Executes asynchronous send, recovery, subscription, safe rendering and observed-boundary checks against
 *   production code.
 *
 * @returns {Promise<void>} Resolves when this operation completes.
 */
async function run() {
    const keyboard = fixture();
    keyboard.page.prepareConversation();
    keyboard.nodes["message-input"].value = "Persist once";
    let keyboardCalls = 0;
    let releaseKeyboard;
    keyboard.page.request = () => {
        keyboardCalls++;
        return new Promise(resolve => { releaseKeyboard = resolve; });
    };
    const key = keyboard.nodes["message-input"];
    check(!key.emit("keydown", { key: "Enter", shiftKey: true }).prevented,
        "Shift+Enter retains the native newline operation");
    check(!key.emit("keydown", { key: "Enter", isComposing: true }).prevented,
        "An IME Enter remains available to composition");
    check(!key.emit("keydown", { key: "Enter", keyCode: 229 }).prevented,
        "Legacy composition events cannot submit");
    key.emit("compositionstart");
    check(!key.emit("keydown", { key: "Enter", isComposing: false }).prevented,
        "Composition lifecycle blocks Enter even when the keyboard flag is absent");
    await keyboard.page.send();
    check(keyboardCalls === 0, "The Send action also waits for active composition to finish");
    key.emit("compositionend");
    check(keyboardCalls === 0, "Composition and Shift+Enter never send");
    check(key.emit("keydown", { key: "Enter" }).prevented && keyboardCalls === 1,
        "Enter prevents a newline and starts the existing persistence path");
    key.emit("keydown", { key: "Enter" });
    key.emit("keydown", { key: "Enter", repeat: true });
    check(keyboardCalls === 1 && key.value === "Persist once" && !!keyboard.page.pending,
        "Repeated Enter cannot duplicate or clear an unconfirmed submission");
    releaseKeyboard({ data: message(1, true, "Persist once") });
    for (let index = 0; index < 8; index++) { await Promise.resolve(); }
    check(key.value === "" && keyboard.page.pending === null,
        "Only confirmed persistence clears an Enter submission");
    check(keyboard.nodes["send-status"].classList.contains("visually-hidden"),
        "Routine saved confirmation is announced without persistent visual space");
    key.value = "   ";
    key.emit("keydown", { key: "Enter" });
    check(keyboardCalls === 1, "Whitespace-only Enter does not send");
    key.value = "x".repeat(2001);
    key.emit("keydown", { key: "Enter" });
    check(keyboardCalls === 1 && key.value.length === 2001,
        "Enter retains the server-aligned length validation without clearing input");
    check(!keyboard.nodes["send-status"].classList.contains("visually-hidden")
        && keyboard.nodes["send-status"].textContent === window.RentRoadText("Messages.ContentTooLong", 2000),
        "Oversized-message validation remains visibly actionable");

    let f = fixture();
    let requests = [];

    f.nodes["message-input"].value = "  <b>hello</b>\n second line  ";

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @param {object} body - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async (url, body) => {
        requests.push({ url, body: { ...body } });

        return { data: message(2, true, body.content), notificationStatus: "Unavailable" };
    };
    await f.page.send();
    check(
        requests[0].body.content === "  <b>hello</b>\n second line  ",
        "Exact composed text reaches HTTP unchanged");
    check(
        requests[0].body.clientMessageId === window.crypto.randomUUID(),
        "Browser supplies a cryptographic GUID");
    check(
        Object.keys(requests[0].body).sort().join() === "clientMessageId,content",
        "No participant or unrelated fields are submitted");
    check(
        f.nodes["message-input"].value === "" && f.page.pending === null,
        "Only confirmed persistence clears the draft");
    check(
        f.nodes["send-status"].textContent === window.RentRoadText("Messages.SavedWithoutLive"),
        "Live failure remains saved success");
    check(!f.nodes["send-status"].classList.contains("visually-hidden"),
        "Partial live-delivery failure remains visible");
    check(
        f.page.nodes.get(2).querySelector(".message-content").textContent.startsWith("  <b>"),
        "User content is literal text");
    check(
        f.page.nodes.get(2).querySelector(".message-content").children.length === 0,
        "Message markup never becomes child elements");
    check(f.page.syncCursor === null, "Send response does not advance independent gap watermark");
    f.page.merge([message(2, true), message(1), message(3)]);
    check(
        f.page.nodes.size === 3
        && f.nodes["message-list"].children.map(node => node.dataset.messageId).join() === "1,2,3",
        "Duplicate HTTP/events reconcile by ID with chronological insertion");
    f.page.merge([{ ...message(4), conversationId: 9 }]);
    check(!f.page.nodes.has(4), "Unrelated conversation data cannot enter history");

    f = fixture();
    let called = 0;

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<never>} Rejects with the controlled failure for this scenario.
     */
    f.page.request = async () => {
        called++;
        throw new MessagingFailure("uncertain");
    };
    f.nodes["message-input"].value = "retry exact text";
    await f.page.send();
    const pending = f.page.pending;

    check(
        f.nodes["message-input"].value === "retry exact text" && f.nodes["message-input"].readOnly,
        "Uncertain result retains and locks exact draft");
    check(
        f.nodes.send.textContent === window.RentRoadText("Messages.RetrySend"),
        "Uncertain result offers explicit retry");

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} _url - Unused endpoint supplied by the caller.
     * @param {object} body - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async (_url, body) => {
        check(body === pending, "Retry reuses same submission object and GUID");

        return { data: message(5, true, body.content), alreadyApplied: true };
    };
    await f.page.send();
    check(f.page.nodes.size === 1 && !f.page.pending, "Identical replay reconciles one saved message");
    f = fixture();
    f.nodes["message-input"].value = "keep";
    let release;

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = () => new Promise(resolve => {
        release = resolve;
    });
    const sending = f.page.send();

    await f.page.send();
    check(f.page.sending && f.nodes.send.disabled, "Repeated pending submit is suppressed");
    release({ data: message(7, true, "keep") });
    await sending;
    check(!f.page.sending && !f.nodes.send.disabled, "Confirmed submit restores usable composer");
    f = fixture();

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async () => {
        called++;
    };

    for (const content of ["   \n", "x".repeat(2001)]) {
        const before = called;

        f.nodes["message-input"].value = content;
        await f.page.send();
        check(
            called === before && f.nodes["message-input"].value === content,
            "Invalid content preserves draft without HTTP call");
    }

    f.nodes["message-input"].value = "x".repeat(2000);

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} _url - Unused endpoint supplied by the caller.
     * @param {object} body - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async (_url, body) => ({ data: message(1, true, body.content) });
    await f.page.send();
    check(f.page.nodes.size === 1, "Maximum valid UTF-16 content is accepted");
    f = fixture();
    f.nodes["message-input"].value = "conflict";

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<never>} Rejects with the controlled failure for this scenario.
     */
    f.page.request = async () => {
        throw new MessagingFailure("conflict", 409);
    };
    await f.page.send();
    check(
        !f.nodes["new-submission"].hidden && f.page.pending,
        "Conflicts preserve original token and expose deliberate recovery");

    /**
     * Supplies the controlled confirmation choice.
     *
     * @returns {boolean} The controlled fixture result.
     */
    window.confirm = () => false;
    f.page.newSubmission();
    check(!!f.page.pending, "Declining conflict recovery retains token");

    /**
     * Supplies the controlled confirmation choice.
     *
     * @returns {boolean} The controlled fixture result.
     */
    window.confirm = () => true;
    f.page.newSubmission();
    check(
        !f.page.pending && f.nodes["message-input"].value === "conflict",
        "Explicit new composition preserves text while releasing conflicted token");

    f = fixture();
    const actualRequest = MessagingPage.prototype.request.bind(f.page);

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @param {object} options - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async (url, options) => {
        requests = [url, options];

        return {
            status: 200,
            ok: true,
            json: async () => ({ isSuccess: true, data: {} })
        };
    };
    await actualRequest("/demo/messages/1/send", { content: "exact", clientMessageId: "TOKEN" });
    check(
        requests[1].headers.RequestVerificationToken === "USER-BOUND-TOKEN"
        && requests[1].credentials === "same-origin",
        "POST includes real Razor token header and cookies");
    check(
        requests[1].cache === "no-store" && requests[1].redirect === "error",
        "Private JSON is not cached or parsed from redirected login HTML");
    check(
        JSON.parse(requests[1].body).content === "exact",
        "HTTP contract uses JSON without reformatting content");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({
        status: 401, json: async () => {
            throw new Error("must not parse");
        }
    });

    try {
        await actualRequest("/history");
    } catch (error) {
        check(error.status === 401 && f.page.blocked, "Authentication expiry checked before JSON parsing");
    }

    f.page.blocked = false;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({ status: 404 });

    try {
        await actualRequest("/history");
    } catch (error) {
        check(
            error.message === window.RentRoadText("Conversations.NotAvailable"),
            "Unavailable conversation feedback is safe and localized");
    }

    f = fixture();
    f.page.syncCursor = 2;
    f.page.recover = MessagingPage.prototype.recover.bind(f.page);
    const paths = [];

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async url => {
        paths.push(url);

        if (url === "afterMessageId:2") {
            return {
                data: {
                    messages: [message(3), message(4)],
                    hasMore: true,
                    nextCursor: 4
                }
            };
        }

        if (url === "afterMessageId:4") {
            return {
                data: {
                    messages: [message(5)],
                    hasMore: false,
                    nextCursor: null
                }
            };
        }

        return { data: { messages: [], hasMore: false } };
    };
    f.page.merge([message(8, true)]);
    await f.page.recover();
    check(
        paths.slice(0, 2).join() === "afterMessageId:2,afterMessageId:4",
        "Gap recovery follows supported directional next cursors");
    check(
        f.page.syncCursor === 5 && f.page.nodes.has(3) && f.page.nodes.has(8),
        "Newer send responses do not skip persisted gaps");
    check(f.page.olderCursor === null, "Recovery does not corrupt older-history navigation");
    f = fixture();
    f.page.recover = MessagingPage.prototype.recover.bind(f.page);

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async url => ({
        data: url === "latest:0"
            ? {
                messages: [message(8), message(9)],
                hasMore: true,
                nextCursor: 8
            }
            : {
                messages: [message(6), message(7)],
                hasMore: false,
                nextCursor: null
            }
    });
    await f.page.recover();
    check(
        f.page.syncCursor === 9 && f.page.nodes.size === 4,
        "Initially empty conversation recovers gaps exceeding a latest page");
    f = fixture();
    f.page.hasOlder = true;
    f.page.olderCursor = 10;
    f.nodes.history.scrollTop = 250;

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async url => {
        check(url === "beforeMessageId:10", "Older load uses original before cursor");

        return { data: { messages: [message(5)], hasMore: false } };
    };
    const originalMerge = f.page.merge.bind(f.page);

    /**
     * Updates fixture scroll geometry before delegating to the original message merge.
     *
     * @param {object[]} rows - Persisted message projections passed to the original merge.
     * @param {boolean} older - Whether the projections extend older history.
     * @returns {void} Does not return a value.
     */
    f.page.merge = (rows, older) => {
        Object.defineProperty(
            f.nodes.history,
            "scrollHeight",
            { configurable: true, get: () => f.page.nodes.has(5) ? 1200 : 900 });
        originalMerge(rows, older);
    };
    await f.page.loadOlder();
    check(f.nodes.history.scrollTop === 550, "Prepended older history preserves reading position by height delta");
    check(f.nodes["load-older"].hidden && !f.page.hasOlder, "Beginning of history ends pagination");
    f = fixture();
    f.nodes.history.scrollTop = 0;
    f.page.merge([message(2)]);
    check(
        f.nodes.history.scrollTop === 0 && !f.nodes.latest.hidden,
        "New arrivals do not drag readers away from older messages");
    f.page.scrollLatest();
    check(
        f.nodes.history.scrollTop === 900 && f.nodes.latest.hidden,
        "Explicit latest control follows the bottom");

    f = fixture();
    f.page.merge([message(1), message(2, true), message(3)]);
    f.page.observeVisible = MessagingPage.prototype.observeVisible.bind(f.page);

    /**
     * Leaves read acknowledgment under the test scenario’s explicit control.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.acknowledge = async () => { };

    /**
     * Supplies fixed viewport geometry for message visibility checks.
     *
     * @returns {object} The controlled fixture result.
     */
    f.page.nodes.get(1).getBoundingClientRect = () => ({
        top: 100,
        bottom: 200,
        height: 100
    });

    /**
     * Supplies fixed viewport geometry for message visibility checks.
     *
     * @returns {object} The controlled fixture result.
     */
    f.page.nodes.get(2).getBoundingClientRect = () => ({
        top: 250,
        bottom: 350,
        height: 100
    });

    /**
     * Supplies fixed viewport geometry for message visibility checks.
     *
     * @returns {object} The controlled fixture result.
     */
    f.page.nodes.get(3).getBoundingClientRect = () => ({
        top: 650,
        bottom: 750,
        height: 100
    });
    document.visibilityState = "hidden";
    f.page.observeVisible();
    check(f.page.observed.size === 0, "Hidden tabs never observe incoming messages");
    document.visibilityState = "visible";

    /**
     * Supplies the controlled document-focus state.
     *
     * @returns {boolean} The controlled fixture result.
     */
    document.hasFocus = () => false;
    f.page.observeVisible();
    check(f.page.observed.size === 0, "Unfocused browser windows do not acknowledge messages");

    /**
     * Supplies the controlled document-focus state.
     *
     * @returns {boolean} The controlled fixture result.
     */
    document.hasFocus = () => true;
    f.page.observeVisible();
    check(
        f.page.observed.has(1) && !f.page.observed.has(2) && !f.page.observed.has(3),
        "Only visible received messages become observed");
    f.page.acknowledge = MessagingPage.prototype.acknowledge.bind(f.page);
    const reads = [];

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} _url - Unused endpoint supplied by the caller.
     * @param {object} body - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async (_url, body) => {
        reads.push(body.throughMessageId);

        return { data: {} };
    };
    await f.page.acknowledge();
    check(
        reads.join() === "1" && f.page.acknowledged === 1 && !f.page.messages.get(3).isRead,
        "Observed boundary excludes newer unobserved arrivals and outgoing messages");
    await f.page.acknowledge();
    check(reads.length === 1, "Repeated observation does not duplicate successful acknowledgments");
    f = fixture();
    f.page.merge([message(1), message(3)]);
    f.page.observed.add(3);

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} _url - Unused endpoint supplied by the caller.
     * @param {object} body - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async (_url, body) => {
        reads.push(body.throughMessageId);

        return {};
    };
    const beforeReads = reads.length;

    await f.page.acknowledge();
    check(
        reads.length === beforeReads,
        "Observed newer row cannot leap over a loaded unobserved incoming message");
    f.page.observed.add(1);
    await f.page.acknowledge();
    check(
        f.page.acknowledged === 3,
        "Acknowledgment advances after all loaded received predecessors are observed");

    f = fixture();
    let recoveries = 0;

    /**
     * Records or suppresses recovery according to the current isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.recover = async () => {
        recoveries++;
    };
    f.page.onHint({ conversationId: 9, messageId: 3 });
    f.page.onHint({ conversationId: 1, messageId: "3" });
    f.page.onHint({ conversationId: 1, messageId: 3 });
    check(recoveries === 1, "Only valid related ID hints trigger authoritative recovery");
    let connection;

    window.signalR = {
        LogLevel: { None: 6 },
        HubConnectionState: { Disconnected: "Disconnected" },
        HubConnectionBuilder: class {
            /**
             * Creates an isolated connection builder and its controlled transport.
             */
            constructor() {
                connection = {
                    state: "Disconnected",
                    events: {},
                    invocations: [],

                    /**
                     * Records a handler for a simulated server event.
                     *
                     * @param {string} name - Name of the requested field, attribute, or event.
                     * @param {Function} callback - Callback retained for the simulated event.
                     * @returns {void} Does not return a value.
                     */
                    on(name, callback) {
                        this.events[name] = callback;
                    },

                    /**
                     * Records the simulated transport reconnecting handler.
                     *
                     * @param {Function} callback - Callback retained for the simulated event.
                     * @returns {void} Does not return a value.
                     */
                    onreconnecting(callback) {
                        this.reconnecting = callback;
                    },

                    /**
                     * Records the simulated transport reconnected handler.
                     *
                     * @param {Function} callback - Callback retained for the simulated event.
                     * @returns {void} Does not return a value.
                     */
                    onreconnected(callback) {
                        this.reconnected = callback;
                    },

                    /**
                     * Records the simulated transport close handler.
                     *
                     * @param {Function} callback - Callback retained for the simulated event.
                     * @returns {void} Does not return a value.
                     */
                    onclose(callback) {
                        this.closed = callback;
                    },

                    /**
                     * Marks the simulated connection as connected.
                     *
                     * @returns {Promise<void>} Resolves when this operation completes.
                     */
                    async start() {
                        this.state = "Connected";
                    },

                    /**
                     * Marks the simulated connection as disconnected.
                     *
                     * @returns {Promise<void>} Resolves when this operation completes.
                     */
                    async stop() {
                        this.state = "Disconnected";
                    },

                    /**
                     * Records the requested hub invocation and supplies a successful fixture result.
                     *
                     * @param {string} method - HTTP method or hub method name.
                     * @param {number} id - Identifier of the affected record.
                     * @returns {Promise<object>} The successful simulated hub result.
                     */
                    async invoke(method, id) {
                        this.invocations.push([method, id]);

                        return { isSuccess: true };
                    }
                };
            }

            /**
             * Checks the configured hub URL and retains the builder for chaining.
             *
             * @param {string} url - Endpoint or address to use.
             * @returns {object} This builder for chained configuration.
             */
            withUrl(url) {
                check(url === "/demo/hubs/messages", "Official client uses MVC hub URL with PathBase");

                return this;
            }

            /**
             * Checks that private transport logging remains disabled and retains the builder.
             *
             * @param {number} level - Configured SignalR logging level.
             * @returns {object} This builder for chained configuration.
             */
            configureLogging(level) {
                check(level === 6, "Client logging cannot leak private message bodies");

                return this;
            }

            /**
             * Records automatic reconnect configuration and retains the builder.
             *
             * @returns {object} This builder for chained configuration.
             */
            withAutomaticReconnect() {
                this.automatic = true;

                return this;
            }

            /**
             * Returns the controlled connection used by the test.
             *
             * @returns {object} The controlled transport connection.
             */
            build() {
                return connection;
            }
        }
    };

    /**
     * Records or suppresses recovery during the current fixture lifecycle scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.resume = async () => {
        recoveries++;
    };
    await f.page.connect();
    check(
        connection.invocations[0].join() === "JoinConversation,1",
        "Initial connection joins through authorized hub method");
    check(
        Object.keys(connection.events).sort().join() === "ConversationUpdated,MessageAvailable",
        "Both existing event contracts are subscribed");
    await connection.reconnected();
    check(connection.invocations.length === 2, "Reconnect explicitly reauthorizes and rejoins group");
    connection.reconnecting();
    check(
        f.nodes["connection-status"].textContent === window.RentRoadText("Messages.Reconnecting"),
        "Reconnecting feedback is localized");
    check(!f.nodes.send.disabled, "Transport failure does not disable HTTP composer");
    connection.closed();
    check(!f.nodes.reconnect.hidden, "Exhausted reconnect offers explicit retry");

    /**
     * Supplies the controlled hub authorization outcome for this scenario.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    connection.invoke = async () => ({ isSuccess: false, errors: [{ resourceKey: "Conversations.NotAvailable" }] });
    await f.page.join(true);
    check(
        f.page.blocked && connection.state === "Disconnected",
        "Failed group authorization stops subscription safely");
    f.page.blocked = false;
    connection.state = "Connected";

    /**
     * Supplies the controlled hub authorization outcome for this scenario.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    connection.invoke = async () => ({ isSuccess: false, errors: [{ resourceKey: "Messages.ReadUnavailable" }] });
    await f.page.join(true);
    check(
        !f.page.blocked && !f.nodes.send.disabled,
        "Transient join persistence failure leaves HTTP submission available");
    window.signalR = null;
    f = fixture();
    await f.page.connect();
    check(
        !f.nodes.reconnect.hidden && !f.nodes.send.disabled,
        "Missing/unavailable SignalR preserves HTTP functionality");
    f = fixture();

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({
        status: 200,
        ok: true,
        json: async () => ({ isSuccess: true, data: { unreadCount: 4 } })
    });
    await MessagingPage.prototype.refreshUnread.call(f.page);
    check(
        f.nodes["unread-count"].textContent === window.RentRoadText("Conversations.UnreadCount", 4),
        "Unread badge uses server count and localization");
    f = fixture();
    f.page.merge([message(1)]);

    /**
     * Leaves read acknowledgment under the test scenario’s explicit control.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.acknowledge = async () => { };
    f.page.observeVisible = MessagingPage.prototype.observeVisible.bind(f.page);

    /**
     * Supplies fixed viewport geometry for message visibility checks.
     *
     * @returns {object} The controlled fixture result.
     */
    f.page.nodes.get(1).getBoundingClientRect = () => ({
        top: 200,
        bottom: 1000,
        height: 800
    });
    f.page.observeVisible();
    check(!f.page.observed.has(1), "Partly visible tall message is not marked observed prematurely");

    /**
     * Supplies fixed viewport geometry for message visibility checks.
     *
     * @returns {object} The controlled fixture result.
     */
    f.page.nodes.get(1).getBoundingClientRect = () => ({
        top: -200,
        bottom: 600,
        height: 800
    });
    f.page.observeVisible();
    check(f.page.observed.has(1), "Scrolling through all portions of a tall message establishes observation");
    f = fixture();
    f.page.merge([message(1)]);
    f.page.observed.add(1);

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<never>} Rejects with the controlled failure for this scenario.
     */
    f.page.request = async () => {
        throw new MessagingFailure("unconfirmed");
    };
    await f.page.acknowledge();
    check(
        f.page.acknowledged === 0 && !f.page.messages.get(1).isRead,
        "Failed acknowledgment never invents confirmed read state");
    check(
        f.nodes["read-feedback"].textContent === window.RentRoadText("Messages.ReadFailed"),
        "Read failure offers contextual localized feedback");

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async () => ({});
    await f.page.acknowledge();
    check(f.page.acknowledged === 1, "Previously observed boundary can be retried after read failure");
    f = fixture();
    f.page.syncCursor = 1;
    f.page.recover = MessagingPage.prototype.recover.bind(f.page);
    let releaseRecovery;
    let recoveryRequests = [];

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async url => {
        recoveryRequests.push(url);

        if (recoveryRequests.length === 1) {
            return await new Promise(resolve => {
                releaseRecovery = resolve;
            });
        }

        return { data: { messages: [], hasMore: false } };
    };
    const recovery = f.page.recover();

    await f.page.recover();
    await f.page.recover();
    releaseRecovery({ data: { messages: [message(2)], hasMore: false } });
    await recovery;
    check(
        recoveryRequests.filter(url => url.startsWith("afterMessageId:")).join() === "afterMessageId:1,afterMessageId:2",
        "Concurrent duplicate hints coalesce and recheck the advanced watermark");
    f = fixture();
    f.page.hasOlder = true;
    f.page.olderCursor = 12;

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<never>} Rejects with the controlled failure for this scenario.
     */
    f.page.request = async () => {
        throw new MessagingFailure("offline");
    };
    await f.page.loadOlder();
    check(
        f.page.olderCursor === 12 && f.page.hasOlder && !f.nodes["load-older"].disabled,
        "Failed older load preserves retryable cursor and controls");
    f = fixture();
    f.nodes["message-input"].value = "preserve after forged success";

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async () => ({
        data: {
            ...message(
                2,
                true,
                "preserve after forged success"), clientMessageId: "DIFFERENT"
        }
    });
    await f.page.send();
    check(
        !!f.page.pending && f.nodes["message-input"].value.length > 0,
        "Mismatched saved token cannot clear an uncertain submission");
    f = fixture();
    let hints = 0;

    /**
     * Records or suppresses recovery according to the current isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.recover = async () => {
        hints++;
    };
    f.page.onHint({ conversationId: 0, messageId: 1 });
    f.page.onHint({ conversationId: 1, messageId: 0 });
    check(hints === 0, "Nonpositive ID hints are ignored");
    f = fixture();

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async () => ({ data: { unreadCount: 0 } });
    await MessagingPage.prototype.refreshUnread.call(f.page);
    check(f.nodes["unread-count"].hidden, "Authoritative zero unread count hides badge");
    f = fixture();
    f.nodes["message-input"].value = "typing while offline";
    check(
        typeof f.page.updateCount === "undefined",
        "The visual character counter is removed independently of length validation");
    let resumes = 0;

    /**
     * Records or suppresses recovery according to the current isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.page.recover = async () => {
        resumes++;
    };
    document.visibilityState = "hidden";
    await f.page.resume();
    check(resumes === 0, "Hidden pages do not initiate periodic recovery work");
    document.visibilityState = "visible";
    await f.page.resume();
    check(resumes === 1, "Returning to active conversation recovers missed messages");
    f = fixture();
    f.page.merge([{
        ...message(1),
        isRead: true,
        readAtUtc: "2026-11-11T19:00:00Z"
    }]);
    f.page.merge([message(1)]);
    check(
        f.page.messages.get(1).isRead && f.page.messages.get(1).readAtUtc === "2026-11-11T19:00:00Z",
        "Delayed history cannot regress an already-confirmed read state");
    f = fixture();
    f.page.hasOlder = true;
    f.page.olderCursor = 10;
    f.page.merge([message(10), message(11)]);
    let releaseOlder;

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async () => await new Promise(resolve => {
        releaseOlder = resolve;
    });
    const loading = f.page.loadOlder();

    f.page.merge([message(12)]);
    releaseOlder({
        data: {
            messages: [message(9), message(10)],
            hasMore: true,
            nextCursor: 9
        }
    });
    await loading;
    check(
        [...f.page.nodes.keys()].sort((a, b) => a - b).join() === "9,10,11,12",
        "Arrivals during older-history loading remain ordered and deduplicated");
    check(f.page.olderCursor === 9, "Concurrent arrival cannot overwrite the older-page cursor");
    f = fixture();
    f.page.merge([message(1)]);
    f.page.observed.add(1);
    let releaseRead;
    let observedBoundary;

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} _url - Unused endpoint supplied by the caller.
     * @param {object} body - Request options or payload supplied to the fixture.
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async (_url, body) => {
        observedBoundary = body.throughMessageId;

        return await new Promise(resolve => {
            releaseRead = resolve;
        });
    };
    const acknowledging = f.page.acknowledge();

    document.visibilityState = "hidden";
    f.page.merge([message(2)]);
    releaseRead({});
    await acknowledging;
    check(
        observedBoundary === 1 && !f.page.messages.get(2).isRead,
        "Tab switch during read acknowledgment cannot include a newer hidden arrival");
    document.visibilityState = "visible";
    f = fixture();
    f.page.syncCursor = 1;
    f.page.recover = MessagingPage.prototype.recover.bind(f.page);
    let releaseSnapshot;
    let snapshotStarted;
    const snapshotReady = new Promise(resolve => {
        snapshotStarted = resolve;
    });
    let snapshotCalls = 0;
    const recoveredPaths = [];

    /**
     * Supplies the controlled persistence or history outcome for this test scenario.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    f.page.request = async url => {
        recoveredPaths.push(url);

        if (url === "afterMessageId:1") {
            return { data: { messages: [message(2)], hasMore: false } };
        }

        if (url === "afterMessageId:2") {
            return { data: { messages: [message(3)], hasMore: false } };
        }

        if (++snapshotCalls === 1) {
            return await new Promise(resolve => {
                releaseSnapshot = resolve;
                snapshotStarted();
            });
        }

        return { data: { messages: [message(3)], hasMore: false } };
    };
    const lateRecovery = f.page.recover();

    await snapshotReady;
    await f.page.recover();
    releaseSnapshot({ data: { messages: [message(2)], hasMore: false } });
    await lateRecovery;
    check(
        f.page.syncCursor === 3 && f.page.nodes.has(3),
        "Hint arriving during read-status snapshot triggers immediate gap recovery");
    check(
        recoveredPaths.includes("afterMessageId:2"),
        "Tail-of-refresh hints are not delayed until fallback polling");

    for (const staleStatus of [200, 401, 404]) {
        f = fixture();
        let release;
        let readOptions;
        let stopped = 0;
        f.page.connection = { stop: async () => { stopped++; } };
        window.fetch = async (_url, options) => {
            readOptions = options;

            return new Promise(resolve => { release = resolve; });
        };
        const waiting = MessagingPage.prototype.refreshUnread.call(f.page);
        await f.page.deactivate();
        f.nodes["unread-count"].textContent = "New conversation badge";
        f.nodes["read-feedback"].textContent = "New conversation feedback";
        release({ status: staleStatus, ok: staleStatus === 200,
            json: async () => ({ isSuccess: true, data: { unreadCount: 99 } }) });
        await waiting;
        check(readOptions.signal.aborted, "Leaving cancels the old read request lifetime");
        check(f.nodes["unread-count"].textContent === "New conversation badge"
            && f.nodes["read-feedback"].textContent === "New conversation feedback",
            "Late read responses cannot change a reused conversation panel");
        check(stopped === 0, "Stale unauthorized/missing responses cannot stop the shared connection");
    }

    f = fixture();
    let releaseBody;
    window.fetch = async () => ({ ok: true, status: 200,
        json: async () => new Promise(resolve => { releaseBody = resolve; }) });
    const decoding = MessagingPage.prototype.refreshUnread.call(f.page);
    for (let index = 0; index < 6; index++) { await Promise.resolve(); }
    await f.page.deactivate();
    f.nodes["unread-count"].textContent = "Current badge";
    releaseBody({ isSuccess: true, data: { unreadCount: 100 } });
    await decoding;
    check(f.nodes["unread-count"].textContent === "Current badge",
        "Disposal during JSON decoding also rejects the obsolete result");

    f = fixture();
    let rejectRead;
    window.fetch = async () => new Promise((_resolve, reject) => { rejectRead = reject; });
    const aborted = MessagingPage.prototype.refreshUnread.call(f.page);
    await f.page.deactivate();
    f.nodes["read-feedback"].textContent = "Current feedback";
    const abortError = new Error();
    abortError.name = "AbortError";
    rejectRead(abortError);
    await aborted;
    check(f.nodes["read-feedback"].textContent === "Current feedback",
        "Deliberate cancellation does not become a generic load error");

    f = fixture();
    window.fetch = async () => { throw new Error("Network unavailable"); };
    await MessagingPage.prototype.refreshUnread.call(f.page);
    check(f.nodes["read-feedback"].textContent === window.RentRoadText("Messages.ReadUnavailable"),
        "Genuine failures remain useful feedback on the active conversation");

    f = fixture();
    f.page.config.applicationRoot = "/demo/";
    const event = {
        body: "Your request for <script>title</script> is pending.\nLast Day: Dec 14, 2026\nRequested total: CA$62.50",
        heading: "RentRoad · Automatic message", listingTitle: "<script>title</script>",
        summary: "Your request is awaiting the owner's response.",
        details: [{ label: "Last Day", value: "Dec 14, 2026" }, { label: "Requested total (CAD)", value: "$62.50 CAD" }],
        statusLabel: "Current request status", statusText: "Pending", actionLabel: "View My Rental",
        actionPath: "rentals/transactions?tab=renting&requestId=42#rental-42"
    };
    f.page.merge([{ ...message(1), rentalEvent: event }]);
    const eventNode = f.page.nodes.get(1);
    check(!eventNode.classList.contains("message-row-system"), "Automatic messages use the regular conversation layout");
    check(eventNode.querySelector(".message-sender").textContent === "RentRoad · Automatic message", "Automatic sender cannot impersonate a user");
    check(eventNode.querySelector(".message-content").textContent.includes("<script>title</script>"), "Event titles remain literal text");
    check(eventNode.querySelector(".message-content").children.length === 0, "Event titles cannot inject markup");
    check(eventNode.querySelector(".message-action").href.endsWith("/demo/rentals/transactions?tab=renting&requestId=42#rental-42"), "Dynamic deep links preserve application path base");
    f.page.merge([{ ...message(1), rentalEvent: { ...event, body: "Request received.\nCurrent request status: Declined", summary: "Request received.", statusText: "Declined" } }]);
    check(eventNode.querySelector("[data-rental-event-body]").textContent.includes("Declined"), "Refreshed events show current status");
    check(eventNode.querySelector("[data-rental-event-body]").textContent.startsWith("Request received."), "Lifecycle refresh removes pending wording");
    check(f.page.nodes.size === 1, "Repeated event recovery retains one chronological row");

    if (typeof print === "function") {
        print(checks + " messaging checks passed.");
    } else {
        console.log(checks + " messaging checks passed.");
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
