"use strict";
let checks = 0;

/**
 * Checks observable UI behaviour without a browser or network.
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
 * Supplies a minimal DOM node with safe text-only content.
 */
class TestNode {
    /**
     * Creates independent DOM state.
     */
    constructor() {
        this.nodes = {};
        this.events = {};
        this.dataset = {};
        this.attrs = {};
        this.childNodes = [];
        this.hidden = false;
        this.value = "";
        this.defaultValue = "";
        this.disabled = false;
        this.open = false;
        this.options = [];
        this.files = [];
    }

    /**
     * Gets an explicitly scoped child.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {TestNode} The matching fixture node, or the fixture-specific missing value.
     */
    querySelector(selector) {
        return this.nodes[selector] ?? (this.nodes[selector] = new TestNode());
    }

    /**
     * Returns only the preview elements used by the production enhancement.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {TestNode[]} Matching fixture descendants in their returned order.
     */
    querySelectorAll(selector) {
        return selector.startsWith("[data-preview-") ? [this.querySelector(selector)] : [];
    }

    /**
     * Captures native event handlers.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {Function} handler - Handler registered for the event.
     * @returns {void} Does not return a value.
     */
    addEventListener(name, handler) {
        this.events[name] = handler;
    }

    /**
     * Records accessible attributes.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    setAttribute(name, value) {
        this.attrs[name] = value;
    }

    /**
     * Removes accessible or image attributes.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {void} Does not return a value.
     */
    removeAttribute(name) {
        delete this.attrs[name];

        if (name === "src") {
            this.src = null;
        }
    }

    /**
     * Checks explicit action flags.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {boolean} Whether the attribute is present.
     */
    hasAttribute(name) {
        return Object.prototype.hasOwnProperty.call(this.attrs, name);
    }

    /**
     * Returns this node for button delegation only.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {TestNode|null} The matching fixture node or null.
     */
    closest(selector) {
        return selector === "button" ? this : null;
    }

    /**
     * Recognizes period forms only when explicitly configured.
     *
     * @returns {boolean} Whether this node matches the supported selector.
     */
    matches() {
        return false;
    }

    /**
     * Adds child nodes safely.
     *
     * @param {...TestNode} nodes - Nodes to append in their supplied order.
     * @returns {void} Does not return a value.
     */
    append(...nodes) {
        this.childNodes.push(...nodes);
    }

    /**
     * Replaces children without parsing HTML.
     *
     * @param {...TestNode} nodes - Nodes to append in their supplied order.
     * @returns {void} Does not return a value.
     */
    replaceChildren(...nodes) {
        this.childNodes = [...nodes];
        this.content = "";
    }

    /**
     * Clones test content for success feedback.
     *
     * @returns {TestNode} A copy of the fixture content.
     */
    cloneNode() {
        const node = new TestNode();

        node.content = this.textContent;

        return node;
    }

    /**
     * Opens the native-dialog analogue.
     *
     * @returns {void} Does not return a value.
     */
    showModal() {
        this.open = true;
    }

    /**
     * Closes the dialog without losing editor state.
     *
     * @returns {void} Does not return a value.
     */
    close() {
        this.open = false;
        this.events.close?.();
    }

    /**
     * Supplies browser validation acceptance.
     *
     * @returns {boolean} The fixture validation result.
     */
    checkValidity() {
        return true;
    }

    /**
     * Resets only the explicitly submitted date form.
     *
     * @returns {void} Does not return a value.
     */
    reset() {
        for (const input of Object.values(this.periodInputs || {})) {
            input.value = input.defaultValue;
        }
    }

    /**
     * Keeps focus feedback observable without a layout engine.
     *
     * @returns {void} Does not return a value.
     */
    scrollIntoView() { }

    /**
     * Records restored keyboard focus after a saved ordering operation.
     *
     * @returns {void} Does not return a value.
     */
    focus() {
        this.focused = true;
    }

    /**
     * Supplies a media container for image fallback state.
     *
     * @returns {TestNode} The fixture parent node.
     */
    get parentElement() {
        return this.parent ?? (this.parent = new TestNode());
    }

