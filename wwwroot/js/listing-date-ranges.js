/**
 * Keeps inclusive owner date ranges in the listing form until an explicit save or review persists them.
 * @returns {void} Does not return a value.
 */
(function initializeListingDateRanges() {
    "use strict";
    const text = window.RentRoadText;

    /**
     * Connects the existing main date fields to one selected range and stable local range identities.
     * @param {HTMLElement} root - The authorized editor root.
     * @param {object} options - The callback used to invalidate a publication receipt.
     * @returns {object} The local collection, validation and acknowledgement operations.
     */
    function connect(root, options) {
        const first = root.querySelector("[data-range-first]");
        const last = root.querySelector("[data-range-last]");
        const list = root.querySelector('[data-editor-periods="windows"]');
        let serial = 0;
        let items = [];
        let active = null;
        let version = 0;
        let baseline = "";

        /**
         * Allocates an empty local position without creating a database window.
         * @returns {object} An unpersisted date range.
         */
        function blank() {
            return {key:++serial, id:null, first:"", last:""};
        }

        /**
         * Checks exact real calendar dates within the existing inclusive input limits.
         * @param {string} value - An ISO calendar day.
         * @returns {boolean} Whether the value is a representable permitted input day.
         */
        function validDay(value) {
            const date = new Date(value + "T00:00:00Z");
            return /^\d{4}-\d{2}-\d{2}$/.test(value) && value > "0001-01-01" && value < "9999-12-31"
                && Number.isFinite(date.getTime()) && date.toISOString().slice(0, 10) === value;
        }

        /**
         * Captures the active input values without clearing incomplete edits.
         * @returns {void} Does not return a value.
         */
        function read() {
            const item = items.find(item => item.key === active);
            if (!item) return;
            if (item.first !== first.value || item.last !== last.value) {
                item.first = first.value;
                item.last = last.value;
                version++;
            }
        }

        /**
         * Formats a local inclusive range with the existing language and UTC calendar semantics.
         * @param {object} item - The selected local dates.
         * @returns {string} A readable date range or incomplete-state label.
         */
        function label(item) {
            if (!validDay(item.first) || !validDay(item.last) || item.last < item.first) {
                return text("ListingEditor.RangeWaiting");
            }
            const format = new Intl.DateTimeFormat(document.documentElement.lang, {dateStyle:"medium", timeZone:"UTC"});
            return item.first === item.last ? format.format(new Date(item.first + "T00:00:00Z"))
                : format.format(new Date(item.first + "T00:00:00Z")) + " – " + format.format(new Date(item.last + "T00:00:00Z"));
        }

        /**
         * Rebuilds only local range cards, leaving the main fields and their keyboard focus intact.
         * @returns {void} Does not return a value.
         */
        function render() {
            list.replaceChildren();
            list.hidden = items.length < 2;
            if (list.hidden) return;
            items.forEach((item, index) => {
                const card = document.createElement("details");
                card.className = "editor-period";
                card.dataset.rangeKey = String(item.key);
                card.open = item.key === active;
                card.setAttribute("aria-current", String(item.key === active));
                const summary = document.createElement("summary");
                summary.textContent = text("ListingEditor.RangeNumber", index + 1) + ": " + label(item);
                const actions = document.createElement("div");
                actions.className = "editor-range-actions";
                for (const [action, resource] of [["edit","Availability.EditDates"],["remove","Availability.RemovePeriod"]]) {
                    const button = document.createElement("button");
                    button.type = "button";
                    button.className = "btn btn-sm btn-outline-primary";
                    button.dataset.rangeAction = action;
                    button.dataset.rangeTarget = String(item.key);
                    button.textContent = text(resource);
                    actions.append(button);
                }
                card.append(summary, actions);
                list.append(card);
            });
        }

        /**
         * Loads one selected range into the shared main fields.
         * @param {number} key - The local range identity.
         * @param {boolean} capture - Whether to retain the previously selected main-field values.
         * @returns {void} Does not return a value.
         */
        function select(key, capture = true) {
            if (capture) read();
            active = key;
            const item = items.find(item => item.key === active);
            first.value = item.first;
            last.value = item.last;
            first.setCustomValidity("");
            last.setCustomValidity("");
            root.querySelector("[data-range-first-error]").textContent = "";
            root.querySelector("[data-range-last-error]").textContent = "";
            render();
        }

        /**
         * Rejects every incomplete, reversed, duplicate or overlapping local range before saving.
         * @param {boolean} focus - Whether to select the offending range and focus its field.
         * @returns {boolean} Whether the entire collection can be submitted.
         */
        function validate(focus = false) {
            read();
            let invalid = items.find(item => !validDay(item.first) || !validDay(item.last) || item.last < item.first);
            let message = invalid ? text("ListingEditor.RangeInvalid") : "";
            const sorted = [...items].sort((a,b) => a.first.localeCompare(b.first));
            if (!invalid) {
                for (let index = 1; index < sorted.length; index++) {
                    if (sorted[index].first <= sorted[index - 1].last) {
                        invalid = sorted[index];
                        message = text("ListingEditor.RangesOverlap");
                        break;
                    }
                }
            }
            if (invalid && focus) select(invalid.key);
            const firstError = invalid?.key === active && !validDay(invalid.first) ? message : "";
            const lastError = invalid?.key === active && !firstError ? message : "";
            first.setCustomValidity(firstError);
            last.setCustomValidity(lastError);
            first.setAttribute("aria-invalid", String(!!firstError));
            last.setAttribute("aria-invalid", String(!!lastError));
            root.querySelector("[data-range-first-error]").textContent = firstError;
            root.querySelector("[data-range-last-error]").textContent = lastError;
            if (invalid && focus) (firstError ? first : last).focus();
            return !invalid;
        }

        for (const input of [first,last]) {
            input.addEventListener("input", () => {
                read();
                render();
                validate();
                options.changed();
            });
        }
        root.querySelector("[data-range-add]").addEventListener("click", () => {
            if (!validate(true)) return;
            const next = blank();
            items.push(next);
            version++;
            select(next.key);
            first.focus();
            options.changed();
        });
        list.addEventListener("click", event => {
            const button = event.target.closest("[data-range-action]");
            if (!button) return;
            const key = Number(button.dataset.rangeTarget);
            let next = key;
            const removing = button.dataset.rangeAction === "remove";
            if (removing) {
                read();
                items = items.filter(item => item.key !== key);
                if (!items.length) items.push(blank());
                next = active === key ? items[0].key : active;
                version++;
                options.changed();
            }
            select(next, !removing);
            first.focus();
        });

        return {
            validate,
            /**
             * Hydrates the collection once from authorized saved windows.
             * @param {object[]} windows - Persisted owner windows.
             * @returns {void} Does not return a value.
             */
            hydrate(windows) {
                items = windows.length ? windows.map(window => ({key:++serial,id:window.id,first:window.startDate,last:window.lastDay})) : [blank()];
                active = items[0].key;
                select(active, false);
                baseline = JSON.stringify(items);
            },
            /**
             * Captures a stable version for a single authenticated save or review.
             * @returns {object} The version and independently copied local range values.
             */
            snapshot() {
                read();
                return {version,ranges:items.map(item => ({...item}))};
            },
            /**
             * Records saved identities while preserving newer input typed during a request.
             * @param {object[]} windows - The actual persisted owner windows.
             * @param {object} captured - The submitted local snapshot.
             * @returns {void} Does not return a value.
             */
            accept(windows,captured) {
                const confirmed = captured.ranges.map(item => ({...item,id:windows.find(window => item.id
                    ? window.id === item.id : window.startDate === item.first && window.lastDay === item.last)?.id ?? item.id}));
                for (const item of items) {
                    item.id = confirmed.find(saved => saved.key === item.key)?.id ?? item.id;
                }
                baseline = JSON.stringify(confirmed);
                render();
            },
            /**
             * Reports local date edits independently of scalar fields or photo transfers.
             * @returns {boolean} Whether ranges differ from their acknowledged saved values.
             */
            isDirty() {
                read();
                return JSON.stringify(items) !== baseline;
            }
        };
    }
    window.RentRoadListingDates = {connect};
})();
