/**
 * Connects the unified owner editor without replacing entered fields or trusting submitted ownership.
 *
 * @returns {void} Does not return a value.
 */
(function initializeListingEditors() {
    "use strict";
    const text = window.RentRoadText;

    /**
     * Manages one editor's owner-bound receipt, inline operations, and private previews.
     *
     * @param {HTMLElement} root - Rendered root used by this component.
     * @returns {Promise<void>} Resolves when this operation completes.
     */
    async function connectEditor(root) {
        const fields = root.querySelector("[data-editor-fields]");
        const dialog = root.querySelector("[data-editor-dialog]");
        const notice = root.querySelector("[data-editor-notice]");
        const errors = root.querySelector("[data-editor-errors]");
        const upload = root.querySelector("[data-editor-upload]");
        const fileInput = upload?.querySelector('[name="File"]');
        let state = null;
        let busy = false;
        let ready = false;
        let uploadQueue = null;
        let dateRanges = null;
        let reviewedDates = null;
        let photoOrder = [];
        let orderDirty = false;
        let photoAutoPaused = false;
        let photoScheduled = false;
        const removeAfterUpload = new Set();
        const removingImages = new Map();
        let selectingSlot = false;
        const maximumPhotos = Number(root.dataset.maxPhotos) || 8;
        let nonce = null;
        let wroteDetails = false;
        let focusAfterAction = null;
        let savedSignature = signature();
        const storageKey = "rentroad-new-editor";
        const pendingCreationKey = "rentroad-new-editor-write";

        /**
         * Reads editable scalar values without including tokens, IDs, or relationships.
         *
         * @returns {Object<string, string>} The current values of the explicitly editable listing fields.
         */
        function currentFields() {
            const values = {};

            for (const name of [
                "Title",
                "Description",
                "Category",
                "Condition",
                "DailyPriceCad",
                "PickupArea",
                "Latitude",
                "Longitude"
            ]) {
                values[name[0].toLowerCase() + name.slice(1)] = fields.elements.namedItem(name)?.value ?? "";
            }

            return values;
        }

        /**
         * Identifies the exact field version saved by a completed request.
         *
         * @returns {string} A JSON representation of the current editable fields.
         */
        function signature() {
            return JSON.stringify(currentFields());
        }

        /**
         * Gets the existing Razor-generated anti-forgery token for same-origin requests.
         *
         * @returns {string} The anti-forgery token from the rendered form.
         */
        function token() {
            return fields.querySelector('[name="__RequestVerificationToken"]').value;
        }

        /**
         * Records unresolved first writes and sends each request once without automatically retrying mutations.
         *
         * @param {string} url - Endpoint or address to use.
         * @param {FormData|undefined} data - Authenticated form data to submit, or undefined for a GET
         *   request.
         * @returns {Promise<object>} The parsed, validated response envelope from the existing endpoint.
         */
        async function request(url, data) {
            if (data && state && !state.listingId) {
                try {
                    sessionStorage.setItem(pendingCreationKey, state.token);
                } catch { }
            }

            const response = await fetch(
                url,
                {
                    method: data ? "POST" : "GET",
                    body: data,
                    credentials: "same-origin",
                    headers: { Accept: "application/json" }
                });
            const json = response.headers.get("content-type")?.includes("json") ? await response.json() : null;

            if (response.redirected || !response.ok || !json) {
                const failure = new Error(response.redirected
                    ? text("ListingEditor.SignInAgainBeforeSavingYourEnteredDetailsAre")
                    : text("ListingEditor.TheOperationCouldNotBeConfirmedReviewTheSaved"));

                failure.feedback = json;
                failure.status = response.status;
                throw failure;
            }

            return json;
        }

        /**
         * Enables only valid lifecycle controls and prevents simultaneous mutations.
         *
         * @returns {void} Does not return a value.
         */
        function updateControls() {
            for (const button of root.querySelectorAll("[data-editor-write]")) {
                button.disabled = !ready || busy;
            }

            root.querySelector("[data-editor-confirm]").disabled = busy || !nonce;
            root.setAttribute("aria-busy", String(busy));
        }

        /**
         * Clears only feedback created by this script, retaining all entered values.
         *
         * @returns {void} Does not return a value.
         */
        function clearFeedback() {
            root.querySelector("[data-editor-server-feedback]").hidden = true;
            errors.hidden = true;
            errors.querySelector("ul").replaceChildren();

            for (const node of root.querySelectorAll("[data-editor-field-error]")) {
                node.remove();
            }

            for (const node of root.querySelectorAll('[aria-invalid="true"]')) {
                node.removeAttribute("aria-invalid");
            }

            notice.hidden = true;
        }

        /**
         * Shows safe text feedback and associates service errors with their submitted form.
         *
         * @param {object} error - Failure whose safe feedback should be displayed.
         * @param {HTMLFormElement|undefined} form - Form whose fields should receive server validation
         *   feedback, when available.
         * @returns {void} Does not return a value.
         */
        function showFailure(error, form) {
            const feedback = error.feedback;
            const messages = feedback?.errors?.length ? feedback.errors : [{ field: "", message: error.message }];

            if (["CleanupPending", "ReconciliationRequired"].includes(feedback?.status)) {
                messages.push({
                    field: "",
                    message: feedback.metadataRemoved === true
                        ? text("ListingEditor.ThePhotoMetadataWasRemovedButStorageCleanupIs")
                        : text("ListingEditor.ThisActionDidNotFullyCompleteReviewCleanupOr")
                });
            }

            errors.className = "alert " + (["CleanupPending", "ReconciliationRequired", "Conflict"].includes(feedback?.status)
                ? "alert-warning"
                : "alert-danger");
            const list = errors.querySelector("ul");

            list.replaceChildren();

            for (const item of messages) {
                const entry = document.createElement("li");

                entry.textContent = item.message;
                list.append(entry);
                const field = item.field === "DailyPriceCents" ? "DailyPriceCad" : item.field;
                const input = form?.elements.namedItem(field) || fields.elements.namedItem(field);

                if (input?.insertAdjacentElement) {
                    input.setAttribute("aria-invalid", "true");
                    const span = document.createElement("span");

                    span.className = "field-validation-error";
                    span.dataset.editorFieldError = "";
                    span.textContent = item.message;
                    (input.closest(".input-group") || input).insertAdjacentElement("afterend", span);
                }
            }

            errors.hidden = false;

            if (dialog.open) {
                const reviewErrors = root.querySelector("[data-review-errors]");

                reviewErrors.querySelector("ul").replaceChildren(list.cloneNode(true));
                reviewErrors.hidden = false;
            }

            errors.scrollIntoView({ block: "nearest" });
        }

        /**
         * Announces the actual save state and optionally links to a confirmed public listing.
         *
         * @param {string} message - Text describing the result.
         * @param {boolean} published - Whether the confirmed result is published.
         * @param {boolean} partial - Whether the result requires further attention.
         * @returns {void} Does not return a value.
         */
        function announce(message, published = false, partial = false) {
            notice.className = "alert " + (partial ? "alert-info" : "alert-success");

            if (signature() !== savedSignature) {
                message = text("ListingEditor.NewerEdits", message);
            }

            notice.replaceChildren(document.createTextNode(message));

            if (published) {
                const link = document.createElement("a");

                link.href = "/listings/" + state.listingId;
                link.textContent = text("ListingEditor.PublicLink");
                notice.append(link);
            }

            notice.hidden = false;
        }

        /**
         * Tracks a confirmed ID on the same page so reloads cannot intentionally allocate another draft.
         *
         * @param {object} next - Confirmed listing state returned by the server.
         * @returns {void} Does not return a value.
         */
        function remember(next) {
            state = next;

            if (state.listingId) {
                root.dataset.listingId = String(state.listingId);
                fields.action = "/my/listings/" + state.listingId + "/edit";
                history.replaceState(null, "", fields.action + location.hash);

                try {
                    sessionStorage.removeItem(storageKey);
                    sessionStorage.removeItem(pendingCreationKey);
                } catch { }
            }

            root.querySelector("[data-editor-save-state]").textContent = state.status === "Published"
                ? text("ListingEditor.PublishedHelp")
                : state.status === "Archived"
                    ? text("ListingEditor.ArchivedHelp")
                    : text("ListingEditor.YourDraftIsPrivateUntilYouReviewAndConfirm");
            const badge = root.querySelector("[data-editor-status]");

            badge.textContent = text("ListingStatus." + state.status);
            badge.className = "owner-status owner-status-" + state.status.toLowerCase();
            const save = root.querySelector("[data-editor-save]");

            if (save) {
                save.textContent = state.status === "Published"
                    ? text("Common.SaveChanges")
                    : text("ListingEditor.SaveDraft");
            }

            const review = root.querySelector("[data-editor-review]");

            if (review) {
                review.textContent = state.status === "Published"
                    ? text("ListingEditor.ReviewChanges")
                    : text("ListingEditor.UploadListing");
            }

            updateControls();
        }

        /**
         * Saves a captured scalar version while allowing newer edits to remain in the form.
         *
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function saveFields() {
            const captured = signature();
            const submitted = editorData();
            const result = await request("/my/listings/editor/" + state.token + "/save", submitted.data);

            remember(result.state);
            dateRanges.accept(state.windows, submitted.dates);
            savedSignature = captured;
            wroteDetails = true;
            nonce = null;
        }

        /**
         * Includes every local inclusive date range in one owner-authorized form submission.
         * @returns {object} The request form data and captured range version.
         */
        function editorData() {
            if (!dateRanges.validate(true)) {
                throw new Error(text("ListingEditor.RangeInvalid"));
            }
            const data = new FormData(fields);
            const dates = dateRanges.snapshot();
            dates.ranges.forEach((range,index) => {
                data.set("DateRanges[" + index + "].StartDate", range.first);
                data.set("DateRanges[" + index + "].LastDay", range.last);
                if (range.id) data.set("DateRanges[" + index + "].WindowId", String(range.id));
            });
            return {data,dates};
        }

        /**
         * Preserves all other date forms when an inline operation refreshes saved records.
         *
         * @returns {Map<string, object>} Unsaved availability entries and their expanded state, keyed by
         *   record.
         */
        function capturePeriods() {
            const retained = new Map();

            for (const form of root.querySelectorAll("form[data-editor-period]")) {
                retained.set(
                    form.dataset.group + ":" + form.dataset.recordId,
                    { entries: Array.from(new FormData(form).entries()), open: form.closest("details")?.open });
            }

            return retained;
        }

        /**
         * Rebuilds only current saved metadata; private scalar and file inputs remain untouched.
         *
         * @param {string} section - Editor section whose saved state should be refreshed.
         * @param {string|null|undefined} changedKey - Saved availability key whose prior input should not be
         *   restored.
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function refresh(section = "all", changedKey = null) {
            const result = await request("/my/listings/editor/session?token=" + encodeURIComponent(state.token));
            const retained = capturePeriods();

            remember(result.state);

            if (section === "all" || section === "photos") {
                renderPhotos();
            }

            if (section === "all" || section === "dates") {
                renderPeriods(retained, changedKey);
            }
        }

        /**
         * Serializes intentional actions and reads state after ambiguous failures without repeating writes.
         *
         * @param {function(): Promise<void>} work - Asynchronous editor operation to execute with shared
         *   feedback.
         * @param {HTMLFormElement} form - Rendered form used by this component.
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function perform(work, form = fields) {
            if (busy || !ready) return;

            busy = true;
            wroteDetails = false;
            clearFeedback();
            updateControls();

            try {
                await work();
            } catch (error) {
                if (work === uploadPhotos) {
                    photoAutoPaused = true;
                }

                if (state) {
                    try {
                        await refresh();
                    } catch { }
                }

                const target = form?.dataset.group
                    ? Array.from(root.querySelectorAll("form[data-editor-period]")).find(item => item.dataset.group === form.dataset.group
                        && item.dataset.recordId === form.dataset.recordId)
                    : form;

                showFailure(error, target || form);

                if (wroteDetails) {
                    announce(text("ListingEditor.ItemDetailsWereSavedTheFollowingPhotoOrDate"), false, true);
                }
            } finally {
                busy = false;
                renderPhotos();

                if (focusAfterAction !== null) {
                    root.querySelector('[data-order-id="' + focusAfterAction + '"] [data-order-surface]')
                        ?.focus({ preventScroll: true });
                }

                focusAfterAction = null;
                schedulePhotos();
            }
        }

        /**
         * Adds authenticated form data for an existing image or availability endpoint.
         *
         * @returns {FormData} Form data containing the existing anti-forgery token.
         */
        function mutationData() {
            const data = new FormData();

            data.set("__RequestVerificationToken", token());

            return data;
        }

        /**
         * Uses the existing secure delivery URL and provides a local missing-image fallback.
         *
         * @param {Event} event - Native event supplied to this handler.
         * @returns {void} Does not return a value.
         */
        function imageUnavailable(event) {
            event.target.hidden = true;
            const fallback = event.target.parentElement.querySelector("[data-editor-image-fallback]");

            if (fallback) {
                fallback.hidden = false;
                fallback.textContent = text("Gallery.Unavailable");
                fallback.setAttribute("aria-hidden", "false");
            }
        }

        /**
         * Renders lightweight thumbnails and existing primary/order/removal actions.
         *
         * @returns {void} Does not return a value.
         */
        function renderPhotos() {
            if (!state) return;

            const collection = root.querySelector("[data-editor-photos]");
            const selections = (uploadQueue?.entries() || []).filter(item => item.status !== "Check saved photos" && !item.removeAfterUpload);
            const availableSlots = Math.max(0, maximumPhotos - state.images.length);
            const pending = selections.slice(0, availableSlots);
            const overflow = selections.slice(availableSlots);
            const photos = new Map(state.images.filter(photo => !removingImages.has(photo.id)).map(photo => [photo.id, photo]));

            for (const item of pending) {
                photos.set(-item.id, { id: -item.id, url: item.url, altText: item.file.name, pending: item });
            }

            photoOrder = photoOrder.filter(id => photos.has(id));

            for (const id of photos.keys()) {
                if (!photoOrder.includes(id)) {
                    photoOrder.push(id);
                }
            }

            collection.replaceChildren();
            collection.hidden = photoOrder.length === 0;
            root.querySelector("[data-editor-no-images]").hidden = photoOrder.length > 0;
            root.querySelector("[data-photo-reorder-help]").hidden = photoOrder.length === 0;
            const uncertainty = root.querySelector("[data-photo-uncertain]");

            uncertainty.replaceChildren();
            uncertainty.hidden = !uploadQueue?.hasUncertain() && overflow.length === 0;

            if (uploadQueue?.hasUncertain()) {
                const message = document.createElement("p");
                message.textContent = text(uploadQueue.entries().some(item => item.feedbackStatus === "CleanupPending")
                    ? "ListingEditor.PhotoCleanupPending" : "ListingEditor.PhotoUncertain");
                uncertainty.append(message);

                for (const [action, key] of [["check", "ListingEditor.CheckPhotos"], ["discard", "ListingEditor.UseSavedPhotos"]]) {
                    const button = document.createElement("button");
                    button.type = "button";
                    button.className = "btn btn-sm btn-outline-primary me-2 mb-2";
                    button.dataset.photoRecovery = action;
                    button.textContent = text(key);
                    button.disabled = busy;
                    uncertainty.append(button);
                }
            }

            if (overflow.length) {
                const message = document.createElement("p");
                message.textContent = text("ListingImages.PhotoLimit", maximumPhotos);
                uncertainty.append(message);

                for (const item of overflow) {
                    const row = document.createElement("p");
                    row.append(document.createTextNode(item.file.name + " "));
                    const remove = document.createElement("button");
                    remove.type = "button";
                    remove.className = "btn btn-sm btn-outline-primary";
                    remove.dataset.photoAction = "delete";
                    remove.dataset.imageId = String(-item.id);
                    remove.textContent = text("Common.Remove");
                    row.append(remove);
                    uncertainty.append(row);
                }
            }

            photoOrder.forEach((id, index) => {
                const photo = photos.get(id);
                const card = root.querySelector("[data-photo-template]").content.firstElementChild.cloneNode(true);
                const item = photo.pending;

                card.dataset.orderId = String(id);
                card.dataset.orderEditable = "";
                const image = card.querySelector("img");
                const fallback = document.createElement("span");

                fallback.dataset.editorImageFallback = "";
                fallback.className = "listing-image-fallback";
                fallback.textContent = text("Gallery.Unavailable");
                fallback.hidden = true;
                image.parentElement.append(fallback);
                image.draggable = false;
                image.src = photo.url;
                image.alt = photo.altText || text("ListingEditor.PhotoAlt", index + 1);
                image.addEventListener("error", imageUnavailable);
                card.querySelector("[data-photo-label]").textContent = text("ListingEditor.PhotoNumber", index + 1);
                card.querySelector("[data-primary-badge]").hidden = !photo.isPrimary;

                for (const button of card.querySelectorAll("[data-photo-action]")) {
                    const action = button.dataset.photoAction;
                    button.dataset.imageId = String(id);

                    if (action === "primary" || action === "delete" && !item) {
                        button.dataset.editorWrite = "";
                    }

                    if (action === "primary") {
                        button.hidden = !!item || photo.isPrimary;
                    }

                    if (action === "up" || action === "down") {
                        button.setAttribute("aria-label", text(action === "up"
                            ? "ListingEditor.MoveEarlier" : "ListingEditor.MoveLater", index + 1));
                        button.hidden = action === "up" ? index === 0 : index === photoOrder.length - 1;
                    }
                }

                if (item) {
                    const status = document.createElement("p");
                    status.className = item.error ? "field-validation-error" : "form-text";
                    status.setAttribute("role", "status");
                    status.textContent = text(item.removeAfterUpload ? "ListingEditor.PhotoRemoving"
                        : item.status === "Uploading" ? "ListingEditor.PhotoProcessing"
                            : item.error ? "ListingEditor.PhotoFailed" : "ListingEditor.PhotoStaged");
                    card.append(status);
                    card.setAttribute("aria-busy", String(item.status === "Uploading"));

                    if (item.status === "Rejected") {
                        const retry = document.createElement("button");
                        retry.type = "button";
                        retry.className = "btn btn-sm btn-outline-primary";
                        retry.dataset.photoRetry = String(item.id);
                        retry.textContent = text("ListingEditor.RetryPhoto");
                        card.append(retry);
                    }
                }

                collection.append(card);
            });

            for (let position = photoOrder.length; photoOrder.length > 0 && position < maximumPhotos; position++) {
                const slot = document.createElement("div");
                slot.className = "editor-photo editor-photo-empty";
                const button = document.createElement("button");
                button.type = "button";
                button.className = "editor-photo-add";
                button.dataset.photoSlot = String(position);
                button.disabled = removingImages.size > 0;
                button.setAttribute("aria-label", text("ListingEditor.AddPhotoSlot", position + 1));
                button.textContent = "+";
                slot.append(button);
                collection.append(slot);
            }

            updateControls();
        }

        /**
         * Schedules one serialized upload pass only for an already persisted listing.
         *
         * @returns {void} Does not return a value.
         */
        function schedulePhotos() {
            if (!ready || busy || photoScheduled || photoAutoPaused || !state?.listingId
                || uploadQueue?.hasUncertain() || !uploadQueue?.hasPending() && !orderDirty) return;

            photoScheduled = true;
            Promise.resolve().then(async () => {
                photoScheduled = false;

                if (!busy && !photoAutoPaused) {
                    await perform(uploadPhotos, upload);
                }
            });
        }

        /**
         * Saves only real image identifiers in contiguous order while retaining local insertion intent.
         *
         * @returns {Promise<void>} Completion of the existing full-order endpoint operation.
         */
        async function persistPhotoOrder() {
            const ids = photoOrder.filter(id => id > 0);
            const captured = ids.join(",");

            if (captured !== state.images.map(photo => photo.id).join(",")) {
                const data = mutationData();

                for (const id of ids) {
                    data.append("ImageIds", String(id));
                }

                await request("/my/listings/" + state.listingId + "/images/order", data);
                await refresh("photos");
            }

            orderDirty = captured !== photoOrder.filter(id => id > 0).join(",");
        }

        /**
         * Restores unsubmitted availability edits after another period is saved or removed.
         *
         * @param {HTMLFormElement} form - Rendered form used by this component.
         * @param {Map<string, object>|undefined} retained - Unsaved availability form values captured before
         *   the refresh.
         * @param {string|null|undefined} changedKey - Saved availability key whose prior input should not be
         *   restored.
         * @returns {void} Does not return a value.
         */
        function restorePeriod(form, retained, changedKey) {
            const key = form.dataset.group + ":" + form.dataset.recordId;
            const previous = key !== changedKey ? retained?.get(key) : null;

            if (!previous) return;

            for (const [name, value] of previous.entries) {
                const input = form.elements.namedItem(name);

                if (input) {
                    input.value = value;
                }
            }

            if (form.closest("details")) {
                form.closest("details").open = previous.open;
            }
        }

        /**
         * Renders date records with included-day summaries and owner-only reasons.
         *
         * @param {Map<string, object>|undefined} retained - Unsaved availability values to restore after
         *   rendering.
         * @param {string|null|undefined} changedKey - Saved availability key whose prior input should not be
         *   restored.
         * @returns {void} Does not return a value.
         */
        function renderPeriods(retained, changedKey) {
            for (const group of ["blocks"]) {
                const list = root.querySelector('[data-editor-periods="' + group + '"]');

                list.replaceChildren();
                const legacy = root.querySelector("[data-legacy-restrictions]");

                if (legacy) legacy.hidden = state.blocks.length === 0;

                for (const period of state[group]) {
                    const row = root.querySelector("[data-period-template]").content.firstElementChild.cloneNode(true);

                    row.querySelector(".editor-period-range").textContent = period.displayRange;
                    row.querySelector(".editor-period-reason").textContent = group === "blocks" ? period.reason || "" : "";
                    const form = row.querySelector("form");

                    form.dataset.group = group;
                    form.dataset.recordId = String(period.id);

                    for (const [name, value] of [
                        ["StartDate", period.startDate],
                        ["LastDay", period.lastDay],
                        ["Reason", period.reason || ""]
                    ]) {
                        const input = form.elements.namedItem(name);

                        input.value = value;
                        input.defaultValue = value;
                    }

                    row.querySelector("[data-reason-label]").hidden = group !== "blocks";
                    row.querySelector("[data-period-edit]").hidden = group === "blocks";
                    row.querySelector("[data-period-delete]").dataset.group = group;
                    row.querySelector("[data-period-delete]").dataset.recordId = String(period.id);

                    for (const button of row.querySelectorAll("button")) {
                        button.dataset.editorWrite = "";
                    }

                    restorePeriod(form, retained, changedKey);

                    list.append(row);
                }

                if (state[group].length === 0) {
                    const empty = document.createElement("p");

                    empty.className = "form-text";
                    empty.textContent = group === "windows"
                        ? text("ListingEditor.NoAvailabilityWindowsYet")
                        : text("ListingEditor.NoBlockedDates");
                    list.append(empty);
                }
            }

            updateControls();
        }

        /**
         * Performs existing image mutations after saving the currently entered basic information.
         *
         * @param {number} id - Identifier of the affected record.
         * @param {string} action - Existing image action to submit.
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function changePhoto(id, action) {
            const data = mutationData();
            let suffix = "/" + id + "/" + (action === "primary" ? "primary" : "delete");

            if (action === "up" || action === "down") {
                const ids = state.images.map(photo => photo.id);
                const index = ids.indexOf(id);
                const next = index + (action === "up" ? -1 : 1);

                if (index < 0 || next < 0 || next >= ids.length) return;

                [ids[index], ids[next]] = [ids[next], ids[index]];

                for (const imageId of ids) {
                    data.append("ImageIds", String(imageId));
                }

                suffix = "/order";
            }

            await request("/my/listings/" + state.listingId + "/images" + suffix, data);

            if (action === "delete") {
                uploadQueue?.forgetSaved(id);
            }

            await refresh("photos");
            focusAfterAction = action === "delete" ? state.images[0]?.id ?? null : id;
            announce(text(state.status === "Draft" ? "ListingEditor.PhotoSavedDraft" : "ListingEditor.PhotoChangesSaved"));
        }

        /**
         * Hides a saved image immediately and restores it only when its authorized deletion cannot complete.
         * @param {number} id - The acknowledged saved image identity.
         * @returns {Promise<void>} Completion of deletion and current-state reconciliation.
         */
        async function removePhoto(id) {
            const position = removingImages.get(id) ?? photoOrder.indexOf(id);
            removingImages.set(id, position);
            renderPhotos();
            try {
                await request("/my/listings/" + state.listingId + "/images/" + id + "/delete", mutationData());
                uploadQueue?.forgetSaved(id);
                await refresh("photos");
                focusAfterAction = state.images[0]?.id ?? null;
            } finally {
                removingImages.delete(id);
                if (state.images.some(photo => photo.id === id) && !photoOrder.includes(id)) {
                    photoOrder.splice(Math.max(0,position),0,id);
                }
                renderPhotos();
                if (!photoOrder.length) fileInput.focus();
            }
        }

        /**
         * Submits a captured period to the existing owner endpoint without adjusting its exclusive end.
         *
         * @param {HTMLFormElement|null} form - Rendered availability form, or null for an explicit removal
         *   action.
         * @param {boolean} remove - Whether to remove rather than save the availability record.
         * @param {string|undefined} group - Availability record group taken from the rendered form.
         * @param {string|undefined} recordId - Availability record identifier taken from the rendered form.
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function changePeriod(
            form,
            remove = false,
            group = form?.dataset.group,
            recordId = form?.dataset.recordId) {
            const data = form ? new FormData(form) : mutationData();
            const captured = form ? JSON.stringify(Array.from(new FormData(form).entries())) : null;

            data.set("__RequestVerificationToken", token());
            const suffix = recordId ? "/" + recordId + (remove ? "/remove" : "/edit") : "";

            await request("/my/listings/" + state.listingId + "/availability/" + group + suffix, data);
            const unchanged = !form || JSON.stringify(Array.from(new FormData(form).entries())) === captured;

            if (form && !recordId && unchanged) {
                form.reset();
            }

            await refresh("dates", unchanged ? group + ":" + recordId : null);
            announce(text(!unchanged
                ? "ListingEditor.AvailabilitySavedNewer"
                : state.status === "Draft"
                    ? "ListingEditor.AvailabilitySavedDraft"
                    : "ListingEditor.AvailabilitySaved"));
        }

        /**
         * Persists a complete drag or touch order before refreshing the saved thumbnail positions.
         *
         * @param {number[]} ids - Complete image identifiers in the requested display order.
         * @param {number} moving - Identifier of the image whose focus should be restored.
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function savePhotoOrder(ids, moving) {
            photoOrder = ids;
            orderDirty = true;
            photoAutoPaused = false;
            nonce = null;
            renderPhotos();
            root.querySelector('[data-order-id="' + moving + '"] [data-order-surface]')?.focus({ preventScroll: true });
            schedulePhotos();
        }

        /**
         * Adds queued photos to an existing listing without saving unrelated scalar edits or retrying uncertain writes.
         *
         * @returns {Promise<void>} Completion of uploads, requested removals and contiguous order persistence.
         */
        async function uploadPhotos() {
            renderPhotos();

            if (uploadQueue?.hasUncertain()) {
                throw new Error(text("ListingEditor.PhotoUncertain"));
            }

            if (uploadQueue?.hasPending()) {
                const result = await uploadQueue.run((file, progress) => {
                    const data = mutationData();
                    data.set("File", file, file.name);

                    return window.RentRoadUploadQueue.send(
                        "/my/listings/" + state.listingId + "/images/upload", data, progress);
                });

                await refresh("photos");

                if (result.uncertain) {
                    throw new Error(text("ListingEditor.PhotoUncertain"));
                }
            }

            for (const id of [...removeAfterUpload]) {
                removeAfterUpload.delete(id);
                await removePhoto(id);
            }

            await persistPhotoOrder();

            if (uploadQueue?.needsAttention()) {
                throw new Error(text("ListingEditor.PhotoFailed"));
            }
        }

        /**
         * Builds safe, presentation-only previews from current unsaved fields or a frozen server review.
         *
         * @param {string} mode - Preview mode to display.
         * @param {object|null} reviewed - Server-reviewed listing projection, when available.
         * @returns {void} Does not return a value.
         */
        function showPreview(mode, reviewed = null) {
            dialog.dataset.previewMode = mode;
            const input = reviewed?.fields || currentFields();
            const source = reviewed || state;

            /**
             * Resolves the selected option label for the private listing preview.
             *
             * @param {string} name - Name of the requested field, attribute, or event.
             * @param {string} value - Selected option value to resolve.
             * @returns {string} The selected label or the localized unselected fallback.
             */
            const optionText = (name, value) => Array.from(fields.elements.namedItem(name).options)
                .find(option => option.value === value)?.textContent
                || text("ListingEditor.NotSelected");
            const amount = Number(input.dailyPriceCad);
            const values = {
                title: input.title?.trim() || text("MyListings.Untitled"),
                description: input.description || text("ListingEditor.NoDescriptionYet"),
                category: optionText("Category", input.category),
                condition: optionText("Condition", input.condition),
                location: input.pickupArea || text("MyListings.NoPickupArea"),
                owner: source?.ownerDisplayName || text("ListingDetails.OwnerFallback"),
                price: input.dailyPriceCad !== "" && input.dailyPriceCad !== null && Number.isFinite(amount)
                    ? text("Currency.CadAmount", amount)
                    : text("MyListings.NoPrice")
            };

            for (const [key, value] of Object.entries(values)) {
                for (const node of dialog.querySelectorAll("[data-preview-" + key + "]")) {
                    node.textContent = value;
                }
            }

            const photos = [...(source?.images || [])].sort((a, b) => Number(b.isPrimary) - Number(a.isPrimary)
                || a.displayOrder - b.displayOrder
                || a.id - b.id);

            if (!reviewed) {
                photos.push(...(uploadQueue?.photos() || []));
            }

            window.RentRoadGallery.setPhotos(
                dialog.querySelector("[data-preview-card-gallery]"),
                photos,
                { compact: true, title: values.title });
            window.RentRoadGallery.setPhotos(
                dialog.querySelector("[data-preview-details-gallery]"),
                photos,
                { title: values.title });

            const availableList = dialog.querySelector("[data-preview-windows]");
            availableList.replaceChildren();

            for (const period of source?.availableDates || []) {
                const entry = document.createElement("li");
                entry.textContent = period.displayRange;
                availableList.append(entry);
            }

            if (!reviewed && dateRanges?.isDirty()) {
                availableList.replaceChildren();
                const hint = document.createElement("li");
                hint.textContent = text("ListingEditor.ReviewDatesPreview");
                availableList.append(hint);
            }

            if (!availableList.children.length) {
                const entry = document.createElement("li");
                entry.textContent = text("ListingEditor.NoneAdded");
                availableList.append(entry);
            }

            dialog.querySelector("[data-card-preview]").hidden = mode !== "card";
            dialog.querySelector("[data-details-preview]").hidden = mode === "card";
            dialog.querySelector("[data-review-footer]").hidden = mode !== "review";
            dialog.querySelector("[data-review-errors]").hidden = true;
            dialog.querySelector("[data-review-success]").hidden = true;
            dialog.querySelector("[data-preview-context]").textContent = text(mode === "review"
                ? uploadQueue?.hasPending()
                    ? "ListingEditor.ReviewContextPending"
                    : "ListingEditor.CheckTheseSavedPhotosAndProposedDetailsNothingIs"
                : uploadQueue?.hasPending() ? "ListingEditor.PreviewContextPending" : "ListingEditor.PreviewContext");
            dialog.querySelector("#editor-dialog-title").textContent = mode === "review"
                ? text("ListingEditor.ReviewHeading")
                : mode === "card" ? text("ListingEditor.BrowseCardPreview") : text("ListingEditor.DetailsPreview");

            if (!dialog.open) {
                dialog.showModal();
            }

            updateControls();
        }

        /**
         * Reviews captured form values and displays authoritative missing publication requirements.
         *
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function reviewListing() {
            if (uploadQueue?.needsAttention() || orderDirty) {
                await saveFields();
                await uploadPhotos();
            }

            const captured = signature();
            const wasNew = !state.listingId;
            const submitted = editorData();
            const result = await request("/my/listings/editor/" + state.token + "/review", submitted.data);

            remember(result.review.state);

            if (wasNew) {
                savedSignature = captured;
                dateRanges.accept(state.windows, submitted.dates);
            }

            if (signature() !== captured || dateRanges.snapshot().version !== submitted.dates.version) {
                throw new Error(text("ListingEditor.YourEditsChangedWhilePreparingReviewChooseUploadListing"));
            }

            if (uploadQueue?.needsAttention() || orderDirty) {
                throw new Error(text("ListingEditor.ResolvePhotos"));
            }

            reviewedDates = submitted.dates;
            nonce = result.review.nonce;
            showPreview("review", result.review.state);
            const panel = dialog.querySelector("[data-review-errors]");
            const list = panel.querySelector("ul");

            list.replaceChildren();

            for (const error of result.review.errors) {
                const entry = document.createElement("li");

                entry.textContent = error.message;
                list.append(entry);
            }

            panel.hidden = result.review.errors.length === 0;
            updateControls();
        }

        /**
         * Confirms the server-reviewed snapshot and gives a secure public link only after verified success.
         *
         * @returns {Promise<void>} Resolves when this operation completes.
         */
        async function confirmListing() {
            if (uploadQueue?.needsAttention() || orderDirty) {
                throw new Error(text("ListingEditor.ResolvePhotos"));
            }

            const data = mutationData();

            data.set("nonce", nonce);
            const result = await request("/my/listings/editor/" + state.token + "/confirm", data);

            remember(result.state);
            savedSignature = signature();
            dateRanges.accept(state.windows, reviewedDates);
            nonce = null;
            announce(text("ListingEditor.YourListingIsPublished"), true);
            const success = dialog.querySelector("[data-review-success]");

            success.replaceChildren(...Array.from(notice.childNodes).map(node => node.cloneNode(true)));
            success.hidden = false;
            updateControls();
        }

        /**
         * Intercepts only editor-owned forms, leaving separate archive and Identity forms intact.
         *
         * @param {SubmitEvent} event - Native event supplied to this handler.
         * @returns {void} Does not return a value.
         */
        function handleSubmit(event) {
            const form = event.target;

            if (form !== fields && form !== upload && !form.matches("[data-editor-period]")) {
                return;
            }

            event.preventDefault();

            if (!form.checkValidity()) {
                form.reportValidity();

                return;
            }

            if (form === fields) {
                perform(async () => {
                    await saveFields();
                    await uploadPhotos();
                    announce(state.status === "Published"
                        ? text("ListingEditor.ChangesSavedToYourPublishedListing")
                        : text("ListingEditor.DraftSavedOnlyYouCanSeeItUntilPublication"));
                });
            } else if (form === upload) {
                schedulePhotos();
            } else {
                perform(() => changePeriod(form), form);
            }
        }

        /**
         * Delegates accessible buttons to existing mutation contracts and private dialogs.
         *
         * @param {MouseEvent} event - Native event supplied to this handler.
         * @returns {void} Does not return a value.
         */
        function handleClick(event) {
            const button = event.target.closest("button");

            if (!button || !root.contains(button)) return;

            if (button.hasAttribute("data-editor-close")) {
                dialog.close();

                return;
            }

            if (button.dataset.editorPreview) {
                nonce = null;
                showPreview(button.dataset.editorPreview);

                return;
            }

            if (button.hasAttribute("data-editor-review")) {
                perform(reviewListing);
            }

            if (button.hasAttribute("data-editor-confirm")) {
                perform(confirmListing);
            }

            if (button.hasAttribute("data-photo-slot")) {
                fileInput.dataset.insertionPosition = button.dataset.photoSlot;
                selectingSlot = true;
                fileInput.click();
                selectingSlot = false;
            }

            if (button.dataset.photoRetry) {
                photoAutoPaused = false;
                uploadQueue.retry(Number(button.dataset.photoRetry));
            }

            if (button.dataset.photoRecovery) {
                perform(async () => {
                    await refresh("photos");

                    if (button.dataset.photoRecovery === "discard") {
                        photoAutoPaused = false;
                        uploadQueue.discardUncertain();
                        renderPhotos();
                    }
                });
            }

            if (button.dataset.photoAction) {
                const id = Number(button.dataset.imageId);
                const action = button.dataset.photoAction;

                if (action === "up" || action === "down") {
                    const ids = [...photoOrder];
                    const index = ids.indexOf(id);
                    const next = index + (action === "up" ? -1 : 1);

                    if (index >= 0 && next >= 0 && next < ids.length) {
                        [ids[index], ids[next]] = [ids[next], ids[index]];
                        savePhotoOrder(ids, id);
                    }
                } else if (id < 0) {
                    photoAutoPaused = false;
                    uploadQueue.remove(-id);
                    renderPhotos();
                } else {
                    perform(() => action === "delete" ? removePhoto(id) : changePhoto(id, action));
                }
            }

            if (button.hasAttribute("data-period-delete")) {
                perform(() => changePeriod(null, true, button.dataset.group, button.dataset.recordId));
            }
        }

        /**
         * Invalidates confirmation after editing any submitted value.
         *
         * @param {Event} event - Native event supplied to this handler.
         * @returns {void} Does not return a value.
         */
        function handleInput(event) {
            nonce = null;
        }

        /**
         * Warns before leaving while current scalar fields or an upload selection remain unsaved.
         *
         * @param {BeforeUnloadEvent} event - Native event supplied to this handler.
         * @returns {void} Does not return a value.
         */
        function protectUnsaved(event) {
            const pendingDates = Array.from(root.querySelectorAll("form[data-editor-period] input"))
                .some(input => input.type !== "hidden"
                    && input.value !== input.defaultValue);

            if (busy || signature() !== savedSignature || dateRanges?.isDirty() || uploadQueue?.needsAttention() || orderDirty || pendingDates) {
                event.preventDefault();
                event.returnValue = "";
            }
        }

        root.addEventListener("submit", handleSubmit);
        root.addEventListener("click", handleClick);
        root.addEventListener("input", handleInput);
        dialog.addEventListener("close", () => {
            nonce = null;
        });
        window.addEventListener("beforeunload", protectUnsaved);
        updateControls();

        try {
            let existingToken = new URL(location.href).searchParams.get("editor");
            let cachedToken = false;
            let unresolvedCreation = false;

            if (!existingToken && !Number(root.dataset.listingId)) {
                try {
                    existingToken = sessionStorage.getItem(storageKey);
                    cachedToken = Boolean(existingToken);
                    unresolvedCreation = sessionStorage.getItem(pendingCreationKey) === existingToken;
                } catch { }
            }

            const query = new URLSearchParams();

            if (existingToken) {
                query.set("token", existingToken);
            }

            if (Number(root.dataset.listingId)) {
                query.set("listingId", root.dataset.listingId);
            }

            let opened;

            try {
                opened = await request("/my/listings/editor/session?" + query);
            } catch (error) {
                if (!cachedToken || unresolvedCreation || error.status !== 409 || error.feedback?.status !== "Conflict") {
                    throw error;
                }

                try {
                    sessionStorage.removeItem(storageKey);
                } catch { }

                opened = await request("/my/listings/editor/session");
            }

            if (!Number(root.dataset.listingId) && opened.state.listingId
                && Object.values(currentFields()).every(value => value === "")) {
                for (const [name, value] of Object.entries(opened.state.fields)) {
                    const field = fields.elements.namedItem(name[0].toUpperCase() + name.slice(1));

                    if (field) {
                        field.value = value ?? "";
                    }
                }

                savedSignature = signature();
            }

            remember(opened.state);

            if (!state.listingId) {
                history.replaceState(null, "", "/my/listings/create?editor=" + encodeURIComponent(state.token));

                try {
                    sessionStorage.setItem(storageKey, state.token);
                } catch { }
            }

            if (upload) {
                root.querySelector("[data-editor-file-help]").textContent = text(
                    "ListingEditor.UploadLimit",
                    (opened.maxImageSizeBytes / 1048576).toLocaleString(
                        document.documentElement?.lang,
                        { maximumFractionDigits: 2 }));
            }

            if (upload) {
                fileInput.addEventListener("click", () => {
                    if (!selectingSlot) {
                        delete fileInput.dataset.insertionPosition;
                    }
                });
                uploadQueue = window.RentRoadUploadQueue.connect(
                    upload,
                    {
                        maxSizeBytes: opened.maxImageSizeBytes,
                        maximum: maximumPhotos,
                        savedCount: () => state.images.length,
                        render: renderPhotos,

                        /**
                         * Places a local selection at a bounded insertion boundary without database order gaps.
                         *
                         * @param {object} item - The accepted local selection.
                         * @returns {void} Does not return a value.
                         */
                        added: item => {
                            const position = Math.min(item.position ?? photoOrder.length, photoOrder.length);
                            photoOrder.splice(position, 0, -item.id);
                            photoAutoPaused = false;
                        },

                        /**
                         * Replaces one preview with the acknowledged saved image without duplicating its card.
                         *
                         * @param {object} item - The successfully uploaded local selection.
                         * @param {object} result - The server-confirmed image envelope.
                         * @returns {void} Does not return a value.
                         */
                        accepted: (item, result) => {
                            if (!result.image?.id) {
                                throw new Error(text("ListingEditor.PhotoUncertain"));
                            }

                            item.imageId = result.image.id;
                            state.images = [...state.images.filter(photo => photo.id !== result.image.id), result.image];
                            photoOrder = photoOrder.map(id => id === -item.id ? result.image.id : id);
                            orderDirty = true;

                            if (item.removeAfterUpload) {
                                removingImages.set(result.image.id, photoOrder.indexOf(result.image.id));
                                removeAfterUpload.add(result.image.id);
                            }
                        },

                        /**
                         * Invalidates the publication review and updates controls after local photo selection
                         *   changes.
                         *
                         * @returns {void} Does not return a value.
                         */
                        changed: () => {
                            nonce = null;
                            renderPhotos();
                            schedulePhotos();
                        }
                    });

                if (fileInput.files?.length) {
                    uploadQueue.add(fileInput.files);
                }
            }

            dateRanges = window.RentRoadListingDates.connect(root, {
                changed: () => { nonce = null; updateControls(); }
            });
            dateRanges.hydrate(state.windows);
            window.RentRoadImageOrdering.connect(
                root.querySelector("[data-editor-photos]"),
                {
                    canMove: () => ready,
                    save: savePhotoOrder
                });
            ready = true;
            renderPhotos();
            renderPeriods();
            schedulePhotos();
        } catch (error) {
            showFailure(error);
        }

        updateControls();
    }

    for (const root of document.querySelectorAll("[data-listing-editor]")) {
        connectEditor(root);
    }
})();