    /**
     * Returns child elements for empty-state checks.
     *
     * @returns {TestNode[]} The fixture child nodes.
     */
    get children() {
        return this.childNodes;
    }

    /**
     * Retains text literally, including markup-looking user input.
     *
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    set textContent(value) {
        this.content = String(value);
        this.childNodes = [];
    }

    /**
     * Reads rendered feedback text.
     *
     * @returns {string} The combined literal text of this node and its descendants.
     */
    get textContent() {
        return (this.content || "") + this.childNodes.map(node => node.textContent).join("");
    }
}

const inputs = Object.fromEntries([
    "Title",
    "Description",
    "Category",
    "Condition",
    "DailyPriceCad",
    "PickupArea",
    "Latitude",
    "Longitude"
].map(name => [name, new TestNode()]));

inputs.Category.options = [{ value: "Cameras", textContent: "Cameras" }];
inputs.Condition.options = [{ value: "Good", textContent: "Good" }];
const fields = new TestNode();

fields.elements = { namedItem: name => inputs[name] };
fields.querySelector('[name="__RequestVerificationToken"]').value = "isolated-csrf";
const periodForms = ["windows", "blocks"].map(group => {
    const form = new TestNode();

    form.dataset = { group, recordId: "" };
    form.periodInputs = Object.fromEntries(["StartDate", "LastDay", "Reason"].map(name => [name, new TestNode()]));
    form.elements = { namedItem: name => form.periodInputs[name] };

    /**
     * Matches the availability-form selector used by the editor fixture.
     *
     * @param {string} selector - Selector to resolve against the fixture.
     * @returns {boolean} The controlled fixture result.
     */
    form.matches = selector => selector === "[data-editor-period]";

    return form;
});
const root = new TestNode();

root.dataset = { listingId: "0", listingStatus: "Draft" };
root.nodes["[data-editor-fields]"] = fields;
const upload = new TestNode();

root.nodes["[data-editor-upload]"] = upload;
const file = upload.querySelector('[name="File"]');
const dialog = root.querySelector("[data-editor-dialog]");

root.querySelector("[data-photo-template]").content = { firstElementChild: new TestNode() };

/**
 * Supplies fixed containment for the isolated editor fixture.
 *
 * @returns {boolean} The controlled fixture result.
 */
root.contains = () => true;

/**
 * Resolves only the editor controls and availability inputs configured by this fixture.
 *
 * @param {string} selector - Selector to resolve against the fixture.
 * @returns {TestNode[]} The controlled fixture result.
 */
root.querySelectorAll = selector => selector === "[data-editor-write]"
    ? [root.querySelector("[data-editor-save]"), root.querySelector("[data-editor-review]")]
    : selector === "form[data-editor-period]"
        ? periodForms
        : selector === "form[data-editor-period] input"
            ? periodForms.flatMap(form => Object.values(form.periodInputs))
            : [];
const document = {
    querySelectorAll: selector => selector === "[data-listing-editor]" ? [root] : [],
    createElement: () => new TestNode(),

    /**
     * Creates a literal text node for the isolated document.
     *
     * @param {string} text - Literal text to retain in the fixture node.
     * @returns {TestNode} The controlled fixture result.
     */
    createTextNode: text => {
        const node = new TestNode();

        node.textContent = text;

        return node;
    }
};
const window = {
    RentRoadListingDates: { connect: () => ({ hydrate() {}, validate() { return true; }, snapshot() { return {version:0,ranges:[{first:"2027-01-01",last:"2027-01-31"}]}; }, accept() {}, isDirty() { return false; } }) },
    events: {},

    /**
     * Records a listener for controlled event dispatch.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {Function} handler - Handler registered for the event.
     * @returns {void} Does not return a value.
     */
    addEventListener(name, handler) {
        this.events[name] = handler;
    }
};
const location = { href: "http://isolated.test/my/listings/create", hash: "" };
const history = {
    /**
     * Records replacement navigation without accessing the browser.
     *
     * @param {unknown} _state - Unused history state supplied by the caller.
     * @param {string} _title - Unused history title supplied by the caller.
     * @param {string} path - Repository file or route path to use.
     * @returns {void} Does not return a value.
     */
    replaceState(_state, _title, path) {
        location.href = "http://isolated.test" + path;
    }
};
const sessionStorage = {
    values: new Map(),

    /**
     * Reads a value from the isolated storage fixture.
     *
     * @param {string} key - Resource or entry key to resolve.
     * @returns {unknown} The stored fixture value, or undefined when absent.
     */
    getItem(key) {
        return this.values.get(key);
    },

    /**
     * Stores a value in the isolated storage fixture.
     *
     * @param {string} key - Resource or entry key to resolve.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    setItem(key, value) {
        this.values.set(key, value);
    },

    /**
     * Removes a value from the isolated storage fixture.
     *
     * @param {string} key - Resource or entry key to resolve.
     * @returns {void} Does not return a value.
     */
    removeItem(key) {
        this.values.delete(key);
    }
};

