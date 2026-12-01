"use strict";
load("Tests/Frontend/ImageTestDom.js");
let checks = 0;
function check(value, message) {
    if (!value) throw new Error(message);
    checks++;
}
let sequence = 0;
const released = [];
const URL = {createObjectURL: () => "blob:" + (++sequence), revokeObjectURL: url => released.push(url)};
runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
runImageSource("wwwroot/js/listing-upload-queue.js");
function fixture(saved = 0) {
    const form = new ImageTestNode("form");
    const input = new ImageTestNode("input");
    input.setAttribute("name", "File");
    const drop = new ImageTestNode();
    drop.dataset.uploadDrop = "";
    const summary = new ImageTestNode();
    summary.dataset.uploadSummary = "";
    form.append(input, drop, summary);
    let accepted = 0;
    let removedInFlight = false;
    const queue = window.RentRoadUploadQueue.connect(form, {
        maxSizeBytes:1024, maximum:8, savedCount:() => saved, render:() => {},
        accepted:(item, result) => {
            saved++;
            accepted++;
            item.imageId = result.id;
            removedInFlight = !!item.removeAfterUpload;
        }
    });
    return {queue, summary, input, accepted:() => accepted, removedInFlight:() => removedInFlight};
}
function file(name, type = "image/png", size = 20) { return {name, type, size, lastModified:1}; }
async function run() {
    const bounded = fixture(3);
    bounded.queue.add(Array.from({length:6}, (_, index) => file(index + ".png")));
    check(bounded.queue.entries().length === 5, "Saved and accepted selections share the eight-photo cap");
    check(bounded.summary.textContent.includes("8 photos"), "Excess selection has explicit feedback");
    check(bounded.queue.needsAttention(), "Staged photos protect navigation and publication");
    let sent = 0;
    const outcome = await bounded.queue.run(async () => ({id:++sent}));
    check(outcome.uploaded === 5 && sent === 5, "Each accepted file uploads once");
    check(bounded.queue.entries().length === 0 && !bounded.queue.needsAttention(), "Acknowledged images leave the preview collection");
    check(bounded.accepted() === 5, "Acknowledged image identities reach the shared grid");
    check(released.length === 5, "Saved photos release their temporary URLs");
    await bounded.queue.run(async () => {throw new Error("No repeated upload permitted");});
    check(sent === 5, "Repeated run does not upload acknowledged files again");

    const active = fixture();
    active.queue.add([file("first.png"),file("queued.png")]);
    let resume;
    const delayed = active.queue.run(async (_file, _progress, item) => {
        if (item.file.name === "first.png") await new Promise(resolve => resume = resolve);
        return {id:item.id};
    });
    const first = active.queue.entries()[0];
    active.queue.remove(first.id);
    check(first.removeAfterUpload, "In-flight removal waits for a trusted saved identity");
    active.queue.remove(active.queue.entries()[1].id);
    active.queue.add([file("added-while-running.png")]);
    check(active.queue.entries().length === 2, "Selecting and removing queued photos works during transfer");
    resume();
    check((await delayed).uploaded === 2, "New selections join the serialized upload pass");
    check(active.removedInFlight() === false, "Later upload remains an independent entry");

    const rejected = fixture();
    rejected.queue.add([file("retry.png")]);
    let attempts = 0;
    await rejected.queue.run(async () => {attempts++; throw {feedback:{status:"StorageFailed"},message:"Synthetic failure"};});
    check(rejected.queue.entries()[0].status === "Rejected", "Definite failure remains clearly unsaved");
    check(rejected.queue.needsAttention(), "Failed photos continue to protect navigation");
    await rejected.queue.run(async () => {throw new Error("No automatic retry");});
    check(attempts === 1, "Definite failure waits for explicit Retry");
    rejected.queue.retry(rejected.queue.entries()[0].id);
    await rejected.queue.run(async () => ({id:90}));
    check(!rejected.queue.needsAttention(), "Explicit retry can save a definitely rejected file");

    for (const status of ["CleanupPending", "ReconciliationRequired", null]) {
        const unknown = fixture();
        unknown.queue.add([file("uncertain.png")]);
        const result = await unknown.queue.run(async () => {throw {feedback:status ? {status} : null,message:"Connection interrupted"};});
        check(result.uncertain && unknown.queue.hasUncertain(), "Uncertain outcome stops automatic uploads: " + status);
        unknown.queue.retry(unknown.queue.entries()[0].id);
        check(!unknown.queue.hasPending(), "Uncertain writes cannot be blindly retried: " + status);
        unknown.queue.add([file("another.png")]);
        check(unknown.queue.entries().length === 1, "New uploads wait for reconciliation: " + status);
        unknown.queue.discardUncertain();
        check(!unknown.queue.needsAttention(), "Explicit local discard leaves saved records alone: " + status);
    }
    const validation = fixture();
    validation.queue.add([file("bad.txt","text/plain"),file("big.png","image/png",2048)]);
    check(validation.queue.entries().length === 0, "Invalid files occupy no accepted slot");
    check(validation.summary.textContent.length > 0, "Invalid selections retain readable feedback");
    validation.queue.add([file("same.png"),file("same.png")]);
    check(validation.queue.entries().length === 1, "Repeated selection events do not create duplicate entries");
    check(validation.summary.textContent.includes("already"), "Duplicate selection is explained");
    const id = validation.queue.entries()[0].id;
    validation.queue.remove(id);
    check(!validation.queue.needsAttention(), "Queued removal releases the selection before any upload");
    print(checks + " automatic photo queue checks passed.");
}
run().catch(error => {print(error.stack || String(error));quit(1);});
