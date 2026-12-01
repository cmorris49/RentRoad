"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
let checks = 0;

/**
 * Checks resource delivery and text-only formatting in the production bridge.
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

check(
    window.RentRoadText("Gallery.Next") === "Next photo",
    "English comes from the generated resource fixture");
check(window.RentRoadText("Gallery.Position", 2, 4) === "2 / 4", "Both dynamic placeholders are formatted");
check(
    window.RentRoadText("Gallery.Show", 3, 8) === "Show photo 3 of 8",
    "Screen-reader messages retain their complete template");
check(window.RentRoadText("Missing.TestKey") === "Missing.TestKey", "Missing keys remain detectable");
check(window.RentRoadText("Gallery.Show", 1).includes("{1}"), "Missing arguments remain detectable");
check(
    window.RentRoadText("Gallery.PhotoAlt", "<script>$&</script>", 1) === "<script>$&</script>, photo 1",
    "Arguments remain literal plain text");
localizedFixture["Gallery.Next"] = "Next <photo> & more";
runImageSource("wwwroot/js/localized-ui.js");
runImageSource("wwwroot/js/listing-gallery.js");
const gallery = new ImageTestNode();

document.body.append(gallery);
window.RentRoadGallery.setPhotos(gallery, [{ url: "/safe/1" }, { url: "/safe/2" }], { compact: true });
const next = gallery.querySelector("[data-gallery-controls]").querySelectorAll("button")[1];

check(
    next.getAttribute("aria-label") === "Next <photo> & more",
    "Gallery receives translated labels through its existing DOM controls");
check(next.children.length === 0, "Translated metadata is not parsed as HTML");
next.emit("click");
check(
    gallery.querySelector("[data-gallery-status]").textContent === "2 / 2",
    "Localized controls retain navigation and announcements");
check(
    window.RentRoadText("Currency.CadAmount", 25.9) === "CA$25.90",
    "Client price formatting reuses the .NET N2 template and exact CAD presentation");
check(
    window.RentRoadText("UploadQueue.FileStatus", "1.5", "Ready") === "1.5 KiB · Ready",
    "Size and translated status retain resource placeholder ordering");
check(
    window.RentRoadText("ListingEditor.UploadSummaryUncertain", 2, 1).includes("2 photo(s) uploaded. 1 rejected."),
    "Partial upload feedback formats complete resource sentences");
check(
    window.RentRoadText(
        "UploadQueue.LocalPreview",
        "<img src=x onerror=bad()>$&") === "Local preview of <img src=x onerror=bad()>$&",
    "Dynamic filenames remain literal text");

/**
 * Supplies the missing-configuration state for the resource bridge test.
 *
 * @returns {null} The controlled fixture result.
 */
document.getElementById = () => null;
runImageSource("wwwroot/js/localized-ui.js");
check(
    window.RentRoadText("Gallery.Next") === "Gallery.Next",
    "Missing payload has an observable key fallback instead of independent English copies");
const languageSelect = new ImageTestNode("select");
let submissions = 0;

languageSelect.setAttribute("data-language-select", "");
languageSelect.form = { requestSubmit() { submissions++; } };
document.body.append(languageSelect);
runImageSource("wwwroot/js/localized-ui.js");
check(submissions === 0, "Loading the page does not change the language");
languageSelect.emit("change");
check(submissions === 1, "Changing the language immediately submits its existing protected form");
if (typeof print === "function") {
    print(`${checks} localization checks passed`);
} else {
    console.log(`${checks} localization checks passed`);
}
