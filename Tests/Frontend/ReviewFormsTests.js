"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}
let checks = 0;

/**
 * Verifies the visible state produced by the real review module.
 *
 * @param {boolean} condition - The observable requirement.
 * @param {string} message - The failure explanation.
 * @returns {void} Does not return a value.
 */
function check(condition, message) {
    if (!condition) throw new Error(message);
    checks++;
}

const panel = new ImageTestNode("section");
panel.id = "review-1";
panel.dataset.reviewPanel = "";
panel.hidden = true;
const trigger = new ImageTestNode("a");
trigger.dataset.reviewToggle = "";
trigger.setAttribute("aria-controls", panel.id);
const cancel = new ImageTestNode("a");
cancel.dataset.reviewCancel = "";
const form = new ImageTestNode("form");
form.dataset.reviewForm = "";
form.dataset.failureMessage = "Please try again.";
form.action = "/reviews/create";
form.reportValidity = () => true;
const errors = new ImageTestNode();
errors.dataset.reviewErrors = "";
Object.defineProperty(errors, "childElementCount", { get: () => errors.children.length });
const button = new ImageTestNode("button");
button.setAttribute("type", "submit");
const comment = new ImageTestNode("textarea");
comment.setAttribute("name", "Comment");
comment.value = "My retained comment";
const group = new ImageTestNode("fieldset");
group.dataset.reviewRating = "";
const stars = [];
for (let rating = 1; rating <= 5; rating++) {
    const star = new ImageTestNode("label");
    star.dataset.ratingValue = String(rating);
    const radio = new ImageTestNode("input");
    radio.setAttribute("type", "radio");
    radio.setAttribute("name", "Rating");
    radio.value = rating;
    radio.checked = rating === 3;
    star.append(radio);
    stars.push(star);
    group.append(star);
}
form.append(group, comment, errors, button);
panel.append(form, cancel);
const deletion = new ImageTestNode("form");
deletion.dataset.reviewDelete = "";
const deleteButton = new ImageTestNode("button");
deleteButton.setAttribute("type", "submit");
deletion.append(deleteButton);
document.body.append(trigger, panel, deletion);
document.getElementById = id => id === panel.id ? panel : null;
window.location = { assign: value => { window.destination = value; } };
let response = { ok: false, json: async () => ({ errors: [{ field: "Rating", message: "Choose a rating." }] }) };
let requests = 0;
let submitted;
const fetch = async (_url, options) => {
    requests++;
    submitted = options;
    return response;
};
const FormData = class {
    constructor(value) {
        this.form = value;
    }
};
runImageSource("wwwroot/js/review-forms.js");
check(trigger.emit("click").prevented && !panel.hidden, "Open expands the dedicated panel");
check(trigger.getAttribute("aria-expanded") === "true", "Expanded state is accessible");
stars[4].emit("mouseenter");
check(stars.every(star => star.dataset.filled === "true"), "Five-star hover previews exactly five stars");
stars[2].emit("mouseenter");
check(stars.filter(star => star.dataset.filled === "true").length === 3, "Three-star hover fills stars one through three");
group.emit("mouseleave");
check(!group.dataset.preview && stars[2].children[0].checked, "Pointer leave preserves the native selected rating");
check(cancel.emit("click").prevented && panel.hidden, "Cancel collapses without submitting");
check(comment.value === "My retained comment" && requests === 0, "Cancel preserves comment and performs no write");
check(document.activeElement === trigger, "Collapse restores keyboard focus");
trigger.emit("click");

/**
 * Checks asynchronous validation, retries and success against a completely substituted transport.
 *
 * @returns {Promise<void>} Completes after the actual submit handlers finish.
 */
async function verifySubmission() {
    const pending = form.events.submit[0]({ preventDefault() {} });
    await form.events.submit[0]({ preventDefault() {} });
    check(requests === 1, "Double submission is suppressed");
    await pending;
    check(errors.textContent === "Choose a rating.", "Server validation text is readable");
    check(comment.value === "My retained comment" && stars[2].children[0].checked, "Validation retains rating and comment");
    check(!button.disabled && !panel.hidden, "Validation keeps the panel usable");
    check(submitted.credentials === "same-origin" && submitted.headers.Accept === "application/json", "Submission uses same-origin antiforgery form transport");
    check(submitted.body.form === form, "FormData captures the original form including its token");
    response = { ok: true, json: async () => ({ redirectUrl: "/listings/1#reviews-heading" }) };
    await form.events.submit[0]({ preventDefault() {} });
    check(window.destination === "/listings/1#reviews-heading", "Success reloads the anchored public review section");
    deletion.emit("submit");
    check(deleteButton.disabled && deletion.emit("submit").prevented, "Review deletion prevents duplicate submission");
    const ownedDeletion = new ImageTestNode("form");
    ownedDeletion.dataset.listingDelete = "";
    ownedDeletion.checkValidity = () => true;
    const ownedButton = new ImageTestNode("button");
    ownedButton.setAttribute("type", "submit");
    ownedDeletion.append(ownedButton);
    document.body.append(ownedDeletion);
    runImageSource("wwwroot/js/owner-listings.js");
    check(!ownedDeletion.emit("submit").prevented && ownedButton.disabled, "Confirmed listing deletion submits once");
    check(ownedDeletion.emit("submit").prevented, "Repeated listing deletion is blocked before transport");
    (typeof print === "function" ? print : console.log)(checks + " review form checks passed.");
}
verifySubmission().catch(error => { (typeof print === "function" ? print : console.error)(String(error)); throw error; });
