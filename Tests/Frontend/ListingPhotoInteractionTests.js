"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

let checks = 0;

/**
 * Verifies an observable queue or ordering result.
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

let urlCount = 0;
const revoked = [];
const URL = {
    createObjectURL: () => "blob:isolated-" + (++urlCount),
    revokeObjectURL: value => revoked.push(value)
};

runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
for (const key of ["UploadQueue.LocalPreview", "UploadQueue.Summary", "UploadQueue.Progress"]) {
    localizedFixture[key] = "[localized] " + localizedFixture[key];
}
runImageSource("wwwroot/js/localized-ui.js");
runImageSource("wwwroot/js/listing-upload-queue.js");
runImageSource("wwwroot/js/listing-image-ordering.js");

/**
 * Builds a real-shaped form using private test nodes.
 *
 * @returns {object} The isolated upload form, queue, and observable controls.
 */
function formFixture() {
    const form = new ImageTestNode("form");
    const input = new ImageTestNode("input");

    input.setAttribute("name", "File");
    input.files = [];
    const drop = new ImageTestNode();

    drop.dataset.uploadDrop = "";
    drop.append(input);
    const list = new ImageTestNode("ul");

    list.dataset.uploadQueue = "";
    const summary = new ImageTestNode("p");

    summary.dataset.uploadSummary = "";
    form.append(drop, list, summary);
    document.body.append(form);
    const queue = window.RentRoadUploadQueue.connect(form, { maxSizeBytes: 1024 });

    return {
        form,
        input,
        drop,
        list,
        summary,
        queue
    };
}

/**
 * Supplies a synthetic file reference without opening local or Azure storage.
 *
 * @param {string} name - Name of the requested field, attribute, or event.
 * @param {string} type - MIME type or synthetic event type.
 * @param {number} size - Synthetic file size in bytes.
 * @returns {object} A synthetic file reference with its name, MIME type, and size.
 */
function file(name, type = "image/png", size = 20) {
    return {
        name,
        type,
        size,
        lastModified: 10
    };
}

/**
 * Exercises actual production queue sequencing, per-file outcomes and touch/drag ordering.
 *
 * @returns {Promise<void>} Resolves when this operation completes.
 */