/**
 * Implements only form entries used by the editor, with immutable request snapshots.
 */
class FormData {
    /**
     * Captures editable form values at request start.
     *
     * @param {object} form - Isolated form supplied by the fixture.
     */
    constructor(form) {
        this.values = new Map();

        if (form === fields) {
            for (const [name, input] of Object.entries(inputs)) {
                this.values.set(name, input.value);
            }
        }

        if (form?.periodInputs) {
            for (const [name, input] of Object.entries(form.periodInputs)) {
                this.values.set(name, input.value);
            }
        }

        this.values.set("__RequestVerificationToken", "isolated-csrf");
    }

    /**
     * Sets a narrow request field.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    set(name, value) {
        this.values.set(name, value);
    }

    /**
     * Appends a requested image ID.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    append(name, value) {
        const previous = this.values.get(name) || [];

        this.values.set(name, [...previous, value]);
    }

    /**
     * Returns request entries.
     *
     * @returns {IterableIterator<[string, unknown]>} The stored request entries in insertion order.
     */
    entries() {
        return this.values.entries();
    }
}

/**
 * Supplies query strings without web-platform dependencies.
 */
class URLSearchParams {
    /**
     * Allocates query entries.
     */
    constructor() {
        this.values = new Map();
    }

    /**
     * Stores a query parameter.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    set(name, value) {
        this.values.set(name, value);
    }

    /**
     * Serializes test query parameters.
     *
     * @returns {string} The serialized query parameters.
     */
    toString() {
        return Array.from(this.values).map(([key, value]) => key + "=" + value).join("&");
    }
}

const revoked = [];
let localPhotos = [];
let queueRender = null;

window.RentRoadGallery = {
    /**
     * Records the photos supplied to the isolated gallery fixture.
     *
     * @param {object} gallery - Isolated gallery supplied by the fixture.
     * @param {object[]} photos - Photo descriptors in their intended display order.
     * @returns {void} Does not return a value.
     */
    setPhotos(gallery, photos) {
        gallery.photos = photos;
    }
};
window.RentRoadImageOrdering = {
    /**
     * Accepts ordering setup without adding behavior to the isolated fixture.
     *
     * @returns {void} Does not return a value.
     */
    connect() { }
};
window.RentRoadUploadQueue = {
    /**
     * Connects the isolated upload queue and exposes its local preview state.
     *
     * @param {object} _form - Unused upload form supplied to the fixture.
     * @param {object} options - Options used by this component.
     * @returns {object} The local upload queue controller and its preview accessors.
     */
    connect(_form, options) {
        queueRender = options.render;
        file.addEventListener(
            "change",
            () => {
                if (localPhotos.length) {
                    revoked.push("blob:isolated-preview");
                }

                localPhotos = file.files.length ? [{ url: "blob:isolated-preview" }] : [];
                options.changed();
            });

        return {
            photos: () => localPhotos,
            entries: () => localPhotos.map((photo, index) => ({ ...photo, id: index + 1, status: "Ready", file: {name: "local.png"} })),
            hasPending: () => localPhotos.length > 0,
            needsAttention: () => localPhotos.length > 0,
            hasUncertain: () => false,
            run: async () => { localPhotos = []; return {uploaded:1, rejected:0, uncertain:false}; },
            forgetSaved() {}
        };
    }
};

