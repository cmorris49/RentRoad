namespace RentRoad.Services.Listings;

/// <summary>
/// Shares the existing half-open window coverage rule between listing changes and rental request validation.
/// </summary>
internal static class AvailabilityCoverage
{
    /// <summary>
    /// Checks complete coverage by the union of adjacent or overlapping windows without requiring a single
    /// enclosing window.
    /// </summary>
    /// <param name="windows">The half-open availability windows to validate or apply.</param>
    /// <param name="requested">The half-open period requiring complete window coverage.</param>
    /// <returns>Whether the windows completely cover the requested half-open period.</returns>
    internal static bool CoversPeriod(
        IReadOnlyList<ListingAvailabilityPeriod> windows,
        ListingAvailabilityPeriod requested)
    {
        var coveredThrough = requested.StartDate;

        foreach (var window in windows.OrderBy(window => window.StartDate).ThenBy(window => window.EndDate))
        {
            if (window.EndDate <= coveredThrough)
            {
                continue;
            }

            if (window.StartDate > coveredThrough)
            {
                return false;
            }

            coveredThrough = window.EndDate;

            if (coveredThrough >= requested.EndDate)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the union of offered windows after subtracting restrictions and an optional earliest rental day.
    /// </summary>
    /// <param name="windows">The owner's half-open offered periods.</param>
    /// <param name="restrictions">Legacy exceptions and protected reservation periods.</param>
    /// <param name="minimumDay">The earliest day to include in the presentation.</param>
    /// <returns>Sorted, disjoint half-open periods that remain available.</returns>
    internal static IReadOnlyList<ListingAvailabilityPeriod> AvailablePeriods(
        IEnumerable<ListingAvailabilityPeriod> windows,
        IEnumerable<ListingAvailabilityPeriod> restrictions,
        DateOnly minimumDay)
    {
        var merged = new List<ListingAvailabilityPeriod>();

        foreach (var window in windows.Where(period => period.StartDate < period.EndDate)
            .OrderBy(period => period.StartDate).ThenBy(period => period.EndDate))
        {
            if (merged.Count > 0 && window.StartDate <= merged[^1].EndDate)
            {
                var previous = merged[^1];
                merged[^1] = new(previous.StartDate, window.EndDate > previous.EndDate ? window.EndDate : previous.EndDate);
            }
            else
            {
                merged.Add(window);
            }
        }

        var excluded = restrictions.Where(period => period.StartDate < period.EndDate)
            .OrderBy(period => period.StartDate).ThenBy(period => period.EndDate).ToArray();
        var available = new List<ListingAvailabilityPeriod>();

        foreach (var window in merged)
        {
            var cursor = window.StartDate > minimumDay ? window.StartDate : minimumDay;

            foreach (var restriction in excluded)
            {
                if (restriction.EndDate <= cursor)
                {
                    continue;
                }

                if (restriction.StartDate >= window.EndDate || cursor >= window.EndDate)
                {
                    break;
                }

                if (restriction.StartDate > cursor)
                {
                    available.Add(new(cursor, restriction.StartDate));
                }

                cursor = restriction.EndDate > cursor ? restriction.EndDate : cursor;
            }

            if (cursor < window.EndDate)
            {
                available.Add(new(cursor, window.EndDate));
            }
        }

        return available;
    }
}
