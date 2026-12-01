"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

let checks = 0;

/**
 * Verifies public row navigation without any network or browser packages.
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
 * Supplies the rendered flex gap used by one-card navigation.
 *
 * @returns {object} The fixed layout values needed by the scroller.
 */
function getComputedStyle() {
    return { columnGap: "20px" };
}

let reduced = false;

/**
 * Supplies the controlled reduced-motion preference.
 *
 * @returns {object} The controlled fixture result.
 */
window.matchMedia = () => ({ matches: reduced });
let resize;

/**
 * Captures resize notifications without relying on viewport dimensions.
 */
class ResizeObserver {
    /**
     * Retains the production resize callback.
     *
     * @param {Function} callback - Callback retained for the simulated event.
     */
    constructor(callback) {
        resize = callback;
    }

    /**
     * Records the observed native row.
     *
     * @param {object} element - Isolated element supplied by the fixture.
     * @returns {void} Does not return a value.
     */
    observe(element) {
        this.element = element;
    }
}

const root = new ImageTestNode();

root.dataset.listingScroller = "";
const controls = new ImageTestNode();

controls.dataset.scrollerControls = "";
const previous = new ImageTestNode("button");

previous.dataset.scrollerPrevious = "";
const next = new ImageTestNode("button");

next.dataset.scrollerNext = "";
controls.append(previous, next);
const track = new ImageTestNode("ul");

track.dataset.scrollerTrack = "";
track.scrollWidth = 1000;
track.clientWidth = 300;
track.scrollLeft = 0;
const card = new ImageTestNode("li");

track.append(card);
Object.defineProperty(track, "firstElementChild", { get: () => track.children[0] });

/**
 * Records the requested horizontal position and dispatches the fixture scroll event.
 *
 * @param {object} value - Requested horizontal scroll options.
 * @returns {void} Does not return a value.
 */
track.scrollTo = value => {
    track.lastScroll = value;
    track.scrollLeft = value.left;
    track.emit("scroll");
};
root.append(controls, track);
document.body.append(root);
runImageSource("wwwroot/js/listing-scroller.js");
check(previous.disabled && !next.disabled && !controls.hidden, "Start boundary disables only Previous");
next.emit("click");
check(track.scrollLeft === 120 && track.lastScroll.behavior === "smooth", "Next scrolls one card and its gap");
check(!previous.disabled, "Previous enables after scrolling");
track.emit("keydown", { key: "End" });
check(track.scrollLeft === 700 && next.disabled, "End reaches the last boundary and disables Next");
track.emit("keydown", { key: "Home" });
check(track.scrollLeft === 0 && previous.disabled, "Home reaches the first boundary");
check(
    track.emit("keydown", { key: "ArrowRight" }).prevented && track.scrollLeft === 120,
    "Focused row consumes its own arrow keys");
track.emit("keydown", { key: "ArrowLeft" });
check(track.scrollLeft === 0, "Left returns by one card");
check(
    !track.emit("keydown", { key: "ArrowRight", target: card }).prevented && track.scrollLeft === 0,
    "Bubbled card keys do not move the row");
check(
    !track.emit("keydown", { key: "End", ctrlKey: true }).prevented,
    "Modified browser shortcuts remain native");
check(!track.emit("keydown", { key: "Tab" }).prevented, "Tab remains native keyboard navigation");
reduced = true;
next.emit("click");
check(track.lastScroll.behavior === "instant", "Reduced motion uses immediate scrolling");
track.scrollWidth = 200;
track.scrollLeft = 0;
resize();
check(
    controls.hidden && previous.disabled && next.disabled,
    "Controls hide when every card fits after resizing");
track.scrollWidth = 1000;
resize();
check(!controls.hidden && !next.disabled, "Resize restores useful controls");
const gallery = new ImageTestNode();

card.append(gallery);
runImageSource("Tests/Frontend/LocalizedResourceFixture.js");
runImageSource("wwwroot/js/listing-gallery.js");
window.RentRoadGallery.setPhotos(
    gallery,
    [{ url: "/listings/1/images/1" }, { url: "/listings/1/images/2" }],
    { title: "Item", compact: true });
const galleryNext = gallery.querySelector("[data-gallery-controls]").querySelectorAll("button")[1];

galleryNext.emit("click");
check(
    !gallery.querySelectorAll("[data-gallery-slide]")[1].hidden && track.scrollLeft === 0,
    "Card image Next changes only its photo");
next.emit("click");
check(
    !gallery.querySelectorAll("[data-gallery-slide]")[1].hidden && track.scrollLeft === 120,
    "Row Next preserves the selected photo");
gallery.emit("keydown", { key: "ArrowLeft" });
check(
    !gallery.querySelectorAll("[data-gallery-slide]")[0].hidden && track.scrollLeft === 120,
    "Gallery keyboard controls remain independent");
if (typeof print === "function") {
    print(`${checks} listing scroller checks passed`);
} else {
    console.log(`${checks} listing scroller checks passed`);
}
