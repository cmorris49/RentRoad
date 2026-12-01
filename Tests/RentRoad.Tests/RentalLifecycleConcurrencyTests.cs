using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

public sealed partial class RentalDecisionConcurrencyTests
{
    /// <summary>Creates a service with the same deterministic UTC date on both independent connections.</summary>
    private static RentalRequestService LifecycleService(ApplicationDbContext database, int day = 15) =>
        new(database, new LifecycleClock(day), NullLogger<RentalRequestService>.Instance);

    /// <summary>Represents a previously approved or active rental without invoking unrelated lifecycle setup.</summary>
    private static async Task PrepareLifecycleAsync(ApplicationDbContext database, RentalStatus status)
    {
        var request = await database.RentalRequests.SingleAsync(request => request.RentalRequestId == 1);
        request.Status = status;
        request.DecisionAtUtc = DateTime.UnixEpoch.AddDays(1);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
    }

    /// <summary>Competing identical confirmations apply once and observe one persisted completion or activation timestamp state.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentLifecycleConfirmations_AreIdempotent(bool complete)
    {
        await using var fixture = await FileFixture.CreateAsync();
        await PrepareLifecycleAsync(fixture.Seed.Context, complete ? RentalStatus.Active : RentalStatus.Approved);
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (first, second) = await RaceAsync(
            () => complete ? LifecycleService(one.Context).CompleteAsync(1, User("owner")) : LifecycleService(one.Context).ActivateAsync(1, User("owner")),
            () => complete ? LifecycleService(two.Context).CompleteAsync(1, User("owner")) : LifecycleService(two.Context).ActivateAsync(1, User("owner")));
        Assert.True(first.IsSuccess && second.IsSuccess);
        Assert.NotEqual(first.AlreadyApplied, second.AlreadyApplied);
        Assert.Equal(first.Value!.CompletedAtUtc, second.Value!.CompletedAtUtc);
        Assert.Equal(DateTime.UnixEpoch.AddDays(1), first.Value.DecisionAtUtc);
        Assert.Equal(complete ? RentalStatus.Completed : RentalStatus.Active, first.Value.Status);
        Assert.Equal(2, await fixture.Seed.Context.RentalRequests.CountAsync());
    }

