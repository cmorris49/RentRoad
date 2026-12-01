"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}

let checks = 0;
let sequence = 0;
const intervals = new Map();
const timeouts = new Map();

/**
 * Requires a state or lifecycle invariant of the real showcase implementation.
 *
 * @param {boolean} condition - The expected assertion outcome.
 * @param {string} message - Diagnostic for a failing assertion.
 * @returns {void} Does not return a value.
 */
function check(condition, message) {
    if (!condition) {
        throw new Error(message);
    }

    checks++;
}

/**
 * Removes one exact callback from the fixture event source.
 *
 * @param {string} name - The registered native event name.
 * @param {Function} handler - The exact callback to remove.
 * @returns {void} Does not return a value.
 */
ImageTestNode.prototype.removeEventListener = function removeEventListener(name, handler) {
    this.events[name] = (this.events[name] || []).filter(value => value !== handler);
};

const removeAttribute = ImageTestNode.prototype.removeAttribute;

/**
 * Removes dataset-backed attributes as well as ordinary fixture attributes.
 *
 * @param {string} name - The attribute being removed.
 * @returns {void} Does not return a value.
 */
ImageTestNode.prototype.removeAttribute = function removeFixtureAttribute(name) {
    if (name.startsWith("data-")) {
        delete this.dataset[this.dataKey(name)];
    } else {
        removeAttribute.call(this, name);
    }
};

window.setInterval = (handler, duration) => {
    const id = ++sequence;

    intervals.set(id, { handler, duration });
    return id;
};
window.clearInterval = id => intervals.delete(id);
window.setTimeout = (handler, duration) => {
    const id = ++sequence;

    timeouts.set(id, { handler, duration });
    return id;
};
window.clearTimeout = id => timeouts.delete(id);
document.events = {};
document.addEventListener = ImageTestNode.prototype.addEventListener;
document.removeEventListener = ImageTestNode.prototype.removeEventListener;
document.emit = ImageTestNode.prototype.emit;
document.hidden = false;

const motion = new ImageTestNode();
const desktop = new ImageTestNode();

motion.matches = false;
desktop.matches = true;
window.matchMedia = query => query.includes("reduced-motion") ? motion : desktop;
runImageSource("wwwroot/js/hero-listing-showcase.js");

/**
 * Creates server-shaped cards with independently identifiable links and deferred image references.
 *
 * @param {number} count - Number of distinct listing cards to supply.
 * @returns {object} Root, control and cards for one isolated showcase.
 */
function fixture(count) {
    const root = new ImageTestNode("section");

    root.dataset.heroShowcase = "";
    root.matches = selector => selector === ":hover" ? false : ImageTestNode.prototype.matches.call(root, selector);
    root.style = { setProperty() {} };
    const cards = [];

    for (let index = 0; index < count; index++) {
        const card = new ImageTestNode("a");

        card.dataset.showcaseCard = "";
        card.setAttribute("href", `/listings/${index + 1}`);
        const image = new ImageTestNode("img");

        image.dataset.showcaseImage = "";
        image.dataset.showcaseSrc = `/listings/${index + 1}/images/1`;
        const fallback = new ImageTestNode("span");

        fallback.dataset.imageFallback = "";
        fallback.setAttribute("aria-hidden", "true");
        card.append(image, fallback);
        root.append(card);
        cards.push(card);
    }

    const controls = count >= 3 ? new ImageTestNode() : null;
    const toggle = controls ? new ImageTestNode("button") : null;
    const previous = controls ? new ImageTestNode("button") : null;
    const next = controls ? new ImageTestNode("button") : null;

    if (toggle) {
        controls.dataset.showcaseControls = "";
        previous.dataset.showcasePrevious = "";
        next.dataset.showcaseNext = "";
        const pauseIcon = new ImageTestNode("svg");
        const playIcon = new ImageTestNode("svg");

        pauseIcon.dataset.showcasePauseIcon = "";
        playIcon.dataset.showcasePlayIcon = "";
        toggle.append(pauseIcon, playIcon);
        toggle.dataset.showcaseToggle = "";
        toggle.dataset.pauseLabel = "Pause listing showcase";
        toggle.dataset.playLabel = "Play listing showcase";
        controls.append(previous, toggle, next);
        root.append(controls);
    }

    document.body.append(root);
    const instance = new window.RentRoadHeroShowcase.HeroListingShowcase(root);

    return { root, cards, controls, toggle, previous, next, instance };
}

/**
 * Completes outstanding CSS-transition cleanup callbacks once, without advancing rotation timers.
 *
 * @returns {void} Does not return a value.
 */
function settle() {
    const pending = [...timeouts.values()];

    timeouts.clear();

    for (const { handler } of pending) {
        handler();
    }
}

/**
 * Advances one scheduled five-second rotation of the isolated component.
 *
 * @returns {void} Does not return a value.
 */
function tick() {
    for (const { handler, duration } of [...intervals.values()]) {
        check(duration === 5000, "Rotation interval remains centrally configured at five seconds");
        handler();
    }
}