async function run() {
    const fixture = formFixture();
    const files = [file("one.png"), file("two.jpg", "image/jpeg"), file("three.webp", "image/webp")];

    fixture.input.files = files;
    fixture.input.emit("change");
    check(
        fixture.list.querySelector("img").alt === "[localized] Local preview of one.png",
        "Queue alternatives come from localized complete templates");
    check(
        fixture.summary.textContent === "[localized] 0 uploaded · 3 ready · 0 need attention",
        "Queue counts use shared resources and all three placeholders");
    check(
        fixture.list.children.length === 3 && fixture.queue.photos().length === 3,
        "Multiple selections produce individual local previews");
    check(
        fixture.list.textContent.includes("one.png") && fixture.list.textContent.includes("KiB"),
        "Each selected filename and size is displayed");
    fixture.queue.add([files[0]]);
    check(
        fixture.list.children.length === 3 && fixture.summary.textContent.includes("duplicate"),
        "Repeated selection is deduplicated within the queue");
    fixture.queue.add([
        file("bad.gif", "image/gif"),
        file("empty.png", "image/png", 0),
        file("large.png", "image/png", 1025)
    ]);
    check(
        fixture.list.textContent.includes("Invalid") && fixture.queue.photos().length === 3,
        "Unsupported, empty and oversized files cannot enter the upload batch");
    const beforeRemove = revoked.length;

    fixture.list.children[0].querySelector("button").emit("click");
    check(
        fixture.queue.photos().length === 2 && revoked.length === beforeRemove + 1,
        "Removing a selected file releases its local URL");
    fixture.drop.emit("drop", { dataTransfer: { files: [file("dropped.png")] } });
    check(fixture.queue.photos().length === 3, "File drop uses the same validation and preview queue");
    let release;
    const sent = [];
    const running = fixture.queue.run(async (selected, progress) => {
        sent.push(selected.name);
        progress(42);

        if (selected.name === "two.jpg") {
            await new Promise(resolve => {
                release = resolve;
            });
            const error = new Error("Rejected by server");

            error.feedback = { status: "ValidationFailed", errors: [{ message: "Invalid signature" }] };
            throw error;
        }
    });

    check(
        fixture.input.disabled && fixture.list.textContent.includes("Uploading"),
        "Queue disables duplicate selection and shows active file status");
    check(fixture.list.querySelector("progress").value === 42, "Individual transfer progress is observable");
    await fixture.queue.run(async () => {
        throw new Error("Duplicate execution");
    });
    check(sent.length === 1, "A second submission cannot duplicate an in-flight batch");
    release();
    const result = await running;

    check(
        result.uploaded === 2 && result.rejected === 1 && !result.uncertain,
        "A definite rejection retains successes and continues remaining files");
    check(sent.join(",") === "two.jpg,three.webp,dropped.png", "Uploads execute sequentially once per ready file");
    check(
        fixture.list.textContent.includes("Invalid signature")
        && fixture.list.textContent.includes("Saved to this listing"),
        "Partial results remain visible per file");
    await fixture.queue.run(async () => {
        sent.push("duplicate");
    });
    check(
        sent.length === 3 && !fixture.queue.hasPending(),
        "Confirmed and rejected entries are not retried when Upload is clicked again");
    check(fixture.queue.photos().length === 0, "Confirmed images defer to saved metadata in listing previews");
    const unknown = formFixture();
    const ambiguous = file("uncertain.png");

    unknown.queue.add([ambiguous, file("later.png")]);
    let attempts = 0;
    const uncertainty = await unknown.queue.run(async () => {
        attempts++;
        throw new Error("Connection lost");
    });

    check(
        uncertainty.uncertain && attempts === 1 && unknown.queue.hasPending(),
        "A lost response stops the batch and preserves unattempted files");
    check(
        unknown.list.textContent.includes("No automatic retry")
        && unknown.list.textContent.includes("Check saved photos"),
        "Ambiguous outcomes explicitly require reconciliation");
    unknown.queue.add([ambiguous]);
    check(
        unknown.list.children.length === 2,
        "An uncertain entry cannot be accidentally reselected as another upload");
    const cleanup = formFixture();

    cleanup.queue.add([file("cleanup.png")]);
    const pending = await cleanup.queue.run(async () => {
        const error = new Error("Metadata could not be saved");

        error.feedback = { status: "CleanupPending", errors: [{ message: "A storage file needs cleanup review." }] };
        throw error;
    });

    check(
        pending.uncertain && cleanup.list.textContent.includes("Storage cleanup is pending"),
        "SQL/blob compensation outcomes remain explicit and cannot masquerade as successful uploads");
    const beforeDispose = revoked.length;

    unknown.queue.dispose();
    check(revoked.length === beforeDispose + 2, "All remaining local URLs are disposed");

    const requests = [];

    /**
     * Captures XHR uploads without any network access.
     */
    class FakeXHR extends ImageTestNode {
        /**
         * Creates an observable upload channel.
         */
        constructor() {
            super();
            delete this.open;
            this.upload = new ImageTestNode();
            this.headers = {};
            requests.push(this);
        }

        /**
         * Records the exact existing endpoint.
         *
         * @param {string} method - HTTP method or hub method name.
         * @param {string} url - Endpoint or address to use.
         * @returns {void} Does not return a value.
         */
        open(method, url) {
            this.method = method;
            this.url = url;
        }

        /**
         * Records safe content negotiation.
         *
         * @param {string} name - Name of the requested field, attribute, or event.
         * @param {unknown} value - Value supplied to the operation.
         * @returns {void} Does not return a value.
         */
        setRequestHeader(name, value) {
            this.headers[name] = value;
        }

        /**
         * Retains the original form data with its anti-forgery token.
         *
         * @param {FormData} data - Authenticated request fields to submit.
         * @returns {void} Does not return a value.
         */
        send(data) {
            this.data = data;
        }
    }
    globalThis.XMLHttpRequest = FakeXHR;
    let progressValue = 0;
    const upload = window.RentRoadUploadQueue.send(
        "/my/listings/7/images/upload",
        { csrf: "issued-token" },
        value => {
            progressValue = value;
        });
    const xhr = requests[0];

    xhr.upload.emit("progress", {
        lengthComputable: true,
        loaded: 50,
        total: 100
    });
    check(
        progressValue === 50 && xhr.data.csrf === "issued-token" && xhr.headers.Accept === "application/json",
        "Upload progress preserves the authenticated endpoint contract");
    xhr.status = 200;
    xhr.responseText = '{"status":"Success"}';
    xhr.emit("load");
    await upload;
    check(requests.length === 1, "Successful upload sends exactly one request");
    const lost = window.RentRoadUploadQueue.send("/same", {}, () => { }).catch(error => error);

    requests[1].emit("timeout");
    check(
        (await lost).message.includes("could not be confirmed") && requests.length === 2,
        "Timeout is ambiguous and never automatically resubmitted");

    const collection = new ImageTestNode();

    document.body.append(collection);
    const cards = [1, 2, 3].map(id => {
        const card = new ImageTestNode();

        card.dataset.orderId = String(id);
        const handle = new ImageTestNode("button");

        handle.dataset.orderSurface = "";
        card.append(handle);
        collection.append(card);

        return card;
    });
    let order = null,
        moving = null,
        allowed = true;

    window.RentRoadImageOrdering.connect(
        collection,
        {
            canMove: () => allowed,

            /**
             * Records the requested image order and moved image identifier.
             *
             * @param {number[]} ids - Requested image identifiers in display order.
             * @param {number} id - Identifier of the moved image.
             * @returns {void} Does not return a value.
             */
            save: (ids, id) => {
                order = ids;
                moving = id;
            }
        });

    /**
     * Returns the fixture card selected for the current pointer scenario.
     *
     * @returns {ImageTestNode} The controlled fixture result.
     */
    document.elementFromPoint = () => cards[2];
    collection.emit(
        "pointerdown",
        {
            target: cards[0].children[0],
            pointerType: "mouse",
            pointerId: 1,
            button: 0,
            clientX: 10,
            clientY: 10
        });
    collection.emit("pointermove", {
        pointerId: 1,
        clientX: 90,
        clientY: 50
    });
    check(
        cards[0].classList.contains("is-dragging") && cards[2].classList.contains("drop-after"),
        "Desktop dragging indicates the dragged image and insertion boundary");
    collection.emit("pointerup", { pointerId: 1 });
    check(
        order.join(",") === "2,3,1" && moving === 1,
        "Drop submits a complete persisted permutation rather than a visual-only move");
    check(
        collection.children.map(card => card.dataset.orderId).join(",") === "1,2,3",
        "DOM ordering stays authoritative until confirmed service refresh");
    allowed = false;
    order = null;
    collection.emit(
        "pointerdown",
        {
            target: cards[0].children[0],
            pointerType: "mouse",
            pointerId: 2,
            button: 0,
            clientX: 10,
            clientY: 10
        });
    collection.emit("pointermove", {
        pointerId: 2,
        clientX: 90,
        clientY: 50
    });
    collection.emit("pointerup", { pointerId: 2 });
    check(order === null, "Busy and read-only states cannot begin ordering writes");
    allowed = true;

    /**
     * Returns the fixture card selected for the current pointer scenario.
     *
     * @returns {ImageTestNode} The controlled fixture result.
     */
    document.elementFromPoint = () => cards[0];
    collection.emit(
        "pointerdown",
        {
            target: cards[2].children[0],
            pointerType: "touch",
            pointerId: 9,
            clientX: 20,
            clientY: 10
        });
    collection.emit("pointermove", {
        pointerId: 9,
        clientX: 10,
        clientY: 50
    });
    collection.emit("pointerup", { pointerId: 9 });
    check(order.join(",") === "3,1,2", "Touch thumbnail ordering saves before-position permutations");
    check(
        !cards.some(card => card.classList.contains("is-dragging")),
        "Completed gestures clear temporary drag styling");
    order = null;
    const surface = new ImageTestNode();

    surface.dataset.orderSurface = "";
    cards[0].append(surface);

    /**
     * Returns the fixture card selected for the current pointer scenario.
     *
     * @returns {ImageTestNode} The controlled fixture result.
     */
    document.elementFromPoint = () => cards[2];
    collection.emit(
        "pointerdown",
        {
            target: surface,
            pointerType: "mouse",
            pointerId: 10,
            clientX: 10,
            clientY: 10
        });
    collection.emit("pointermove", {
        pointerId: 10,
        clientX: 90,
        clientY: 50
    });
    collection.emit("pointerup", { pointerId: 10 });
    check(order.join(",") === "2,3,1", "Desktop users can drag the thumbnail itself without a separate handle");
    order = null;
    collection.emit(
        "pointerdown",
        {
            target: cards[0].children[0],
            pointerType: "touch",
            pointerId: 11,
            clientX: 10,
            clientY: 10
        });
    collection.emit("pointermove", {
        pointerId: 11,
        clientX: 90,
        clientY: 50
    });
    collection.emit("pointercancel");
    collection.emit("pointerup", { pointerId: 11 });
    check(order === null, "Cancelled gestures never save an order");

    if (typeof print === "function") {
        print(checks + " photo queue and ordering checks passed.");
    } else {
        console.log(checks + " photo queue and ordering checks passed.");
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
