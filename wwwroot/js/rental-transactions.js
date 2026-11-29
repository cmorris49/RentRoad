/**
 * Restores authorized rental focus after initial loading and browser history navigation.
 *
 * @returns {void} Does not return a value.
 */
(function initializeRentalTransactions() {
    "use strict";

    /**
     * Reveals and focuses only the rental already selected by an authorized server-side query.
     *
     * @returns {void} Does not return a value.
     */
    function focusRental() {
        const rental = document.querySelector("[data-rental-focus='true']");

        if (!rental) return;

        let ancestor = rental.parentElement;

        while (ancestor) {
            if (ancestor.tagName === "DETAILS") {
                ancestor.open = true;
            }

            ancestor = ancestor.parentElement;
        }

        rental.focus({ preventScroll: true });
        rental.scrollIntoView({ block: "start", behavior: "instant" });
    }

    window.addEventListener("pageshow", focusRental);
    window.addEventListener("hashchange", focusRental);
    focusRental();
})();
