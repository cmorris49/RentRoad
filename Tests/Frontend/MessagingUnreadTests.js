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
document.events = {};

/**
 * Registers only the fixture event behavior required by this scenario.
 *
 * @param {string} name - Event name to register.
 * @param {Function} callback - Callback executed or retained by the fixture.
 * @returns {number} The controlled fixture result.
 */
document.addEventListener = (name, callback) => (document.events[name] ||= []).push(callback);

/**
 * Supplies an isolated timer handle without starting a real interval.
 *
 * @param {Function} callback - Callback executed or retained by the fixture.
 * @returns {number} The controlled fixture result.
 */
window.setInterval = callback => {
    window.poll = callback;

    return 1;
};

/**
 * Records or accepts timer disposal without a real interval.
 *
 * @param {number} id - Timer identifier to dispose.
 * @returns {void} Does not return a value.
 */
window.clearInterval = id => {
    window.cleared = id;
};
let checks = 0;

/**
 * Requires the actual aggregate badge and shared connection transitions to hold without external services.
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
 * Builds an independent real-protocol client double and records construction and finite reconnect
 *   configuration.
 *
 * @returns {object} The controlled transport and observable lifecycle counters.
 */
function clientFixture() {
    let constructions = 0;
    let starts = 0;
    let stops = 0;
    let reconnects = 0;
    const connection = {
        state: "Disconnected",
        events: {},
        reconnectHandlers: [],
        invocations: [],

        /**
         * Shares reconnecting callbacks with chat without creating another transport.
         *
         * @param {Function} handler - Handler registered for the event.
         * @returns {void} Does not return a value.
         */
        onreconnecting(handler) {
            this.reconnecting = handler;
        },

        /**
         * Shares close feedback independently of unread refresh.
         *
         * @param {Function} handler - Handler registered for the event.
         * @returns {void} Does not return a value.
         */
        onclose(handler) {
            this.closed = handler;
        },

        /**
         * Simulates the existing authorized conversation subscription result.
         *
         * @param {string} method - HTTP method or hub method name.
         * @param {number} id - Identifier of the affected record.
         * @returns {Promise<object>} The successful simulated hub result.
         */
        async invoke(method, id) {
            this.invocations.push([method, id]);

            return { isSuccess: true };
        },

        /**
         * Registers one server event without replacing another consumer's handler.
         *
         * @param {string} name - Name of the requested field, attribute, or event.
         * @param {Function} handler - Handler registered for the event.
         * @returns {void} Does not return a value.
         */
        on(name, handler) {
            (this.events[name] ||= []).push(handler);
        },

        /**
         * Registers a reconnect callback independently of conversation group rejoining.
         *
         * @param {Function} handler - Handler registered for the event.
         * @returns {void} Does not return a value.
         */
        onreconnected(handler) {
            this.reconnectHandlers.push(handler);
        },

        /**
         * Starts one controlled transport attempt.
         *
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async start() {
            starts++;
            this.state = "Connected";
        },

        /**
         * Stops only this fixture connection.
         *
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async stop() {
            stops++;
            this.state = "Disconnected";
        }
    };

    window.signalR = {
        LogLevel: { None: 6 },
        HubConnectionState: { Disconnected: "Disconnected", Connected: "Connected" },
        HubConnectionBuilder: class {
            /**
             * Counts actual client constructions.
             */
            constructor() {
                constructions++;
            }

            /**
             * Captures the server-generated PathBase-aware hub URL.
             *
             * @param {string} url - Endpoint or address to use.
             * @returns {object} This builder for chained configuration.
             */
            withUrl(url) {
                check(url === "/demo/hubs/messages", "Shared transport uses generated hub URL");

                return this;
            }

            /**
             * Keeps logs independent of private chat content.
             *
             * @param {number} level - Configured SignalR logging level.
             * @returns {object} This builder for chained configuration.
             */
            configureLogging(level) {
                check(level === 6, "Shared transport disables message logging");

                return this;
            }

            /**
             * Uses the official finite default retry schedule.
             *
             * @param {...unknown} args - Reconnect configuration arguments captured by the fixture.
             * @returns {object} This builder for chained configuration.
             */
            withAutomaticReconnect(...args) {
                check(args.length === 0, "No endless custom background retry policy");
                reconnects++;

                return this;
            }

            /**
             * Supplies the same underlying connection to all page consumers.
             *
             * @returns {object} The controlled transport connection.
             */
            build() {
                return connection;
            }
        }
    };
    runImageSource("wwwroot/js/messaging-realtime.js");

    return {
        connection,

        /**
         * Reads the number of connection builders created.
         *
         * @returns {number} The number of builders constructed.
         */
        get constructions() {
            return constructions;
        },

        /**
         * Reads the number of transport start attempts.
         *
         * @returns {number} The number of start attempts.
         */
        get starts() {
            return starts;
        },

        /**
         * Reads the number of transport stop attempts.
         *
         * @returns {number} The number of stop attempts.
         */
        get stops() {
            return stops;
        },

        /**
         * Reads the number of automatic reconnect configurations.
         *
         * @returns {number} The number of automatic reconnect configurations.
         */
        get reconnects() {
            return reconnects;
        }
    };
}

