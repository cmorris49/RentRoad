"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

let checks = 0;

/**
 * Verifies observable navigation, safety and focus behaviour.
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

runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
runImageSource("wwwroot/js/listing-gallery.js");
const gallery = new ImageTestNode();

document.body.append(gallery);
const photos = [
    {
        url: "/secure/3",
        altText: "Primary <photo>",
        isPrimary: true
    },
    { url: "/secure/1" },
    { url: "/secure/2" }
];

window.RentRoadGallery.setPhotos(gallery, photos, { title: "Camera" });
const slides = gallery.querySelectorAll("[data-gallery-slide]");
const thumbs = gallery.querySelectorAll("[data-gallery-index]");
const nav = gallery.querySelector("[data-gallery-controls]");

check(!slides[0].hidden && slides[1].hidden, "Only the supplied primary-first image is initially visible");
check(gallery.querySelector("img").alt === "Primary <photo>", "Metadata must stay literal text");
check(
    thumbs.length === 3 && thumbs[0].getAttribute("aria-pressed") === "true",
    "One thumbnail per image exposes selected state");
thumbs[2].emit("click");
check(!slides[2].hidden && slides[0].hidden, "Thumbnail selection changes main image");
check(gallery.querySelector("[data-gallery-status]").textContent === "3 / 3", "Status follows selection");
check(
    gallery.querySelector(".rr-gallery-thumbnails").lastScroll !== undefined,
    "Selected thumbnail scrolls horizontally into view");
nav.querySelectorAll("button")[1].emit("click");
check(!slides[0].hidden, "Next wraps to first photo");
nav.querySelectorAll("button")[0].emit("click");
check(!slides[2].hidden, "Previous wraps to last photo");
for (const key of ["Home", "ArrowRight", "End", "ArrowLeft"]) {
    const event = gallery.emit("keydown", { key, target: thumbs[0] });

    check(
        event.prevented
        && document.activeElement === thumbs[key === "Home" ? 0 : key === "ArrowRight" ? 1 : key === "End" ? 2 : 1],
        key + " supports keyboard selection");
}
check(
    !gallery.emit("keydown", { key: "ArrowRight", ctrlKey: true }).prevented,
    "Modified keys stay available to browsers and assistive technology");
check(!gallery.emit("keydown", { key: "Tab" }).prevented, "Ordinary page Tab navigation is not intercepted");
const opener = slides[1].querySelector("[data-gallery-open]");

opener.emit("click");
const modal = document.querySelector(".rr-lightbox");

check(
    modal.open && document.body.classList.contains("rr-lightbox-open"),
    "Opening a main image creates a larger modal and locks background scroll");
check(modal.querySelector("img").src === "/secure/1", "Modal uses the selected secure URL");
const controls = modal.querySelectorAll("button");

check(document.activeElement === controls[0], "Modal focuses the close control");
modal.emit("keydown", { key: "ArrowRight" });
check(
    modal.querySelector("img").src === "/secure/2" && !slides[2].hidden,
    "Modal arrows keep the underlying gallery synchronized");
controls[controls.length - 1].focus();
modal.emit("keydown", { key: "Tab" });
check(document.activeElement === controls[0], "Tab wraps within modal");
modal.emit("keydown", { key: "Tab", shiftKey: true });
check(document.activeElement === controls[controls.length - 1], "Shift Tab wraps within modal");
modal.emit("keydown", { key: "Escape" });
check(
    !modal.open && document.activeElement === slides[2].querySelector("[data-gallery-open]"),
    "Escape closes and restores visible gallery focus");
check(!document.body.classList.contains("rr-lightbox-open"), "Close restores background scrolling");
gallery.querySelector("[data-gallery-stage]").emit("touchstart", { touches: [{ clientX: 200, clientY: 40 }] });
gallery.querySelector("[data-gallery-stage]").emit(
    "touchend",
    { changedTouches: [{ clientX: 80, clientY: 45 }] });
check(!slides[0].hidden, "Horizontal swipes navigate and wrap");
check(
    gallery.querySelector("[data-gallery-stage]").emit("click").prevented,
    "A swipe must not also open the image or navigate a card");
const card = new ImageTestNode();

document.body.append(card);
window.RentRoadGallery.setPhotos(card, photos, { compact: true });
check(!card.querySelector(".rr-gallery-thumbnails"), "Browse cards avoid a thumbnail strip");
check(
    card.querySelector("[data-gallery-controls]").querySelectorAll("button").length === 2,
    "Cards expose previous and next controls");
card.querySelector("[data-gallery-controls]").querySelectorAll("button")[1].emit("click");
check(
    !card.querySelectorAll("[data-gallery-slide]")[1].hidden,
    "Card carousel changes photos without navigating a listing");
check(
    !card.querySelector("[data-gallery-open]").events.click,
    "Compact preview image does not open a separate modal");
window.RentRoadGallery.setPhotos(card, [photos[0]], { compact: true });
check(!card.querySelector("[data-gallery-controls]"), "Single-image cards have no unnecessary controls");
window.RentRoadGallery.setPhotos(card, [], { compact: true });
check(card.textContent.includes("No photos available"), "Empty image sets render a fallback");
slides[0].querySelector("img").emit("error");
check(
    slides[0].querySelector("img").hidden
    && slides[0].querySelector("[data-image-fallback]").getAttribute("aria-hidden") === null,
    "Failed images preserve the position and expose fallback text");
window.RentRoadGallery.setPhotos(gallery, [{ url: "blob:local" }], {});
check(!document.querySelector(".rr-lightbox"), "Rebuilding a private preview disposes old lightbox resources");
check(
    gallery.querySelector("img").src === "blob:local",
    "Unsaved local previews use the same gallery implementation");
if (typeof print === "function") {
    print(checks + " gallery checks passed.");
} else {
    console.log(checks + " gallery checks passed.");
}
