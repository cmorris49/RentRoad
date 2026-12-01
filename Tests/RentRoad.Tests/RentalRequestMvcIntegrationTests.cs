using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Controllers;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies the thin MVC adapter uses real public projections and rental business rules against private SQLite.</summary>
public sealed class RentalRequestMvcIntegrationTests
{
    /// <summary>Tests authoritative pricing, future dates, self-rental and duplicate semantics with actual service persistence.</summary>
    [Theory]
    [InlineData("success")]
    [InlineData("self")]
    [InlineData("today")]
    [InlineData("blocked")]
    [InlineData("unpublished")]
    public async Task Post_UsesExistingRulesWithoutPrivateDataOrClientPrices(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True"); await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        await using var database = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await database.Database.EnsureCreatedAsync();
        database.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" }, new ApplicationUser { Id = "renter", DisplayName = "Renter" });
        database.Listings.Add(new Listing { ListingId = 17, OwnerId = "owner", Title = "Real public item", DailyPriceCents = 2199,
            Status = scenario == "unpublished" ? ListingStatus.Draft : ListingStatus.Published,
            CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch,
            AvailabilityWindows = new List<AvailabilityWindow> { new() { StartDate = new(2026, 11, 1), EndDate = new(2027, 1, 1) } } });
        if (scenario == "blocked") database.AvailabilityBlocks.Add(new AvailabilityBlock { ListingId = 17, StartDate = new(2026, 12, 11), EndDate = new(2026, 12, 12), Reason = "Private owner reason" });
        await database.SaveChangesAsync(); database.ChangeTracker.Clear();
        using var mvc = new OwnerMvcTestContext(); var clock = new Clock();
        var controller = mvc.ConfigureController(new RentalRequestsController(new ListingService(database, clock),
            new RentalRequestService(database, clock, NullLogger<RentalRequestService>.Instance)), "RentalRequests", OwnerMvcTestContext.Principal(scenario == "self" ? "owner" : "renter"));
        var input = RentalRequestMvcTests.Input();
        if (scenario == "today") { input.FirstDay = new(2026, 11, 11); input.LastDay = input.FirstDay; }
        var result = await controller.CreateAsync(17, input);
        if (scenario == "self") Assert.IsType<ForbidResult>(result);
        else if (scenario == "unpublished") Assert.IsType<NotFoundResult>(result);
        else if (scenario is "today" or "blocked")
        {
            Assert.IsType<ViewResult>(result);
            Assert.Contains(controller.ModelState, pair => pair.Key == (scenario == "today" ? "FirstDay" : "LastDay") && pair.Value!.Errors.Count > 0);
        }
        else
        {
            Assert.IsType<RedirectToActionResult>(result);
            var stored = await database.RentalRequests.AsNoTracking().SingleAsync();
            Assert.Equal("renter", stored.RenterId); Assert.Equal(RentalStatus.Pending, stored.Status);
            Assert.Equal(2199, stored.DailyPriceAtRequestCents); Assert.Equal(6597, stored.TotalPriceCents);
            Assert.Equal(new DateOnly(2026, 12, 13), stored.EndDate);
            Assert.IsType<RedirectToActionResult>(await controller.CreateAsync(17, input));
            Assert.Equal(SharedResource.Get("RentalRequest.AlreadyPending"), controller.TempData["RentalRequestFeedback"]);
            Assert.Equal(1, await database.RentalRequests.CountAsync());
        }
        if (scenario != "success") Assert.Empty(await database.RentalRequests.ToListAsync());
    }

    /// <summary>Supplies the rental service's deterministic UTC-calendar cutoff without any timezone conversions.</summary>
    private sealed class Clock : TimeProvider
    {
        /// <summary>Returns an instant before the synthetic valid rental dates.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);
    }
}