/**
 * Creates the real badge coordinator without automatically booting arbitrary document markup.
 *
 * @returns {object} The navigation badge and its coordinator configuration.
 */
function badgeFixture() {
    const link = new ImageTestNode("a");
    const badge = new ImageTestNode("span");

    badge.setAttribute("data-navigation-unread", "");
    badge.hidden = true;
    link.append(badge);
    const config = {
        unreadCountUrl: "/demo/messages/unread-count",
        realtime: {
            hubUrl: "/demo/hubs/messages",
            conversationUpdatedEvent: "ConversationUpdated",
            messageAvailableEvent: "MessageAvailable",
            joinMethod: "JoinConversation",
            leaveMethod: "LeaveConversation"
        }
    };
    const instance = new window.RentRoadMessagingUnread(link, config);

    return {
        link,
        badge,
        instance,
        config
    };
}

/**
 * Supplies only the existing server-authoritative unread JSON response.
 *
 * @param {number} count - Server-reported unread message count.
 * @param {number} status - HTTP status for the response or failure.
 * @returns {object} A server-shaped unread-count response.
 */
function response(count, status = 200) {
    return {
        status,
        ok: status === 200,
        json: async () => ({ isSuccess: status === 200, data: { unreadCount: count } })
    };
}

runImageSource("wwwroot/js/messaging-unread.js");

/**
 * Exercises one shared connection, aggregate counts, lifecycle hints, auth expiry and cross-tab read refresh
 *   without contents.
 *
 * @returns {Promise<void>} Resolves when this operation completes.
 */
