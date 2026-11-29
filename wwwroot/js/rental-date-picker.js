/**
 * Enhances rental date fields with a keyboard-accessible calendar using server-computed available periods.
 * @returns {void} Does not return a value.
 */
(function initializeRentalDates() {
    "use strict";

    const DAY_MS = 86400000;
    const text = window.RentRoadText;
    const states = new WeakMap();

    /**
     * Parses a real ISO calendar day independently of the browser's local timezone.
     * @param {string} value - The ISO calendar day.
     * @returns {number|null} The UTC day index or null.
     */
    function day(value) {
        if (!/^\d{4}-\d{2}-\d{2}$/.test(value) || value < "0001-01-02" || value > "9999-12-31") return null;

        const [year, month, date] = value.split("-").map(Number);
        const parsed = new Date(0);

        parsed.setUTCFullYear(year, month - 1, date);
        parsed.setUTCHours(0, 0, 0, 0);
        return parsed.getUTCFullYear() === year && parsed.getUTCMonth() === month - 1 && parsed.getUTCDate() === date
            ? Math.floor(parsed.getTime() / DAY_MS) : null;
    }

    /**
     * Formats a day index for the existing date input contract.
     * @param {number} value - The UTC day index.
     * @returns {string} The ISO calendar day.
     */
    function iso(value) {
        return new Date(value * DAY_MS).toISOString().slice(0, 10);
    }

    /**
     * Reads the bounded public periods without interpreting any rental or account identity.
     * @param {HTMLFormElement} form - The booking form.
     * @returns {Array<object>} Sorted half-open available periods.
     */
    function periods(form) {
        const source = form.querySelector("[data-rental-dates]");

        if (!source) return [];

        try {
            const minimum = day(form.dataset.minimumFirstDay);

            return JSON.parse(source.textContent).map(period => ({
                start: Math.max(day(period.first) ?? Infinity, minimum ?? Infinity),
                end: day(period.end)
            }))
                .filter(period => Number.isFinite(period.start) && Number.isFinite(period.end) && period.start < period.end)
                .sort((left, right) => left.start - right.start);
        } catch {
            return [];
        }
    }

    /**
     * Finds the one continuous period that contains a proposed First Day.
     * @param {Array<object>} available - The server-computed periods.
     * @param {number|null} value - The proposed day.
     * @returns {object|undefined} The containing period, if any.
     */
    function containing(available, value) {
        return value === null ? undefined : available.find(period => period.start <= value && value < period.end);
    }

    /**
     * Checks both inputs against the same continuous server-computed period without clearing submitted values.
     * @param {HTMLFormElement} form - The booking form.
     * @param {boolean} requireSelection - Whether submission requires both selected dates.
     * @returns {object} The validity and localized explanation.
     */
    function validate(form, requireSelection = false) {
        const state = states.get(form);

        if (!state) return { valid: true, message: "" };

        const firstDay = day(state.first.value);
        const lastDay = day(state.last.value);
        const period = containing(state.available, firstDay);

        if (requireSelection) {
            state.touched = true;
        }

        const firstError = !state.first.value && requireSelection ? text("RentalRequestUi.ChooseFirstDay")
            : state.first.value && !period ? text("RentalRequestUi.DayUnavailable") : "";
        const lastError = !state.last.value && requireSelection
            ? text("RentalRequestUi.ChooseLastDay")
            : state.last.value && (!period || lastDay === null || lastDay < firstDay || lastDay >= period.end)
                ? text(lastDay !== null && firstDay !== null && lastDay < firstDay
                    ? "Availability.LastDayBeforeFirst" : "RentalRequestUi.RangeUnavailable") : "";

        state.first.setCustomValidity(firstError);
        state.last.setCustomValidity(lastError);
        state.last.setAttribute("aria-disabled", String(!period));
        if (period) {
            state.last.min = state.first.value;
            state.last.max = iso(period.end - 1);
        }
        if (state.touched) {
            for (const [field, error, id] of [[state.first, firstError, "first-day-error"], [state.last, lastError, "last-day-error"]]) {
                const output = form.querySelector("#" + id);
                if (output) {
                    output.textContent = error;
                }

                field.setAttribute("aria-invalid", error ? "true" : "false");
            }
        }
        return {
            valid: !firstError && !lastError && firstDay !== null && lastDay !== null && state.available.length > 0,
            message: firstError || lastError || text(state.available.length
                ? "RentalRequestUi.ChooseDates" : "RentalRequestUi.NoFutureDates")
        };
    }

    /**
     * Builds the one reusable calendar dialog for a booking form.
     * @param {HTMLFormElement} form - The existing request form.
     * @returns {void} Does not return a value.
     */
    function connect(form) {
        const dialog = form.closest(".rental-request-page").querySelector("[data-rental-calendar]");
        if (!dialog || typeof dialog.showModal !== "function") return;
        const first = form.querySelector('[name="FirstDay"]');
        const last = form.querySelector('[name="LastDay"]');
        const available = periods(form);
        const state = { first, last, available, touched: false };
        states.set(form, state);
        form.dataset.noAvailableDates = String(available.length === 0);
        const grid = dialog.querySelector("[data-calendar-grid]");
        const month = dialog.querySelector("[data-calendar-month]");
        const year = dialog.querySelector("[data-calendar-year]");
        const previous = dialog.querySelector("[data-calendar-previous]");
        const next = dialog.querySelector("[data-calendar-next]");
        const language = document.documentElement.lang;
        const dateFormat = new Intl.DateTimeFormat(language, { dateStyle: "full", timeZone: "UTC" });
        let field = first;
        let opener = null;
        let ranges = available;
        let shown = null;

        /**
         * Finds an available day in the requested keyboard/navigation direction.
         * @param {number} wanted - The proposed day index.
         * @param {number} direction - Positive or negative search direction.
         * @returns {number|null} A permitted day or null at the boundary.
         */
        function nearest(wanted, direction) {
            for (const period of direction > 0 ? ranges : [...ranges].reverse()) {
                if (direction > 0 && wanted < period.end) return Math.max(wanted, period.start);
                if (direction < 0 && wanted >= period.start) return Math.min(wanted, period.end - 1);
            }
            return null;
        }

        /**
         * Renders one month with disabled unavailable dates and one keyboard entry point.
         * @param {number} target - The preferred day to focus.
         * @param {boolean} focus - Whether to move keyboard focus into the grid.
         * @returns {void} Does not return a value.
         */
        function render(target, focus = true) {
            const date = new Date(target * DAY_MS);
            shown = new Date(0);
            shown.setUTCFullYear(date.getUTCFullYear(), date.getUTCMonth(), 1);
            shown.setUTCHours(0, 0, 0, 0);
            year.value = String(shown.getUTCFullYear());
            month.value = String(shown.getUTCMonth());
            const monthStart = Math.floor(shown.getTime() / DAY_MS);
            const nextMonth = new Date(shown);
            nextMonth.setUTCMonth(nextMonth.getUTCMonth() + 1);
            const monthEnd = Math.floor(nextMonth.getTime() / DAY_MS);
            previous.disabled = nearest(monthStart - 1, -1) === null;
            next.disabled = nearest(monthEnd, 1) === null;
            grid.replaceChildren();
            const headings = document.createElement("div");
            headings.setAttribute("role", "row");
            for (let index = 0; index < 7; index++) {
                const label = document.createElement("span");
                label.setAttribute("role", "columnheader");
                label.textContent = new Intl.DateTimeFormat(language, { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, 0, 4 + index)));
                headings.append(label);
            }
            grid.append(headings);
            let selectedButton = null;
            for (let week = 0; week < 6; week++) {
                const row = document.createElement("div");
                row.setAttribute("role", "row");
                for (let column = 0; column < 7; column++) {
                    const value = monthStart - shown.getUTCDay() + week * 7 + column;
                    const cell = document.createElement("div");
                    cell.setAttribute("role", "gridcell");
                    if (value >= monthStart && value < monthEnd) {
                        const button = document.createElement("button");
                        button.type = "button";
                        button.className = "rental-calendar-day";
                        button.textContent = String(new Date(value * DAY_MS).getUTCDate());
                        button.dataset.calendarDay = String(value);
                        button.disabled = !containing(ranges, value);
                        button.tabIndex = -1;
                        button.setAttribute("aria-label", dateFormat.format(new Date(value * DAY_MS)));
                        cell.setAttribute("aria-selected", day(field.value) === value ? "true" : "false");
                        button.setAttribute("aria-pressed", day(field.value) === value ? "true" : "false");
                        if (!button.disabled && (value === target || !selectedButton)) {
                            selectedButton = button;
                        }
                        cell.append(button);
                    }
                    row.append(cell);
                }
                grid.append(row);
            }
            if (selectedButton) {
                selectedButton.tabIndex = 0;
                if (focus) {
                    selectedButton.focus();
                }
            }
            dialog.querySelector("[data-calendar-status]").textContent = new Intl.DateTimeFormat(language, { month: "long", year: "numeric", timeZone: "UTC" }).format(shown);
        }

        /**
         * Opens the calendar with a constrained Last Day range and preserves the triggering control.
         * @param {HTMLInputElement} input - The date field being chosen.
         * @param {HTMLElement} trigger - The control that opened the dialog.
         * @returns {void} Does not return a value.
         */
        function open(input, trigger) {
            const firstDay = day(first.value);
            const period = containing(available, firstDay);
            if (input === last && !period) return;
            field = input;
            opener = trigger;
            ranges = input === last ? [{ start: firstDay, end: period.end }] : available;
            if (!ranges.length) return;
            const target = containing(ranges, day(input.value)) ? day(input.value) : ranges[0].start;
            dialog.querySelector("[data-calendar-heading]").textContent = text(input === first ? "RentalRequestUi.ChooseFirstDay" : "RentalRequestUi.ChooseLastDay");
            year.min = String(new Date(ranges[0].start * DAY_MS).getUTCFullYear());
            year.max = String(new Date((ranges[ranges.length - 1].end - 1) * DAY_MS).getUTCFullYear());
            dialog.showModal();
            render(target);
        }

        for (let index = 0; index < 12; index++) {
            const option = document.createElement("option");
            option.value = String(index);
            option.textContent = new Intl.DateTimeFormat(language, { month: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, index, 1)));
            month.append(option);
        }
        for (const input of [first, last]) {
            input.readOnly = true;
            input.setAttribute("aria-haspopup", "dialog");
            input.setAttribute("aria-controls", "rental-calendar");
            input.addEventListener("click", () => open(input, input));
            input.addEventListener("keydown", event => {
                if (["Enter", " ", "ArrowDown"].includes(event.key)) {
                    event.preventDefault();
                    open(input, input);
                }
            });
            input.addEventListener("input", () => {
                state.touched = true;
                validate(form);
            });
        }
        grid.addEventListener("click", event => {
            const button = event.target.closest("[data-calendar-day]");
            if (!button || button.disabled) return;
            field.value = iso(Number(button.dataset.calendarDay));
            field.dispatchEvent(new Event("input", { bubbles: true }));
            dialog.close();
        });
        grid.addEventListener("keydown", event => {
            const button = event.target.closest("[data-calendar-day]");
            if (!button) return;
            const value = Number(button.dataset.calendarDay);
            const offsets = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7,
                Home: -new Date(value * DAY_MS).getUTCDay(), End: 6 - new Date(value * DAY_MS).getUTCDay() };
            if (Object.hasOwn(offsets, event.key)) {
                event.preventDefault();
                const target = nearest(value + offsets[event.key], offsets[event.key] < 0 ? -1 : 1);
                if (target !== null) {
                    render(target);
                }
            }
            if (event.key === "PageUp" || event.key === "PageDown") {
                event.preventDefault();
                (event.key === "PageUp" ? previous : next).click();
            }
        });
        previous.addEventListener("click", () => {
            const target = nearest(Math.floor(shown.getTime() / DAY_MS) - 1, -1);

            if (target !== null) {
                render(target);
            }
        });
        next.addEventListener("click", () => {
            const date = new Date(shown);

            date.setUTCMonth(date.getUTCMonth() + 1);
            const target = nearest(Math.floor(date.getTime() / DAY_MS), 1);

            if (target !== null) {
                render(target);
            }
        });
        for (const control of [month, year]) {
            control.addEventListener("change", () => {
                if (!/^\d{1,4}$/.test(year.value) || Number(year.value) < Number(year.min) || Number(year.value) > Number(year.max)) return;
                const date = new Date(0);
                date.setUTCFullYear(Number(year.value), Number(month.value), 1);
                date.setUTCHours(0, 0, 0, 0);
                render(Math.floor(date.getTime() / DAY_MS), false);
            });
        }
        dialog.querySelector("[data-calendar-close]").addEventListener("click", () => dialog.close());
        dialog.addEventListener("close", () => opener?.focus());
        validate(form);
    }

    window.RentRoadRentalDates = { day, periods, containing, validate };
    for (const form of document.querySelectorAll("[data-rental-request]")) {
        connect(form);
    }
})();