for (const count of [0, 1, 2, 3, 4, 10]) {
    const { root, cards, instance } = fixture(count);
    const identities = [...root.children];

    check(cards.filter(card => !card.hidden && !card.inert).length === Math.min(count, 3), "Small and full collections have only their real visible positions");
    check(intervals.size === (count >= 3 ? 1 : 0), "Only sufficiently large collections rotate");
    check(cards.filter(card => card.querySelector("img").dataset.showcaseLoaded).length <= 4, "Only visible and one upcoming first photo are prepared");

    if (count >= 3) {
        for (let turn = 0; turn < count * 2; turn++) {
            const centre = instance.centre;
            const right = instance.index(-1);
            const left = instance.index(1);

            tick();
            check(cards[centre].dataset.position === "right", "The same centre listing physically moves right");
            check(cards[left].dataset.position === "centre", "The same left listing physically moves to centre");
            check(count === 3 ? cards[right].hasAttribute("data-recycling") : cards[right].dataset.position === "outgoing", "The former right listing exits rightward");
            settle();
            check(cards.filter(card => !card.hidden && !card.inert).length === 3, "Every settled cycle has exactly three interactive cards");
            check(intervals.size === 1, "Transition completion never creates another timer");
        }

        check(instance.centre === 0, "Full cycles wrap seamlessly to their original selection");
        check(root.children.every((child, index) => child === identities[index]), "Repeated cycles never clone or rebuild card DOM");
    }

    instance.dispose();
    check(intervals.size === 0 && timeouts.size === 0, "Teardown releases all timers");
    root.remove();
}

const { root, cards, toggle, instance } = fixture(5);

root.emit("mouseenter");
check(intervals.size === 0, "Hover pauses rotation");
root.emit("mouseleave");
check(intervals.size === 1, "Leaving hover resumes");
root.emit("focusin", { target: cards[1] });
check(intervals.size === 0 && !cards[1].hidden, "Keyboard focus pauses without hiding the focused link");
root.emit("focusout", { relatedTarget: toggle });
check(intervals.size === 0, "Focus moving inside showcase remains paused");
root.emit("focusout", { relatedTarget: null });
check(intervals.size === 1, "Focus leaving resumes");
toggle.emit("click");
check(intervals.size === 0 && toggle.getAttribute("aria-label") === "Play listing showcase", "Manual pause changes the localized action");
check(toggle.getAttribute("aria-pressed") === "true", "Manual pause exposes its pressed state");
root.emit("mouseenter");
root.emit("mouseleave");
document.hidden = true;
document.emit("visibilitychange");
document.hidden = false;
document.emit("visibilitychange");
check(intervals.size === 0, "Interaction and visibility never undo a manual pause");
toggle.emit("click");
check(intervals.size === 1, "Manual play resumes when no other pause applies");
document.hidden = true;
document.emit("visibilitychange");
check(intervals.size === 0, "Hidden tabs stop the timer");
document.hidden = false;
document.emit("visibilitychange");
check(intervals.size === 1, "Visible tabs resume a non-manually-paused showcase");
motion.matches = true;
motion.emit("change");
check(intervals.size === 0 && toggle.hidden, "Reduced motion disables autoplay and its control");
check(cards.filter(card => !card.hidden).length === 3, "Reduced motion retains a stable three-card arrangement");
motion.matches = false;
motion.emit("change");
desktop.matches = false;
desktop.emit("change");
check(intervals.size === 0 && cards.filter(card => !card.hidden).length === 0, "Hamburger navigation widths expose no showcase cards");
desktop.matches = true;
desktop.emit("change");
check(intervals.size === 1, "Returning to a larger viewport resumes once");
const image = cards[instance.centre].querySelector("img");

image.emit("error");
check(image.hidden && cards[instance.centre].querySelector("[data-image-fallback]").getAttribute("aria-hidden") === null, "Failed images expose the localized existing fallback");
toggle.emit("click");
instance.dispose();
const restored = new window.RentRoadHeroShowcase.HeroListingShowcase(root);

check(restored.paused && intervals.size === 0, "Manual pause survives a back-forward-cache lifecycle");
check((root.events.mouseenter || []).length === 1, "Restoring a component does not duplicate listeners");
restored.dispose();
root.remove();

const detached = fixture(4);

detached.root.remove();
tick();
check(detached.instance.disposed && intervals.size === 0, "Detached components stop their timer and release listeners");

const interrupted = fixture(4);
const outgoing = interrupted.cards[interrupted.instance.index(-1)];

tick();
interrupted.root.emit("mouseenter");
interrupted.root.emit("mouseleave");
check(outgoing.dataset.position === "outgoing", "Interaction during movement does not reset an outgoing card to the incoming position");
check(intervals.size === 1, "Resuming during movement creates only one interval");
settle();
check(interrupted.cards.filter(card => !card.hidden && !card.inert).length === 3, "Interrupted transitions settle to exactly three visible positions");
interrupted.instance.dispose();
interrupted.root.remove();

const lifecycle = fixture(4);

lifecycle.instance.dispose();

for (const handler of window.events.pageshow) {
    handler();
}

check(intervals.size === 1, "Page restoration connects one rotation timer");

