"use strict";
if (typeof load === "function") {
    load("Tests/Frontend/ImageTestDom.js");
} else {
    require("node:vm").runInThisContext(require("node:fs").readFileSync("Tests/Frontend/ImageTestDom.js", "utf8"));
}
let checks = 0;

/**
 * Checks a real preference or navigation handler without providers or network access.
 *
 * @param {boolean} value - Condition required for success.
 * @param {string} message - Failure description.
 */
function check(value, message) {
    if (!value) {
        throw new Error(message);
    }

    checks++;
}

/**
 * Executes the production head script with controlled browser storage and system preferences.
 *
 * @param {string|null} saved - Existing browser theme preference.
 * @param {boolean} dark - Whether the operating system currently prefers dark mode.
 * @param {boolean} blocked - Whether browser storage access throws.
 * @returns {object} The isolated preference controls, media query, and storage.
 */
function fixture(saved, dark = false, blocked = false) {
    document.body.replaceChildren();
    document.documentElement = new ImageTestNode("html");
    window.events = {};
    const media = { matches: dark, listeners: [] };
    media.addEventListener = (_name, callback) => media.listeners.push(callback);
    window.matchMedia = () => media;
    const values = new Map(saved === null ? [] : [["rentroad-theme", saved]]);
    window.localStorage = {
        getItem: key => {
            if (blocked) {
                throw new Error("Storage unavailable");
            }

            return values.get(key) ?? null;
        },
        setItem: (key, value) => {
            if (blocked) {
                throw new Error("Storage unavailable");
            }

            values.set(key, value);
        },
        removeItem: key => {
            if (blocked) {
                throw new Error("Storage unavailable");
            }

            values.delete(key);
        }
    };
    const choices = ["system", "light", "dark"].map(value => {
        const choice = new ImageTestNode("input");
        choice.value = value;
        choice.dataset.themeChoice = "";
        choice.dataset.themeConfirmation = value + " applied";
        document.body.append(choice);

        return choice;
    });
    const status = new ImageTestNode();
    status.dataset.themeStatus = "";
    document.body.append(status);
    let ready;
    document.addEventListener = (_name, callback) => { ready = callback; };
    runImageSource("wwwroot/js/site.js");
    const initial = document.documentElement.getAttribute("data-bs-theme");
    ready();

    return { media, values, choices, status, initial };
}

let f = fixture(null, true);
check(f.initial === "dark", "System dark applies before DOMContentLoaded without a navbar toggle");
check(f.choices[0].checked, "No saved preference selects System");
f.media.matches = false;
f.media.listeners[0]();
check(document.documentElement.getAttribute("data-bs-theme") === "light", "System changes apply automatically");
f.choices[2].checked = true;
f.choices[2].emit("change");
check(document.documentElement.getAttribute("data-bs-theme") === "dark", "Dark applies immediately");
check(f.values.get("rentroad-theme") === "dark", "Existing localStorage key retains explicit preferences");
check(f.status.textContent === "dark applied", "Selection confirmation uses the server-provided text");
f.media.matches = true;
f.media.listeners[0]();
check(f.choices[2].checked, "System notifications preserve an explicit selection");
f.choices[0].checked = true;
f.choices[0].emit("change");
check(!f.values.has("rentroad-theme") && f.choices[0].checked, "System removes the explicit stored override");
f.values.set("rentroad-theme", "light");
window.events.storage[0]({ key: "rentroad-theme" });
check(f.choices[1].checked, "Other-tab storage changes synchronize the controls");
f = fixture("light", true);
check(f.initial === "light" && f.choices[1].checked, "Saved light preference overrides dark system at first paint");
f = fixture("dark", false);
check(f.initial === "dark", "Existing saved dark preference survives the UI change");
f = fixture("invalid", true);
check(f.initial === "dark" && f.choices[0].checked, "Invalid saved values safely use System");
f = fixture(null, false, true);
f.choices[2].checked = true;
f.choices[2].emit("change");
check(document.documentElement.getAttribute("data-bs-theme") === "dark", "Blocked storage still permits page-local changes");

const menu = new ImageTestNode();
menu.setAttribute("id", "main-navigation");
const toggle = new ImageTestNode("button");
toggle.setAttribute("aria-controls", "main-navigation");
document.body.append(menu, toggle);
document.getElementById = id => document.querySelector('[id="' + id + '"]');
let hides = 0;
window.bootstrap = { Collapse: { getOrCreateInstance: () => ({ hide: () => {
    hides++;
    menu.classList.remove("show");
    toggle.setAttribute("aria-expanded", "false");
} }) } };
runImageSource("wwwroot/js/site-navigation.js");
menu.classList.add("show");
f.media.matches = false;
menu.emit("keydown", { key: "Escape" });
check(hides === 1 && document.activeElement === toggle, "Escape closes the single panel and restores focus");
const link = new ImageTestNode("a");
link.setAttribute("href", "/settings");
menu.append(link);
menu.classList.add("show");
menu.emit("click", { target: link });
check(hides === 2, "Touch or click navigation closes the mobile panel");
menu.classList.add("show");
f.media.matches = true;
f.media.listeners[f.media.listeners.length - 1]();
check(hides === 3, "Crossing the desktop breakpoint clears stale mobile expansion");
menu.classList.add("show");
menu.emit("click", { target: link });
check(hides === 3, "Desktop navigation does not invoke mobile closing behavior");

if (typeof print === "function") {
    print(checks + " UI preference and navigation checks passed.");
} else {
    console.log(checks + " UI preference and navigation checks passed.");
}