async function run() {
    let c = clientFixture();
    let f = badgeFixture();
    const transport = window.RentRoadMessagingTransport;
    const first = transport.getConnection(f.config.realtime);
    const second = transport.getConnection(f.config.realtime);

    check(first === second && c.constructions === 1, "Navigation and chat share exactly one official connection");
    let release;

    /**
     * Supplies the controlled connection-start outcome for this scenario.
     *
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    c.connection.start = () => {
        c.connection.state = "Connecting";

        return new Promise(resolve => {
            release = resolve;
        });
    };
    const initial = transport.start(f.config.realtime);
    const simultaneous = transport.start(f.config.realtime);

    release();
    c.connection.state = "Connected";
    await Promise.all([initial, simultaneous]);
    check(c.constructions === 1, "Concurrent consumers coalesce connection start");
    await transport.start(f.config.realtime);
    check(c.connection.state === "Connected", "Already connected start is a harmless no-op");
    c.connection.state = "Reconnecting";
    let rejected = false;

    try {
        await transport.start(f.config.realtime);
    } catch {
        rejected = true;
    }

    check(rejected, "Manual start does not compete with automatic reconnect");
    await transport.stop();
    check(c.stops === 1, "Shared page lifecycle can stop its ephemeral connection");

    f = badgeFixture();
    let calls = [];

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @param {string} url - Endpoint recorded or resolved by the fixture.
     * @param {object} options - Request options or payload supplied to the fixture.
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async (url, options) => {
        calls.push({ url, options });

        return response(3);
    };
    await f.instance.refresh();
    check(
        calls[0].url === "/demo/messages/unread-count",
        "Navigation requests aggregate count without a conversation filter");
    check(
        calls[0].options.credentials === "same-origin" && calls[0].options.cache === "no-store",
        "Count uses current cookies and no private cache");
    check(
        calls[0].options.redirect === "error" && calls[0].options.body === undefined,
        "Count never follows login HTML or sends private data");
    check(
        !f.badge.hidden && f.badge.textContent === "3",
        "Positive authoritative count appears as a small numeric badge");
    check(
        f.link.title === window.RentRoadText("Conversations.Navigation"),
        "Successful badge refresh preserves the mailbox tooltip");
    check(
        f.badge.getAttribute("aria-label") === window.RentRoadText("Conversations.UnreadCount", 3),
        "Badge includes meaningful localized accessibility label");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => response(0);
    await f.instance.refresh();
    check(f.badge.hidden, "Zero badge is hidden");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => response(1);
    await f.instance.refresh();
    check(
        f.badge.getAttribute("aria-label") === window.RentRoadText("Conversations.UnreadCountOne", 1),
        "Single unread message has correct accessible singular wording");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => response(8);
    await f.instance.refresh();
    check(f.badge.textContent === "8", "Multi-conversation total comes only from the server");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<never>} Rejects with the controlled failure for this scenario.
     */
    window.fetch = async () => {
        throw new Error("private network diagnostics");
    };
    await f.instance.refresh();
    check(
        f.link.title === window.RentRoadText("Conversations.UnreadUnavailable"),
        "Failure feedback uses shared resources without technical errors");
    check(f.badge.textContent === "8", "Temporary network failure preserves last confirmed total");

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => response(-1);
    await f.instance.refresh();
    check(f.badge.textContent === "8", "Malformed counts cannot invent unread state");
    let parsed = false;

    f.instance.connection = c.connection;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => ({
        status: 401, json: async () => {
            parsed = true;
        }
    });
    await f.instance.refresh();
    check(f.badge.hidden && !parsed, "Expired auth hides private badge and is checked before JSON");
    document.visibilityState = "hidden";
    let hiddenCalls = 0;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => {
        hiddenCalls++;

        return response(1);
    };
    await f.instance.refresh();
    check(hiddenCalls === 0, "Inactive tabs do not poll");
    document.visibilityState = "visible";

    f = badgeFixture();
    let queueRelease;

    calls = [];

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<unknown>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => {
        calls.push(1);

        if (calls.length === 1) {
            return await new Promise(resolve => {
                queueRelease = resolve;
            });
        }

        return response(4);
    };
    const refreshing = f.instance.refresh();

    await f.instance.refresh();
    await f.instance.refresh();
    queueRelease(response(2));
    await refreshing;
    check(
        calls.length === 2 && f.badge.textContent === "4",
        "Concurrent event hints coalesce with a follow-up authoritative refresh");

    c = clientFixture();
    f = badgeFixture();

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => response(5);
    const channels = [];

    window.BroadcastChannel = class {
        /**
         * Records a data-free unread-refresh channel.
         *
         * @param {string} name - Name of the requested field, attribute, or event.
         */
        constructor(name) {
            this.name = name;
            this.messages = [];
            channels.push(this);
        }

        /**
         * Captures only refresh hints across tab boundaries.
         *
         * @param {unknown} value - Value supplied to the operation.
         * @returns {void} Does not return a value.
         */
        postMessage(value) {
            this.messages.push(value);
        }

        /**
         * Records channel disposal.
         *
         * @returns {void} Does not return a value.
         */
        close() {
            this.closed = true;
        }
    };
    await f.instance.start();
    check(
        c.constructions === 1 && c.starts === 1,
        "Badge initializes one shared connection on an authenticated page");
    check(
        c.connection.events.ConversationUpdated.length === 2 && c.connection.events.MessageAvailable.length === 1,
        "Badge and removable chat dispatcher share the existing ID events");
    check(
        window.poll && f.badge.textContent === "5",
        "Active page has restrained fallback and initial aggregate count");
    runImageSource("wwwroot/js/messaging.js");
    const chat = new window.RentRoadMessaging.MessagingPage(
        f.link,
        {
            conversationId: 1,
            realtime: {
                ...f.config.realtime,
                joinMethod: "JoinConversation",
                messageAvailableEvent: "MessageAvailable"
            }
        });

    /**
     * Suppresses presentation updates outside this isolated transport scenario.
     *
     * @returns {void} Does not return a value.
     */
    chat.connectionStatus = () => { };

    /**
     * Records or suppresses recovery during the current fixture lifecycle scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    chat.resume = async () => { };
    await chat.connect();
    check(
        chat.connection === c.connection && c.constructions === 1 && c.starts === 1,
        "Actual chat coordinator reuses the navigation connection without a second start");
    check(
        c.connection.invocations[0].join() === "JoinConversation,1",
        "Shared connection still performs participant-authorized group joining");
    let chatRecoveries = 0;

    /**
     * Records or suppresses recovery according to the current isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    chat.recover = async () => {
        chatRecoveries++;
    };
    c.connection.events.MessageAvailable[0]({ conversationId: 1, messageId: 4 });
    check(chatRecoveries === 1, "Central dispatcher reaches the active conversation");
    await chat.deactivate();
    check(
        c.connection.invocations.at(-1).join() === "LeaveConversation,1" && c.stops === 0,
        "Switching leaves the old authorized group while preserving the shared connection");
    c.connection.events.MessageAvailable[0]({ conversationId: 1, messageId: 5 });
    check(chatRecoveries === 1, "Disposed conversation no longer receives transport callbacks");
    const next = new window.RentRoadMessaging.MessagingPage(f.link, { conversationId: 2, realtime: f.config.realtime });

    /**
     * Suppresses presentation updates outside this isolated transport scenario.
     *
     * @returns {void} Does not return a value.
     */
    next.connectionStatus = () => { };

    /**
     * Records or suppresses recovery during the current fixture lifecycle scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    next.resume = async () => { };
    let nextRecoveries = 0;

    /**
     * Records or suppresses recovery according to the current isolated scenario.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    next.recover = async () => {
        nextRecoveries++;
    };
    await next.connect();
    c.connection.events.MessageAvailable[0]({ conversationId: 1, messageId: 6 });
    c.connection.events.MessageAvailable[0]({ conversationId: 2, messageId: 7 });
    check(nextRecoveries === 1 && chatRecoveries === 1, "A later conversation only recovers its own ID hints");
    check(
        c.constructions === 1 && c.connection.events.MessageAvailable.length === 1,
        "Conversation changes never add a second connection or central dispatcher");
    await next.deactivate();
    let refreshes = 0;

    /**
     * Records refresh intent without performing another HTTP request.
     *
     * @returns {Promise<void>} The controlled asynchronous outcome for this scenario.
     */
    f.instance.refresh = async () => {
        refreshes++;
    };
    c.connection.events.ConversationUpdated[1]({ conversationId: 2, messageId: 4 });
    c.connection.events.ConversationUpdated[1]({ conversationId: -1, messageId: 0 });
    check(refreshes === 1, "Only valid minimal ID hints refresh the badge");
    await c.connection.reconnectHandlers[1]();
    check(refreshes === 2, "Reconnect refreshes aggregate unread state");
    f.instance.readChanged();
    check(
        refreshes === 3 && channels[0].messages[0].type === "refresh",
        "Confirmed read refreshes current tab and posts a cross-tab hint");
    check(
        Object.keys(channels[0].messages[0]).join() === "type",
        "Cross-tab hints contain no message or participant data");
    channels[0].onmessage({ data: { type: "refresh" } });
    check(refreshes === 4, "Other tabs refresh counts after reads");
    check(channels[0].messages.length === 1, "Cross-tab reception does not broadcast a feedback loop");
    window.poll();
    check(refreshes === 5, "Fallback refresh does not start another transport connection");
    check(c.starts === 1, "No repeated background reconnect loop is introduced");
    f.instance.stop();
    check(channels[0].closed && window.cleared === 1, "Page exit disposes timers and refresh channel");

    c = clientFixture();

    /**
     * Supplies the controlled connection-start outcome for this scenario.
     *
     * @returns {Promise<never>} Rejects with the controlled failure for this scenario.
     */
    c.connection.start = async () => {
        throw new Error("transport unavailable");
    };
    f = badgeFixture();
    let fallbackCounts = 0;

    /**
     * Supplies the controlled HTTP outcome without contacting a network service.
     *
     * @returns {Promise<object>} The controlled asynchronous outcome for this scenario.
     */
    window.fetch = async () => {
        fallbackCounts++;

        return response(6);
    };
    await f.instance.start();
    check(
        f.badge.textContent === "6" && fallbackCounts > 0,
        "Unavailable SignalR leaves HTTP unread loading functional");
    check(!f.instance.disposed, "A transport outage does not disable navigation");

    if (typeof print === "function") {
        print(checks + " messaging navigation checks passed.");
    } else {
        console.log(checks + " messaging navigation checks passed.");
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
