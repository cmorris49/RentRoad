"use strict";
let passed = 0;
let microtasks = [];
let nextUrl = 0;
let revoked = [];

/**
 * Checks one observable preview or submission behaviour.
 *
 * @param {boolean} condition - Condition that must hold.
 * @param {string} message - Text describing the result.
 * @returns {void} Does not return a value.
 */
function check(condition, message) {
    if (!condition) {
        throw new Error(message);
    }

    passed++;
}

/**
 * Provides only the DOM surface used by the upload enhancement.
 */
class Element {
    /**
     * Creates independent listeners, attributes and child lookups.
     */
    constructor() {
        this.events = {};
        this.children = {};
        this.attributes = {};
        this.textContent = "";
        this.hidden = true;
        this.disabled = false;
    }

    /**
     * Captures native event handlers.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {Function} listener - Listener registered for the event.
     * @returns {void} Does not return a value.
     */
    addEventListener(name, listener) {
        this.events[name] = listener;
    }

    /**
     * Resolves a predefined child.
     *
     * @param {string} selector - Selector used to locate matching elements.
     * @returns {object|undefined} The matching fixture node, or the fixture-specific missing value.
     */
    querySelector(selector) {
        return this.children[selector];
    }

    /**
     * Records accessible state.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @param {unknown} value - Value supplied to the operation.
     * @returns {void} Does not return a value.
     */
    setAttribute(name, value) {
        this.attributes[name] = value;
    }

    /**
     * Removes DOM state including prior image URLs.
     *
     * @param {string} name - Name of the requested field, attribute, or event.
     * @returns {void} Does not return a value.
     */
    removeAttribute(name) {
        delete this.attributes[name];

        if (name === "src") {
            this.src = null;
        }
    }
}

/**
 * Runs production code under macOS JavaScriptCore or Node without network/browser packages.
 *
 * @returns {void} Does not return a value.
 */
function runSource() {
    const path = "wwwroot/js/listing-image-management.js";

    if (typeof load === "function") {
        load(path);
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync(path, "utf8"));
    }
}

/**
 * Installs a private browser-shaped fixture with controlled object URLs and validation.
 *
 * @returns {object} The isolated nodes and state exposed by the fixture.
 */
function fixture() {
    const form = new Element();
    const nodes = {};

    for (const name of [
        "image-file",
        "upload-preview",
        "upload-preview-image",
        "upload-preview-caption",
        "upload-preview-status",
        "upload-submit"
    ]) {
        nodes[name] = new Element();
        form.children["[data-" + name + "]"] = nodes[name];
    }

    nodes["image-file"].files = [];
    form.valid = true;

    /**
     * Returns the fixture form validity state.
     *
     * @returns {boolean} The controlled fixture result.
     */
    form.checkValidity = () => form.valid;
    globalThis.document = { querySelectorAll: () => [form] };
    globalThis.window = new Element();
    globalThis.URL = {
        createObjectURL: () => "blob:fixture-" + ++nextUrl,
        revokeObjectURL: value => revoked.push(value)
    };

    /**
     * Queues a callback for explicit execution by the test.
     *
     * @param {Function} callback - Callback executed or retained by the fixture.
     * @returns {number} The controlled fixture result.
     */
    globalThis.queueMicrotask = callback => microtasks.push(callback);
    microtasks = [];
    revoked = [];

    if (typeof load === "function") {
        load("Tests/Frontend/LocalizedResourceFixture.js");
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync(
            "Tests/Frontend/LocalizedResourceFixture.js",
            "utf8"));
    }

    localizedFixture["ListingImages.LocalPreviewOnlyChooseUploadImageToSaveIt"] = "<localized & preview> " + localizedFixture["ListingImages.LocalPreviewOnlyChooseUploadImageToSaveIt"];

    if (typeof load === "function") {
        load("wwwroot/js/localized-ui.js");
    } else {
        require("node:vm").runInThisContext(require("node:fs").readFileSync("wwwroot/js/localized-ui.js", "utf8"));
    }

    runSource();

    return { form, nodes };
}

/**
 * Flushes callbacks after all synthetic validation listeners have run.
 *
 * @returns {void} Does not return a value.
 */
function flush() {
    const pending = microtasks;

    microtasks = [];

    for (const callback of pending) {
        callback();
    }
}

/**
 * Creates a cancellable native-shaped submission event.
 *
 * @returns {object} A cancellable synthetic submission event.
 */
function submissionEvent() {
    return {
        defaultPrevented: false,

        /**
         * Records cancellation on the synthetic event.
         *
         * @returns {void} Does not return a value.
         */
        preventDefault() {
            this.defaultPrevented = true;
        }
    };
}

const preview = fixture();

preview.nodes["image-file"].files = [{ name: "<photo>.png" }];
preview.nodes["image-file"].events.change();
check(
    preview.nodes["upload-preview-status"].textContent.startsWith("<localized & preview> "),
    "Upload feedback receives resource text without HTML parsing");
check(!preview.nodes["upload-preview"].hidden, "Selected file has a local preview");
check(preview.nodes["upload-preview-caption"].textContent === "<photo>.png", "Filename is text, not HTML");
check(
    preview.nodes["upload-preview-status"].textContent.includes("Local preview only"),
    "Preview is not claimed to be an upload");
const first = preview.nodes["upload-preview-image"].src;

preview.nodes["image-file"].events.change();
check(revoked.includes(first), "Changing files revokes the old URL");
preview.nodes["upload-preview-image"].events.error();
check(preview.nodes["upload-preview"].hidden, "An invalid preview hides the broken image");
check(
    preview.nodes["upload-preview-status"].textContent.includes("server will validate"),
    "Decode failure preserves server authority");
preview.nodes["image-file"].files = [];
preview.nodes["image-file"].events.change();
check(
    preview.nodes["upload-preview-image"].src === null,
    "Clearing file selection removes the previous source");

const invalid = fixture();
const cancelled = submissionEvent();

invalid.form.events.submit(cancelled);
cancelled.preventDefault();
flush();
check(!invalid.nodes["upload-submit"].disabled, "Client validation cancellation leaves the button usable");
invalid.form.valid = false;
invalid.form.events.submit(submissionEvent());
flush();
check(!invalid.nodes["upload-submit"].disabled, "Native invalidity leaves the button usable");
invalid.form.valid = true;
invalid.form.events.submit(submissionEvent());
flush();
check(invalid.nodes["upload-submit"].disabled, "An accepted submit disables the upload button");
check(invalid.form.attributes["aria-busy"] === "true", "Upload progress is accessible");
const duplicate = submissionEvent();

invalid.form.events.submit(duplicate);
check(duplicate.defaultPrevented, "A duplicate submission is prevented");
window.events.pageshow();
check(!invalid.nodes["upload-submit"].disabled, "Back navigation restores the button");
check(!invalid.form.attributes["aria-busy"], "Back navigation clears busy state");
invalid.nodes["image-file"].files = [{ name: "restored.png" }];
invalid.nodes["image-file"].events.change();
const beforePageHide = invalid.nodes["upload-preview-image"].src;

window.events.pagehide();
check(revoked.includes(beforePageHide), "Leaving the page releases its object URL");
window.events.pageshow();
check(
    invalid.nodes["upload-preview-image"].src !== beforePageHide,
    "Back navigation regenerates the selected preview URL");

if (typeof print === "function") {
    print(passed + " image management checks passed.");
} else {
    console.log(passed + " image management checks passed.");
}