    /// <summary>At the first rental day cancellation is already too late, and it cannot undo a simultaneous activation.</summary>
    [Fact]
    public async Task ConcurrentActivationAndCancellation_PreserveActiveRental()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await PrepareLifecycleAsync(fixture.Seed.Context, RentalStatus.Approved);
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (activation, cancellation) = await RaceAsync(() => LifecycleService(one.Context, 10).ActivateAsync(1, User("owner")),
            () => LifecycleService(two.Context, 10).CancelAsync(1, User("renter-one")));
        Assert.True(activation.IsSuccess);
        Assert.False(cancellation.IsSuccess);
        var saved = await fixture.Seed.Context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == 1);
        Assert.Equal(RentalStatus.Active, saved.Status);
        Assert.Equal(DateTime.UnixEpoch.AddDays(1), saved.DecisionAtUtc);
    }

    /// <summary>Approved-to-Active cannot temporarily release a reservation to an overlapping pending approval.</summary>
    [Fact]
    public async Task ConcurrentActivationAndOverlappingApproval_KeepReservation()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await PrepareLifecycleAsync(fixture.Seed.Context, RentalStatus.Approved);
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (activation, approval) = await RaceAsync(() => LifecycleService(one.Context, 10).ActivateAsync(1, User("owner")),
            () => LifecycleService(two.Context, 10).ApproveAsync(2, User("owner")));
        Assert.True(activation.IsSuccess);
        Assert.Equal("RentalRequest.ReservedDates", Assert.Single(approval.Errors).ResourceKey);
        Assert.Equal(RentalStatus.Pending, await fixture.Seed.Context.RentalRequests.Where(request => request.RentalRequestId == 2).Select(request => request.Status).SingleAsync());
    }

    /// <summary>A completion can never be undone by a concurrent replay of activation.</summary>
    [Fact]
    public async Task ConcurrentCompletionAndActivation_NeverRestoreActive()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await PrepareLifecycleAsync(fixture.Seed.Context, RentalStatus.Active);
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (completion, activation) = await RaceAsync(() => LifecycleService(one.Context).CompleteAsync(1, User("owner")),
            () => LifecycleService(two.Context).ActivateAsync(1, User("owner")));
        Assert.True(completion.IsSuccess);
        if (activation.IsSuccess) Assert.True(activation.AlreadyApplied);
        else Assert.Equal("RentalRequest.InvalidTransition", Assert.Single(activation.Errors).ResourceKey);
        var saved = await fixture.Seed.Context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == 1);
        Assert.Equal(RentalStatus.Completed, saved.Status);
        Assert.Equal(completion.Value!.CompletedAtUtc, saved.CompletedAtUtc);
        Assert.Equal(6250, saved.TotalPriceCents);
    }

    /// <summary>Activation retains availability protection regardless of which connection acquires the listing lock first.</summary>
    [Fact]
    public async Task ConcurrentActivationAndBlock_KeepAvailabilityProtected()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await PrepareLifecycleAsync(fixture.Seed.Context, RentalStatus.Approved);
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (activation, block) = await RaceAsync(() => LifecycleService(one.Context).ActivateAsync(1, User("owner")),
            () => new ListingService(two.Context, new LifecycleClock(15)).CreateAvailabilityBlockAsync(1, User("owner"),
                new(new(2026, 12, 11), new(2026, 12, 12))));
        Assert.True(activation.IsSuccess);
        Assert.Equal(ListingServiceStatus.Conflict, block.Status);
        Assert.False(await fixture.Seed.Context.AvailabilityBlocks.AnyAsync());
    }

    /// <summary>Availability changes serialize before or after completion and cannot bypass an active reservation before it is released.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCompletionAndAvailabilityEdit_ReleaseOnlyCompletedReservation(bool replace)
    {
        await using var fixture = await FileFixture.CreateAsync();
        await PrepareLifecycleAsync(fixture.Seed.Context, RentalStatus.Active);
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var listings = new ListingService(two.Context, new LifecycleClock(15));
        var (completed, edited) = await RaceAsync(() => LifecycleService(one.Context).CompleteAsync(1, User("owner")), async () =>
        {
            if (replace) return (await listings.ReplaceAvailabilityWindowsAsync(1, User("owner"), new[] {
                new ListingAvailabilityPeriod(new(2026, 12, 20), new(2027, 1, 1)) })).IsSuccess;
            return (await listings.CreateAvailabilityBlockAsync(1, User("owner"), new(new(2026, 12, 11), new(2026, 12, 12)))).IsSuccess;
        });
        Assert.True(completed.IsSuccess);
        var saved = await fixture.Seed.Context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == 1);
        Assert.Equal(RentalStatus.Completed, saved.Status);
        Assert.Equal(new DateOnly(2026, 12, 10), saved.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 15), saved.EndDate);
        Assert.Equal(DateTime.UnixEpoch.AddDays(1), saved.DecisionAtUtc);
        Assert.Equal(6250, saved.TotalPriceCents);
        if (!edited)
        {
            if (replace) Assert.True((await listings.ReplaceAvailabilityWindowsAsync(1, User("owner"), new[] {
                new ListingAvailabilityPeriod(new(2026, 12, 20), new(2027, 1, 1)) })).IsSuccess);
            else Assert.True((await listings.CreateAvailabilityBlockAsync(1, User("owner"), new(new(2026, 12, 11), new(2026, 12, 12)))).IsSuccess);
        }
        Assert.Empty(await fixture.Seed.Context.Reviews.ToListAsync());
    }

    /// <summary>Supplies lifecycle dates independently of the older pending-request race fixtures.</summary>
    private sealed class LifecycleClock : TimeProvider
    {
        private readonly int day;
        /// <summary>Retains the chosen UTC calendar boundary.</summary>
        public LifecycleClock(int day) => this.day = day;
        /// <summary>Returns the same deterministic instant to both concurrent callers.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 12, day, 18, 0, 0, TimeSpan.Zero);
    }
}
