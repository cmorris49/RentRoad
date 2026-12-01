"use strict";
let checks = 0;

/**
 * Verifies observable focus behavior without a browser or application data.
 *
 * @param {boolean} condition - The behavior expected from the real module.
 * @param {string} message - The failure explanation.
 * @returns {void} Does not return a value.
 */
function check(condition, message) {
    if (!condition) throw new Error(message);
    checks++;
}

const listeners = new Map();
let selected = null;
const window = {
    addEventListener: (name, handler) => listeners.set(name, handler)
};
const document = {
    querySelector: selector => {
        check(selector === "[data-rental-focus='true']", "Focus uses only the authorized server-selected rental");
        return selected;
    }
};
let focused = 0;
let scrolled = 0;
const collapsedGroup = { tagName: "DETAILS", open: false, parentElement: null };
const card = {
    parentElement: { tagName: "DIV", parentElement: collapsedGroup },
    focus: options => {
        check(options.preventScroll === true, "Focus does not cause an extra scroll");
        focused++;
    },
    scrollIntoView: options => {
        check(options.block === "start", "Authorized deep link locates the card");
        check(options.behavior === "instant", "Deep links do not animate across the rental list");
        scrolled++;
    }
};

if (typeof load === "function") {
    load("wwwroot/js/rental-transactions.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("wwwroot/js/rental-transactions.js", "utf8"));
}
check(focused === 0 && scrolled === 0, "Ordinary tab visits leave focus and scroll position unchanged");
check(listeners.has("pageshow"), "Reload and browser history restore authorized focus");
check(listeners.has("hashchange"), "Fragment navigation restores authorized focus");
selected = card;
listeners.get("pageshow")();
check(collapsedGroup.open, "An authorized rental's collapsed ancestor opens");
check(focused === 1 && scrolled === 1, "Restoring history focuses and scrolls once");
listeners.get("hashchange")();
check(focused === 2 && scrolled === 2, "Changing a deep-link fragment restores the exact card");
selected = null;
listeners.get("pageshow")();
check(focused === 2 && scrolled === 2, "Missing or unauthorized targets cause no client-side lookup or fallback");
print(checks + " rental transaction focus checks passed.");
