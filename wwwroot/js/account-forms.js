/**
 * Prevents duplicate valid account submissions without blocking correction of client-side validation errors.
 * @returns {void} Does not return a value.
 */
(function initializeAccountForms() {
    "use strict";
    for (const form of document.querySelectorAll("[data-account-form]")) {
        form.addEventListener("submit", event => {
            if (form.dataset.submitting === "true") {
                event.preventDefault();
                return;
            }
            if (!form.checkValidity() || window.jQuery && !window.jQuery(form).valid()) return;
            form.dataset.submitting = "true";
            form.setAttribute("aria-busy", "true");
            form.querySelector('button[type="submit"]').disabled = true;
        });
        window.addEventListener("pageshow", () => {
            delete form.dataset.submitting;
            form.removeAttribute("aria-busy");
            form.querySelector('button[type="submit"]').disabled = false;
        });
    }
})();
