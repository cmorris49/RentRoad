using System.Globalization;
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
using RentRoad.Services.Reviews;
using RentRoad.ViewModels.Reviews;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies owner listing actions and deletion or archive protection for rental and messaging history.
/// </summary>
[Collection("Review and listing history workflows")]
public sealed class ListingHistoryHttpTests : ReviewListingTestBase
{
    /// <summary>Shows only relevant management actions for each listing status and keeps editing in the unified editor.</summary>
    [Theory]
    [InlineData(1, ListingStatus.Published)]
    [InlineData(5, ListingStatus.Draft)]
    [InlineData(6, ListingStatus.Archived)]
    [InlineData(7, ListingStatus.Unavailable)]
    public async Task MyListings_ActionsMatchStatus(int id, ListingStatus status)
    {
        var html = await owner.GetStringAsync("/my/listings");
        var card = Regex.Matches(html, "<article class=\"card owner-listing\".*?</article>", RegexOptions.Singleline)
            .Select(match => match.Value).Single(value => value.Contains($"id=\"listing-title-{id}\""));
        Assert.Contains($"href=\"/my/listings/{id}/edit\"", card);
        Assert.Equal(status == ListingStatus.Published, card.Contains($"action=\"/my/listings/{id}/archive\""));
        Assert.Equal(status != ListingStatus.Published, card.Contains($"action=\"/my/listings/{id}/publish\""));
        Assert.Equal(status == ListingStatus.Published, card.Contains($"href=\"/listings/{id}\""));
        Assert.DoesNotContain($"/my/listings/{id}/images", card);
        Assert.DoesNotContain($"/my/listings/{id}/availability", card);
        Assert.DoesNotContain("Manage Images", card);
        Assert.DoesNotContain("Manage Availability", card);
    }

    /// <summary>Deletes only an owned photo-free listing and scheduling metadata; repeated calls remain opaque 404s.</summary>
    [Fact]
    public async Task DeleteListing_RequiresOwnerTokenAndConfirmationAndPreservesHistory()
    {
        var html = await owner.GetStringAsync("/my/listings");
        using var noToken = await owner.PostAsync("/my/listings/3/delete", new FormUrlEncodedContent(new Dictionary<string, string> { ["confirmed"] = "true" }));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using var unconfirmed = await PostAsync(owner, "/my/listings/3/delete", html, new());
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        var renterHtml = await renter.GetStringAsync("/rentals/mine");
        using var wrongOwner = await PostAsync(renter, "/my/listings/3/delete", renterHtml, new() { ["confirmed"] = "true" });
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        using var history = await PostAsync(owner, "/my/listings/1/delete", html, new() { ["confirmed"] = "true" });
        Assert.Equal(HttpStatusCode.Conflict, history.StatusCode);
        using var photos = await PostAsync(owner, "/my/listings/2/delete", html, new() { ["confirmed"] = "true" });
        Assert.Equal(HttpStatusCode.Conflict, photos.StatusCode);
        using var deleted = await PostAsync(owner, "/my/listings/3/delete", html, new() { ["confirmed"] = "true" });
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        using var repeated = await PostAsync(owner, "/my/listings/3/delete", html, new() { ["confirmed"] = "true" });
        Assert.Equal(HttpStatusCode.NotFound, repeated.StatusCode);
        using var publicPage = await host.Client.GetAsync("/listings/3");
        Assert.Equal(HttpStatusCode.NotFound, publicPage.StatusCode);
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False(await database.AvailabilityWindows.AnyAsync(row => row.ListingId == 3));
        Assert.Equal(3, await database.RentalRequests.CountAsync());
        Assert.Equal(6, await database.ListingImages.CountAsync());
    }

    /// <summary>Preserves conversation/activity records even when the listing has no images or rentals.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteListing_PreservesOtherProtectedDependencies(bool conversation)
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (conversation)
        {
            database.Conversations.Add(new Conversation { ListingId = 3, RenterId = "test-renter", CreatedAtUtc = DateTime.UnixEpoch });
        }
        else
        {
            database.UserActivities.Add(new UserActivity { ListingId = 3, UserId = "test-renter", ActivityType = UserActivityType.View, CreatedAtUtc = DateTime.UnixEpoch });
        }
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var listings = scope.ServiceProvider.GetRequiredService<IListingService>();
        var result = await listings.DeleteAsync(3, OwnerMvcTestContext.Principal("test-owner"));
        Assert.Equal(ListingServiceStatus.Conflict, result.Status);
        Assert.True(await database.Listings.AnyAsync(row => row.ListingId == 3));
        Assert.Equal(1, conversation ? await database.Conversations.CountAsync() : await database.UserActivities.CountAsync());
    }

    /// <summary>Allows incomplete archived edits while retaining price snapshots and protecting approved/active dates.</summary>
    [Theory]
    [InlineData(RentalStatus.Approved)]
    [InlineData(RentalStatus.Active)]
    public async Task ArchivedChanges_ProtectCommitmentsAndHistoricalTerms(RentalStatus status)
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rental = Rental(6, status);
        database.RentalRequests.Add(rental);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var listings = scope.ServiceProvider.GetRequiredService<IListingService>();
        var principal = OwnerMvcTestContext.Principal("test-owner");
        Assert.True((await listings.UpdateAsync(6, principal, new ListingUpdate { Title = "Changed archived item", DailyPriceCents = 4500 })).IsSuccess);
        var window = await database.AvailabilityWindows.AsNoTracking().SingleAsync(row => row.ListingId == 6);
        Assert.Equal(ListingServiceStatus.Conflict, (await listings.RemoveAvailabilityWindowAsync(6, window.AvailabilityWindowId, principal)).Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed, (await listings.PublishAsync(6, principal)).Status);
        Assert.Equal(1499, (await database.RentalRequests.AsNoTracking().SingleAsync(row => row.RentalRequestId == rental.RentalRequestId)).DailyPriceAtRequestCents);
        Assert.Equal(ListingStatus.Archived, (await database.Listings.AsNoTracking().SingleAsync(row => row.ListingId == 6)).Status);
    }

}