/**
 * Supplies safe local URLs and the observed editor query.
 */
let explicitEditorToken = null;
let sessionResponder = null;

class URL {
    /**
     * Reads only an optional editor token.
     */
    constructor() {
        this.searchParams = { get: () => explicitEditorToken };
    }

    /**
     * Creates a browser-local test preview identifier.
     *
     * @returns {string} The isolated preview URL.
     */
    static createObjectURL() {
        return "blob:isolated-preview";
    }

    /**
     * Records resource disposal.
     *
     * @param {string} value - Local preview URL to release.
     * @returns {void} Does not return a value.
     */
    static revokeObjectURL(value) {
        revoked.push(value);
    }
}

const calls = [];
let editWhileSaving = false;
let validReview = false;
let submittedOrder = null;
let current = {
    token: "session",
    listingId: null,
    status: "Draft",
    ownerDisplayName: "Test owner",
    fields: {},
    images: [],
    windows: [],
    blocks: []
};

/**
 * Responds to controlled endpoints without performing network I/O.
 *
 * @param {string} path - Repository file or route path to use.
 * @param {object} options - Options used by this component.
 * @returns {Promise<object>} The controlled JSON response for the requested endpoint.
 */
async function fetch(path, options) {
    calls.push(path);

    if (path.includes("/editor/session") && sessionResponder) {
        return sessionResponder(path);
    }

    let body;

    if (path.includes("/save")) {
        if (!current.listingId) {
            check(sessionStorage.getItem("rentroad-new-editor-write") === current.token,
                "A first write records its unresolved receipt before sending");
        }

        current = { ...current, listingId: 8 };

        if (editWhileSaving) {
            inputs.Title.value = "Newer <b>title</b>";
        }

        body = { state: current };
    } else if (path.includes("/review")) {
        const proposed = Object.fromEntries(Object.entries(inputs).map(([key, input]) => [key[0].toLowerCase() + key.slice(1), input.value]));

        body = {
            review: {
                state: { ...current, fields: proposed },
                nonce: validReview ? "review-receipt" : null,
                errors: validReview
                    ? []
                    : [{ field: "Images", message: "Add at least one stored listing image before publishing." }]
            }
        };
    } else if (path.includes("/confirm")) {
        check(
            options.body.values.get("nonce") === "review-receipt",
            "Confirmation must use the server review receipt");
        current = { ...current, status: "Published" };
        body = { state: current };
    } else if (path.includes("/images/order")) {
        submittedOrder = options.body.values.get("ImageIds").map(Number);
        current = {
            ...current,
            images: submittedOrder.map((id, displayOrder) => ({ ...current.images.find(image => image.id === id), displayOrder }))
        };
        body = { status: "Success" };
    } else if (path.includes("/availability/")) {
        check(
            options.body.values.get("LastDay") === "2027-01-31",
            "Date transport must send the inclusive last day for server conversion");
        periodForms[0].periodInputs.LastDay.value = "2027-03-01";
        body = { status: "Success" };
    } else {
        body = { state: current, maxImageSizeBytes: 5242880 };
    }

    return {
        ok: true,
        redirected: false,
        headers: { get: () => "application/json" },
        json: async () => body
    };
}

/**
 * Loads actual production JavaScript under JavaScriptCore or Node.
 *
 * @returns {void} Does not return a value.
 */
function productionSource() {
    if (typeof load === "function") {
        load("Tests/Frontend/LocalizedResourceFixture.js");
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync(
            "Tests/Frontend/LocalizedResourceFixture.js",
            "utf8"));
    }

    for (const key of ["ListingEditor.BrowseCardPreview", "ListingEditor.NewerEdits", "ListingStatus.Draft"]) {
        localizedFixture[key] = "[localized] " + localizedFixture[key];
    }

    if (typeof load === "function") {
        load("wwwroot/js/localized-ui.js");
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync("wwwroot/js/localized-ui.js", "utf8"));
    }

    if (typeof load === "function") {
        load("wwwroot/js/listing-editor.js");
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync("wwwroot/js/listing-editor.js", "utf8"));
    }
}

