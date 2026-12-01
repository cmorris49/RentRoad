"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

document.documentElement = { lang: "en" };
runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
let checks = 0;

/**
 * Requires each estimate and form-control behavior to hold without network or provider access.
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
 * Creates an independent DOM contract matching the compiled Razor page.
 *
 * @param {string} price - Daily price expressed as an integer-cent string.
 * @param {string} firstValue - Initial start-date input value.
 * @param {string} lastValue - Initial end-date input value.
 * @param {boolean} invalidServer - Whether existing server validation errors are present.
 * @returns {object} The isolated nodes and state exposed by the fixture.
 */
function fixture(price = "1499", firstValue = "", lastValue = "", invalidServer = false) {
    document.body.replaceChildren();
    const page = new ImageTestNode();

    page.className = "rental-request-page";
    const form = new ImageTestNode("form");

    form.setAttribute("data-rental-request", "");
    form.dataset.dailyCents = price;
    form.dataset.minimumFirstDay = "2026-11-12";
    const first = new ImageTestNode("input");

    first.setAttribute("name", "FirstDay");
    first.value = firstValue;

    /**
     * Records the validation text on the isolated date input.
     *
     * @param {string} value - Validation text to retain on the input.
     * @returns {string} The controlled fixture result.
     */
    first.setCustomValidity = value => first.error = value;
    const last = new ImageTestNode("input");

    last.setAttribute("name", "LastDay");
    last.value = lastValue;

    /**
     * Records the validation text on the isolated date input.
     *
     * @param {string} value - Validation text to retain on the input.
     * @returns {string} The controlled fixture result.
     */
    last.setCustomValidity = value => last.error = value;
    const submit = new ImageTestNode("button");

    submit.setAttribute("data-request-submit", "");
    const errors = new ImageTestNode();

    errors.setAttribute("data-request-errors", "");
    errors.className = invalidServer ? "validation-summary-errors" : "validation-summary-valid";
    form.append(first, last, submit, errors);
    page.append(form);
    document.body.append(page);

    /**
     * Checks the date fixture’s required values and stored errors.
     *
     * @returns {boolean} The controlled fixture result.
     */
    form.reportValidity = () => !first.error && !last.error && !!first.value && !!last.value;
    const outputs = {};

    for (const kind of ["first", "last", "days", "total", "status"]) {
        const node = new ImageTestNode();

        node.setAttribute("data-estimate-" + kind, "");
        outputs[kind] = node;
        page.append(node);
    }

    runImageSource("wwwroot/js/rental-request.js");

    return {
        ...outputs,
        first,
        last,
        form,
        submit,
        errors
    };
}

/**
 * Changes actual inputs and dispatches the production listener.
 *
 * @param {object} fixture - Isolated form fixture whose dates should be changed.
 * @param {string} first - Start date in ISO calendar-date format.
 * @param {string} last - End date in ISO calendar-date format.
 * @returns {void} Does not return a value.
 */
function dates(fixture, first, last) {
    fixture.first.value = first;
    fixture.last.value = last;
    fixture.first.emit("input");
}

let f = fixture();

check(f.total.textContent === "—", "No dates have no invented estimate");
check(
    f.status.textContent === window.RentRoadText("RentalRequestUi.ChooseDates"),
    "Initial guidance uses server resources");
check(f.first.min === "2026-11-12" && f.last.min === "2026-11-12", "Both minimums use the server UTC cutoff");
dates(f, "2026-12-10", "2026-12-10");
check(f.days.textContent === "1 rental day", "Inclusive equal dates represent one day");
check(f.total.textContent === "CA$14.99", "One day retains exact cents");
check(f.last.min === "2026-12-10", "Last Day follows the selected First Day");
dates(f, "2026-12-31", "2027-01-01");
check(
    f.days.textContent === "2 rental days" && f.total.textContent === "CA$29.98",
    "Year boundary remains inclusive");
dates(f, "2028-02-28", "2028-03-01");
check(
    f.days.textContent === "3 rental days" && f.total.textContent === "CA$44.97",
    "Leap-day calendar arithmetic is inclusive");