for (const handler of window.events.pageshow) {
    handler();
}

check(intervals.size === 1, "Duplicate pageshow events do not duplicate timers");
lifecycle.toggle.emit("click");

for (const handler of window.events.pagehide) {
    handler();
}

check(intervals.size === 0 && timeouts.size === 0, "Pagehide releases global component resources");

for (const handler of window.events.pageshow) {
    handler();
}

check(intervals.size === 0 && lifecycle.toggle.getAttribute("aria-pressed") === "true", "Back-forward restoration retains manual Pause");

for (const handler of window.events.pagehide) {
    handler();
}

lifecycle.root.remove();

for (const count of [3, 4, 10]) {
    const manual = fixture(count);
    const identities = [...manual.root.children];
    const initial = manual.instance.centre;

    manual.toggle.emit("click");
    check(manual.toggle.getAttribute("title") === "Play listing showcase", "Pause exposes a localized Play tooltip");
    check(manual.toggle.querySelector("[data-showcase-pause-icon]").hidden, "Manual Pause hides the Pause icon");
    check(!manual.toggle.querySelector("[data-showcase-play-icon]").hidden, "Manual Pause reveals the Play icon");

    for (let turn = 0; turn < count; turn++) {
        const centre = manual.instance.centre;
        const featured = manual.instance.index(-1);
        const outgoing = manual.instance.index(1);

        manual.previous.emit("click");
        check(manual.instance.centre === featured, "Previous selects the preceding listing including wraparound");
        check(manual.cards[centre].dataset.position === "left", "Previous moves the same centre card leftward");
        check(manual.cards[featured].dataset.position === "centre", "Previous moves the existing right card to centre");
        check(count === 3
            ? manual.cards[outgoing].dataset.recycling === "backward"
            : manual.cards[outgoing].dataset.position === "outgoing-left", "Previous exits on the left and recycles in the reverse direction");
        check(manual.previous.getAttribute("aria-disabled") === "true", "Busy controls expose their state without losing keyboard focus");
        manual.next.emit("click");
        manual.previous.emit("click");
        check(manual.instance.centre === featured && timeouts.size === 1, "Rapid clicks cannot overlap animation operations");
        settle();
        check(manual.previous.getAttribute("aria-disabled") === "false", "Controls become available when movement completes");
        check(intervals.size === 0 && manual.instance.paused, "Manual navigation never re-enables a manually paused showcase");
    }

    check(manual.instance.centre === initial, "Repeated Previous navigation wraps to the original listing");
    manual.next.emit("click");
    settle();
    check(manual.instance.centre === (initial + 1) % count, "Next uses the original forward order");
    check(manual.root.children.every((child, index) => child === identities[index]), "Manual navigation preserves card and control elements");

    motion.matches = true;
    motion.emit("change");
    const before = manual.instance.centre;

    manual.previous.emit("click");
    check(manual.instance.centre === before - 1, "Reduced-motion Previous changes the featured listing");
    check(timeouts.size === 0 && intervals.size === 0, "Reduced-motion manual navigation schedules no movement or autoplay");
    check(!manual.controls.hidden && manual.toggle.hidden, "Reduced motion retains Previous/Next while hiding unavailable autoplay");
    manual.next.emit("click");
    check(manual.instance.centre === before, "Reduced-motion Next reverses the immediate manual step");
    motion.matches = false;
    motion.emit("change");
    check(manual.instance.paused && intervals.size === 0, "Leaving reduced motion preserves explicit Pause");
    manual.instance.dispose();
    manual.root.remove();
}

const reset = fixture(4);

reset.next.emit("click");
check(intervals.size === 0, "A manual click clears the current automatic countdown");
settle();
check(intervals.size === 1 && [...intervals.values()][0].duration === 5000, "Autoplay receives a full new five-second interval after manual movement");
reset.next.emit("click");
desktop.matches = false;
desktop.emit("change");
check(intervals.size === 0 && timeouts.size === 0, "Crossing the navbar breakpoint cancels both timers");
check(reset.controls.hidden && reset.cards.every(card => card.hidden && card.inert), "Hamburger widths hide every card and control");
const hiddenCentre = reset.instance.centre;

reset.previous.emit("click");
check(reset.instance.centre === hiddenCentre, "Hidden showcases reject manual navigation");
desktop.matches = true;
desktop.emit("change");
check(intervals.size === 1 && reset.cards.filter(card => !card.hidden && !card.inert).length === 3, "Full desktop navigation restores one timer and three cards");
reset.instance.dispose();
reset.root.remove();
desktop.matches = false;
const compact = fixture(4);

check(compact.cards.every(card => !card.querySelector("img").dataset.showcaseLoaded), "A showcase initialized at hamburger widths loads no additional photos");
check(intervals.size === 0 && compact.controls.hidden, "A compact initial page starts no rotation or controls");
compact.instance.dispose();
compact.root.remove();
desktop.matches = true;

if (typeof print === "function") {
    print(`${checks} hero showcase checks passed.`);
} else {
    console.log(`${checks} hero showcase checks passed.`);
}
