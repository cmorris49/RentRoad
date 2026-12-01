using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Shares synthetic date fixtures with the isolated browser preview.
/// </summary>
public static class RentalAvailabilityFixture
{
    /// <summary>
    /// Seeds adjacent windows, gaps, legacy restrictions and all reservation-relevant statuses.
    /// </summary>
    /// <param name="database">The private test database.</param>
    /// <returns>Completion of synthetic fixture insertion.</returns>
    public static async Task SeedAsync(ApplicationDbContext database)
    {
        database.Users.Add(new ApplicationUser { Id = "test-renter", DisplayName = "Synthetic renter" });
        database.AvailabilityWindows.RemoveRange(await database.AvailabilityWindows.Where(window => window.ListingId == 1).ToArrayAsync());
        foreach (var (first, end) in new[] { (1, 10), (10, 15), (20, 30) })
        {
            database.AvailabilityWindows.Add(new() { ListingId = 1, StartDate = new(2026, 12, first), EndDate = new(2026, 12, end) });
        }
        database.AvailabilityBlocks.Add(new() { ListingId = 1, StartDate = new(2026, 12, 5), EndDate = new(2026, 12, 7), Reason = "Private maintenance note" });
        foreach (var (status, first, end) in new[] { (RentalStatus.Approved, 9, 11), (RentalStatus.Active, 22, 24), (RentalStatus.Pending, 3, 4), (RentalStatus.Cancelled, 7, 8), (RentalStatus.Completed, 12, 13) })
        {
            database.RentalRequests.Add(new() { ListingId = 1, RenterId = "test-renter", Status = status,
                StartDate = new(2026, 12, first), EndDate = new(2026, 12, end), DailyPriceAtRequestCents = 1499,
                TotalPriceCents = 1499 * (end - first), CreatedAtUtc = DateTime.UnixEpoch });
        }
        await database.SaveChangesAsync();
    }

}
