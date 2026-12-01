using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentRoad.Models;
using RentRoad.Services.Email;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies the outbox shares the existing rental transaction and commit-retry identity.
/// </summary>
public sealed partial class RentalRequestServiceTests
{
    /// <summary>
    /// A failed save or rolled-back transaction leaves no notification intent or automatic message.
    /// </summary>
    [Fact]
    public async Task Outbox_RollsBackWithFailedRental()
    {
        var enabled=new RentalRequestService(context,clock,NullLogger<RentalRequestService>.Instance,
            emailOptions:Options.Create(new OutboundEmailOptions {RentalNotificationsEnabled=true}));
        failure.Enabled=true;
        Assert.False((await enabled.CreateAsync(Renter(),Input())).IsSuccess);
        failure.Enabled=false;
        Assert.Empty(await context.RentalRequests.AsNoTracking().ToArrayAsync());
        Assert.Empty(await context.Messages.AsNoTracking().ToArrayAsync());
        Assert.Empty(await context.RentalEmailNotifications.AsNoTracking().ToArrayAsync());
    }

    /// <summary>
    /// An ambiguous successful commit and retry reuse the persisted request/message/outbox identities.
    /// </summary>
    [Fact]
    public async Task Outbox_LostCommitAcknowledgement_CannotDuplicateIntent()
    {
        var enabled=new RentalRequestService(context,clock,NullLogger<RentalRequestService>.Instance,
            emailOptions:Options.Create(new OutboundEmailOptions {RentalNotificationsEnabled=true}));
        var input=Input() with {ClientRequestId=Guid.NewGuid()};
        commitFailure.Enabled=true;
        await enabled.CreateAsync(Renter(),input);
        Assert.True((await enabled.CreateAsync(Renter(),input)).IsSuccess);
        Assert.Single(await context.RentalRequests.AsNoTracking().ToArrayAsync());
        var message=Assert.Single(await context.Messages.AsNoTracking().ToArrayAsync());
        var intent=Assert.Single(await context.RentalEmailNotifications.AsNoTracking().ToArrayAsync());
        Assert.Equal(message.MessageId,intent.MessageId);
        Assert.Equal("owner",intent.RecipientId);
        Assert.Equal(RentalEmailState.Pending,intent.State);
    }
}