dates(f, "2027-02-28", "2027-03-01");
check(f.days.textContent === "2 rental days", "Non-leap February has no extra day");
dates(f, "2026-12-12", "2026-12-10");
check(f.total.textContent === "—" && !!f.last.error, "Reversed dates have no price and block submission");
dates(f, "2026-11-11", "2026-11-12");
check(
    f.first.error === window.RentRoadText("RentalRequest.FutureStartRequired"),
    "UTC today is rejected regardless of local timezone");
check(f.form.emit("submit").prevented && !f.submit.disabled, "Invalid guidance leaves correction possible");
dates(f, "2027-02-29", "2027-03-01");
check(f.total.textContent === "—" && !!f.first.error, "Impossible dates cannot silently normalize into March");
dates(f, "9999-12-30", "9999-12-30");
check(f.total.textContent === "CA$14.99", "Maximum representable inclusive Last Day works");
dates(f, "9999-12-30", "9999-12-31");
check(f.total.textContent === "—" && !!f.last.error, "Unrepresentable exclusive end is rejected");
f = fixture("1", "2026-12-10", "2026-12-12");
check(f.total.textContent === "CA$0.03", "Fractional dollar calculations never use floating point");
f = fixture("9223372036854775807", "2026-12-10", "2026-12-10");
check(
    f.total.textContent === "CA$92,233,720,368,547,758.07",
    "Full long cents remain exact beyond JavaScript Number precision");
dates(f, "2026-12-10", "2026-12-11");
check(
    f.total.textContent === "—" && f.status.textContent === window.RentRoadText("RentalRequest.PriceOverflow"),
    "Long overflow suppresses the estimate");
f = fixture("0", "2026-12-10", "2026-12-10");
check(
    f.status.textContent === window.RentRoadText("RentalRequest.InvalidPrice"),
    "Invalid daily price is not silently displayed as free");
f = fixture("1499", "2026-12-10", "2026-12-12", true);
check(document.activeElement === f.errors, "Server validation receives accessible focus");
check(!f.form.emit("submit").prevented && f.submit.disabled, "Accepted submit disables repeated clicks");
check(
    f.submit.textContent === window.RentRoadText("RentalRequestUi.Submitting"),
    "Submitting feedback is localized");
check(f.form.emit("submit").prevented, "Repeated submit is suppressed without an automatic retry");
for (const restore of window.events.pageshow) {
    restore();
}
check(!f.submit.disabled && !f.form.hasAttribute("aria-busy"), "Back navigation restores an operable form");

/**
 * Supplies the rejected unobtrusive-validation result for this scenario.
 *
 * @returns {object} The controlled fixture result.
 */
window.jQuery = () => ({ valid: () => false });
check(
    f.form.emit("submit").prevented && !f.submit.disabled,
    "Existing unobtrusive validation can prevent submission");
window.jQuery = null;
document.documentElement.lang = "fr";
localizedFixture["Currency.CadAmount"] = "{0:N2} $ CA";
runImageSource("wwwroot/js/localized-ui.js");
f = fixture("1499", "2026-12-10", "2026-12-10");
check(f.total.textContent === "14,99 $ CA", "French estimates preserve exact CAD cents");
check(document.querySelector("[data-estimate-first]").textContent.includes("déc."), "French dates use the selected language");
document.documentElement.lang = "en";
localizedFixture["Currency.CadAmount"] = "CA${0:N2}";
localizedFixture["RentalRequestUi.EstimateAnnouncement"] = "<script>{0}</script> & {1}";
runImageSource("wwwroot/js/localized-ui.js");
f = fixture("1499", "2026-12-10", "2026-12-10");
check(
    f.status.textContent.includes("<script>") && f.status.children.length === 0,
    "Localized announcement is inserted as plain text");
if (typeof print === "function") {
    print(`${checks} rental request checks passed`);
} else {
    console.log(`${checks} rental request checks passed`);
}
