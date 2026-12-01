/**
 * Samples real browser geometry only inside the ignored Home preview fixture.
 *
 * @returns {void} Does not return a value.
 */
(function checkShowcaseGeometry() {
    "use strict";

    const root = document.querySelector("[data-hero-showcase]");
    const errors = new Set();
    let frames = 0;
    let moving = 0;
    let request;

    if (!root) return;

    document.title = "Showcase checks: waiting for visible tab";

    /**
     * Measures the actual transformed rectangles, including every intermediate animation frame.
     *
     * @returns {void} Does not return a value.
     */
    function sample() {
        if (!document.hidden) {
            const desktop = window.matchMedia("(min-width: 1200px)").matches;
            const visible = getComputedStyle(root).display !== "none";
            const stage = root.querySelector("[data-showcase-stage]");
            const hamburger = getComputedStyle(document.querySelector(".navbar-toggler")).display !== "none";

            frames++;

            if (desktop !== visible || visible === hamburger) {
                errors.add("navbar visibility mismatch");
            }

            if (document.documentElement.scrollWidth > document.documentElement.clientWidth + 1) {
                errors.add("horizontal page overflow");
            }

            if (visible && stage) {
                const bounds = stage.getBoundingClientRect();

                for (const card of root.querySelectorAll("[data-showcase-card]")) {
                    const style = getComputedStyle(card);

                    if (style.display === "none" || Number(style.opacity) < .01) continue;

                    const rect = card.getBoundingClientRect();

                    if (rect.top < bounds.top - 1 || rect.bottom > bounds.bottom + 1) {
                        errors.add("vertical card clipping");
                    }

                    if (card.getAnimations().length) {
                        moving++;
                    }

                    for (const content of card.querySelectorAll("h2, p")) {
                        if (content.getBoundingClientRect().bottom > rect.bottom + 1) {
                            errors.add("title or price outside card");
                        }
                    }
                }
            }

            if (frames % 30 === 0) {
                const controls = root.querySelector("[data-showcase-controls]");
                const controlsOpacity = controls ? getComputedStyle(controls).opacity : "none";

                document.title = `Showcase ${window.innerWidth}px: ${frames} frames, ${moving} moving, ${errors.size} errors, controls ${controlsOpacity}${errors.size ? ": " + [...errors].join(", ") : ""}`;
            }
        }

        request = window.requestAnimationFrame(sample);
    }

    window.addEventListener("pagehide", () => window.cancelAnimationFrame(request), { once: true });
    request = window.requestAnimationFrame(sample);
})();
