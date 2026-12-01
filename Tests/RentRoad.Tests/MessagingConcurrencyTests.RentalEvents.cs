using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Models;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Races request events against other pair writers using isolated file-backed database connections.</summary>
public sealed partial class MessagingConcurrencyTests
{
    /// <summary>Serializes duplicate requests into one request, event and listing/renter pair.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RequestEvent_ConcurrentSubmissions_CreateOneEvent(int listingId)
    {
        await using var file = await FileFixture.CreateAsync();
        var firstDay = new DateOnly(2026, 12, 10);
        file.Seed.Context.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = listingId, StartDate = firstDay, EndDate = firstDay.AddDays(20) });
        await file.Seed.Context.SaveChangesAsync();
        await using var first = await file.OpenAsync();
        await using var second = await file.OpenAsync();
        var input = new RentalRequestCreate(listingId, firstDay, firstDay.AddDays(3));
        var (one, two) = await RaceAsync(
            () => new RentalRequestService(first.Context, first.Clock, NullLogger<RentalRequestService>.Instance).CreateAsync(MessagingTestDatabase.User(), input),
            () => new RentalRequestService(second.Context, second.Clock, NullLogger<RentalRequestService>.Instance).CreateAsync(MessagingTestDatabase.User(), input));
        Assert.True(one.IsSuccess && two.IsSuccess);
        Assert.Equal(one.Value!.RentalRequestId, two.Value!.RentalRequestId);
        Assert.NotEqual(one.AlreadyPending, two.AlreadyPending);
        Assert.Single(await file.Seed.Context.RentalRequests.ToListAsync());
        Assert.Single(await file.Seed.Context.Messages.ToListAsync());
        Assert.Single(await file.Seed.Context.Conversations.Where(item => item.ListingId == listingId && item.RenterId == "renter-a").ToListAsync());
    }

    /// <summary>Reuses a single pair when chat startup and a request event create the same missing conversation.</summary>
    [Fact]
    public async Task RequestEvent_ConcurrentConversationStart_ReusesSinglePair()
    {
        await using var file = await FileFixture.CreateAsync();
        var firstDay = new DateOnly(2026, 12, 10);
        file.Seed.Context.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = 2, StartDate = firstDay, EndDate = firstDay.AddDays(20) });
        await file.Seed.Context.SaveChangesAsync();
        await using var first = await file.OpenAsync();
        await using var second = await file.OpenAsync();
        var rental = Task.Run(() => new RentalRequestService(first.Context, first.Clock, NullLogger<RentalRequestService>.Instance)
            .CreateAsync(MessagingTestDatabase.User(), new(2, firstDay, firstDay.AddDays(3))));
        var chat = Task.Run(() => second.Service.GetOrCreateForListingAsync(2, MessagingTestDatabase.User()));
        await Task.WhenAll(rental, chat);
        var rentalResult = await rental;
        var chatResult = await chat;
        Assert.True(rentalResult.IsSuccess);
        Assert.True(chatResult.IsSuccess);
        var message = Assert.Single(await file.Seed.Context.Messages.ToListAsync());
        Assert.Equal(chatResult.Value!.ConversationId, message.ConversationId);
    }
}
