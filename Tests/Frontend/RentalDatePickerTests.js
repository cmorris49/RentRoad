var window = { RentRoadText: function (key) { return key; } };
var document = { querySelectorAll: function () { return []; } };
load("wwwroot/js/rental-date-picker.js");
var count = 0;
function check(value, message) {
    count++;
    if (!value) throw new Error(message);
}
var dates = window.RentRoadRentalDates;
for (var value of ["", "2026-02-29", "2026-13-01", "2026-04-31", "2026-1-02", "0001-01-01", "10000-01-01", "2026-12-03junk"]) {
    check(dates.day(value) === null, "Reject " + value);
}
for (var value of ["0001-01-02", "2024-02-29", "2026-12-03", "9999-12-31"]) {
    check(dates.day(value) !== null, "Accept " + value);
}
var form = { dataset: { minimumFirstDay: "2026-12-03" }, querySelector: function () { return { textContent: JSON.stringify([
    { first: "2026-12-07", end: "2026-12-09" }, { first: "2026-12-01", end: "2026-12-05" },
    { first: "bad", end: "2026-12-09" }, { first: "2026-12-20", end: "bad" },
    { first: "2026-12-02", end: "2026-12-02" }
]) }; } };
var periods = dates.periods(form);
check(periods.length === 2, "Only usable periods");
check(periods[0].start === dates.day("2026-12-03"), "Clip UTC minimum and sort");
check(!!dates.containing(periods, dates.day("2026-12-03")), "Inclusive start");
check(!!dates.containing(periods, dates.day("2026-12-04")), "Inclusive final day");
check(!dates.containing(periods, dates.day("2026-12-05")), "Exclusive end");
check(!dates.containing(periods, dates.day("2026-12-06")), "Gap unavailable");
check(!dates.containing(periods, dates.day("2026-12-02")), "Past unavailable");
check(!dates.containing(periods, null), "No date unavailable");
check(dates.periods({dataset: {}, querySelector: function () { return null; }}).length === 0, "Missing contract fails closed");
check(dates.periods({dataset: {}, querySelector: function () { return {textContent: "broken"}; }}).length === 0, "Malformed contract fails closed");
check(dates.validate({}).valid, "Unenhanced form keeps authoritative native/server fallback");
print(count + " rental calendar contract checks passed.");