/**
 * Allows the production promise pipeline to settle without timers or sleeping.
 *
 * @returns {Promise<void>} Resolves when this operation completes.
 */
async function settle() {
    for (let index = 0;index < 30;index++) {
        await Promise.resolve();
    }
}

/**
 * Activates an actual delegated production action.
 *
 * @param {string} flag - Data attribute identifying the delegated action.
 * @param {unknown} value - Value supplied to the operation.
 * @returns {void} Does not return a value.
 */
function click(flag, value = "") {
    const button = new TestNode();

    if (flag === "data-editor-preview") {
        button.dataset.editorPreview = value;
    } else {
        button.attrs[flag] = "";
    }

    root.events.click({ target: button });
}

/**
 * Exercises cached receipt renewal without retrying writes or replacing entered fields.
 *
 * @returns {Promise<void>} Resolves after all isolated recovery scenarios finish.
 */
async function recoveryChecks() {
    const scenarios = [
        { name: "stale implicit cache", cached: "stale", failure: 409, status: "Conflict", renewed: true },
        { name: "unresolved expired creation", cached: "stale", pending: true, failure: 409, status: "Conflict" },
        { name: "explicit expired link", cached: "stale", explicit: "expired", failure: 409, status: "Conflict" },
        { name: "unavailable service", cached: "valid", failure: 503, status: "PersistenceFailed" },
        { name: "unrelated conflict", cached: "valid", failure: 409, status: "ReconciliationRequired" },
        { name: "valid cached receipt", cached: "valid" },
        { name: "valid explicit receipt", cached: "other", explicit: "valid" },
        { name: "fresh visit" },
        { name: "existing listing ignores cache", cached: "stale", listingId: 8 }
    ];

    for (const scenario of scenarios) {
        calls.length = 0;
        sessionStorage.values.clear();
        explicitEditorToken = scenario.explicit ?? null;
        root.dataset.listingId = String(scenario.listingId ?? 0);
        root.dataset.listingStatus = "Draft";
        root.querySelector("[data-editor-errors]").hidden = true;
        inputs.Title.value = "Keep my entered title";
        location.href = "http://isolated.test/my/listings/create"
            + (scenario.explicit ? "?editor=" + scenario.explicit : "");
        current = {
            token: "renewed", listingId: scenario.listingId ?? null, status: "Draft",
            fields: { title: "Do not overwrite" }, images: [], windows: [], blocks: []
        };

        if (scenario.cached) {
            sessionStorage.setItem("rentroad-new-editor", scenario.cached);
        }

        if (scenario.pending) {
            sessionStorage.setItem("rentroad-new-editor-write", scenario.cached);
        }

        sessionResponder = path => {
            const failed = scenario.failure && calls.length === 1;

            return {
                ok: !failed,
                status: failed ? scenario.failure : 200,
                redirected: false,
                headers: { get: () => "application/json" },
                json: async () => failed
                    ? { status: scenario.status, errors: [{ field: "", message: "Receipt unavailable" }] }
                    : { state: current, maxImageSizeBytes: 5242880 }
            };
        };
        productionSource();
        await settle();
        const failed = scenario.failure && !scenario.renewed;

        check(calls.length === (scenario.renewed ? 2 : 1), scenario.name + " opens only expected metadata");
        check(calls.every(path => path.includes("/editor/session")), scenario.name + " never retries a mutation");
        check(inputs.Title.value === "Keep my entered title", scenario.name + " preserves entered values");
        check(root.querySelector("[data-editor-save]").disabled === Boolean(failed),
            scenario.name + " keeps failed sessions blocked and valid editors usable");
        check(root.querySelector("[data-editor-errors]").hidden === !failed,
            scenario.name + " retains genuine failure feedback");

        if (scenario.renewed) {
            check(calls[0].includes("token=stale") && calls[1] === "/my/listings/editor/session",
                "Only a stale implicit hint permits token-free metadata renewal");
            check(sessionStorage.getItem("rentroad-new-editor") === "renewed"
                && location.href.includes("editor=renewed"), "Renewed receipt replaces the stale hint and URL");
        }

        if (scenario.explicit) {
            check(calls[0].includes("token=" + scenario.explicit), "Explicit links take precedence over cached hints");
        }

        if (scenario.listingId) {
            check(calls[0].includes("listingId=8") && !calls[0].includes("token="),
                "Known listing recovery uses its ID without adopting stale new-listing hints");
        }
    }
}

/**
 * Exercises creation, concurrent typing, local previews and explicit confirmation.
 *
 * @returns {Promise<void>} Resolves when this operation completes.
 */
async function run() {
    productionSource();
    await settle();
    check(
        root.querySelector("[data-editor-status]").textContent === "[localized] Draft",
        "Status labels are resources while transport remains Draft");
    check(calls.length === 1 && current.listingId === null, "Opening the editor must not create a draft");
    check(root.querySelector("[data-editor-photos]").hidden, "The empty photo collection is hidden");
    localPhotos = [{url:"blob:removing",removeAfterUpload:true}];
    queueRender();
    check(root.querySelector("[data-editor-photos]").hidden,"Removed in-flight selections leave the visible grid immediately");
    localPhotos = [{url:"blob:active"}];
    queueRender();
    check(!root.querySelector("[data-editor-photos]").hidden,"Other pending selections remain visible");
    localPhotos = [];
    queueRender();
    inputs.Title.value = "Captured title";
    inputs.Description.value = "Description with <script>markup</script>";
    inputs.Category.value = "Cameras";
    inputs.Condition.value = "Good";
    inputs.DailyPriceCad.value = "25.99";
    inputs.PickupArea.value = "Vancouver";
    editWhileSaving = true;
    root.events.submit({
        target: fields,

        /**
         * Accepts event cancellation for this controlled interaction.
         *
         * @returns {void} Does not return a value.
         */
        preventDefault() { }
    });
    await settle();
    check(current.listingId === 8, "An intentional save should obtain the internal listing ID");
    check(!sessionStorage.getItem("rentroad-new-editor-write"),
        "A confirmed listing ID clears the unresolved creation marker");
    check(inputs.Title.value === "Newer <b>title</b>", "A completed save must retain newer entered values");
    check(
        root.querySelector("[data-editor-notice]").textContent.includes("Newer edits still need saving"),
        "Feedback must identify unsaved concurrent edits");
    check(
        root.querySelector("[data-editor-notice]").textContent.startsWith("[localized] "),
        "Dynamic save-state feedback formats the localized complete sentence");
    check(location.href.endsWith("/my/listings/8/edit"), "History should adopt the known ID without navigation");
    const beforePreview = calls.length;

    file.files = [{ name: "local.png" }];
    file.events.change();
    check(root.querySelector("[data-editor-photos]").children.length === 8, "A ready selection fills one shared eight-slot grid");
    click("data-editor-preview", "card");
    check(
        dialog.querySelector("#editor-dialog-title").textContent === "[localized] Browse Card Preview",
        "Runtime preview titles use the server catalogue");
    check(dialog.open, "The private preview should open without navigation");
    check(
        dialog.querySelector("[data-preview-title]").textContent === "Newer <b>title</b>",
        "Preview titles must use unsaved values as literal text");
    check(
        dialog.querySelector("[data-preview-price]").textContent === "CA$25.99",
        "Card preview must show CAD pricing");
    check(
        dialog.querySelector("[data-preview-card-gallery]").photos[0].url === "blob:isolated-preview",
        "Selected local photos should preview before upload");
    check(calls.length === beforePreview, "Selecting photos and opening previews must not save or publish");
    click("data-editor-close");
    file.files = [];
    file.events.change();
    check(
        root.querySelector("[data-editor-photos]").hidden,
        "Removing all ready selections hides the grid");
    check(revoked.includes("blob:isolated-preview"), "Replacing a local photo must release its object URL");
    editWhileSaving = false;
    periodForms[0].periodInputs.StartDate.value = "2027-01-01";
    periodForms[0].periodInputs.LastDay.value = "2027-01-31";
    periodForms[1].periodInputs.Reason.value = "Keep this private note";
    root.events.submit({
        target: periodForms[0],

        /**
         * Accepts event cancellation for this controlled interaction.
         *
         * @returns {void} Does not return a value.
         */
        preventDefault() { }
    });
    await settle();
    check(
        periodForms[0].periodInputs.LastDay.value === "2027-03-01",
        "Inline completion must retain newer edits to the same date form");
    check(
        periodForms[1].periodInputs.Reason.value === "Keep this private note",
        "Updating one period must not clear another form");
    check(
        root.querySelector("[data-editor-notice]").textContent.includes("Newer date edits"),
        "Date feedback must identify unsaved concurrent changes");
    let warned = false;

    window.events.beforeunload({
        /**
         * Records that unsaved navigation was prevented.
         *
         * @returns {void} Does not return a value.
         */
        preventDefault() {
            warned = true;
        }
    });
    check(warned, "Leaving with an unsubmitted date edit should warn");
    current.images = [1, 2, 3].map((id, displayOrder) => ({
        id,
        url: "/secure/" + id,
        displayOrder,
        isPrimary: id === 2
    }));
    root.events.submit({
        target: fields,

        /**
         * Accepts event cancellation for this controlled interaction.
         *
         * @returns {void} Does not return a value.
         */
        preventDefault() { }
    });
    await settle();
    const move = new TestNode();

    move.dataset.photoAction = "up";
    move.dataset.imageId = "3";
    root.events.click({ target: move });
    await settle();
    check(submittedOrder.join(",") === "1,3,2", "Accessible Move up must submit a complete persisted order");
    check(
        current.images.find(image => image.isPrimary).id === 2,
        "Ordering must preserve the explicit primary selection");
    check(
        root.querySelector('[data-order-id="3"] [data-order-surface]').focused,
        "Ordering completion restores keyboard focus after controls are enabled");
    click("data-editor-preview", "card");
    check(
        dialog.querySelector("[data-preview-card-gallery]").photos.map(photo => photo.id).join(",") === "2,1,3",
        "Card preview places the primary first and retains the remaining saved order");
    check(
        dialog.querySelector("[data-preview-details-gallery]").photos[0].id === 2,
        "Full preview uses the same primary selection");
    click("data-editor-close");
    click("data-editor-review");
    await settle();
    check(
        dialog.querySelector("[data-review-errors]").querySelector("ul").textContent.includes("stored listing image"),
        "Review must show server publication requirements");
    check(root.querySelector("[data-editor-confirm]").disabled, "Incomplete review must not allow confirmation");
    check(!calls.some(path => path.includes("/confirm")), "Upload Listing must not publish directly");
    click("data-editor-close");
    localPhotos = [{ url: "blob:still-unsaved" }];
    validReview = true;
    click("data-editor-review");
    await settle();
    check(
        !root.querySelector("[data-editor-confirm]").disabled,
        "A valid server review enables final confirmation");
    check(
        dialog.querySelector("[data-preview-details-gallery]").photos.every(photo => !photo.url.startsWith("blob:")),
        "Publication review must exclude unsaved local photos");
    check(
        localPhotos.length === 0,
        "Review waits for pending photos before enabling confirmation");
    click("data-editor-confirm");
    await settle();
    check(
        calls.filter(path => path.includes("/confirm")).length === 1,
        "Only explicit final confirmation should publish");
    check(
        root.querySelector("[data-editor-notice]").textContent.includes("Your listing is published"),
        "Successful publication must be announced");
    check(root.querySelector("[data-editor-confirm]").disabled, "Completed confirmation must not be resubmitted");

    await recoveryChecks();

    if (typeof print === "function") {
        print(checks + " unified editor checks passed.");
    } else {
        console.log(checks + " unified editor checks passed.");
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
