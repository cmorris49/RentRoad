using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

public sealed partial class RentalDecisionTests
{
    /// <summary>Initializes an eligible lifecycle source state using deterministic dates and a pre-existing owner decision timestamp.</summary>
    private async Task PrepareLifecycleAsync(string action)
    {
        await SetStatus(action == "activate" ? RentalStatus.Approved : RentalStatus.Active);
        clock.SetDay(15);
    }

    /// <summary>Both owner confirmations preserve original terms and approval history, updating only the appropriate lifecycle fields.</summary>
    [Theory]
    [InlineData("activate", RentalStatus.Active)]
    [InlineData("complete", RentalStatus.Completed)]
    public async Task Lifecycle_PreservesTermsAndSetsCompletionOnlyWhenNeeded(string action, RentalStatus expected)
    {
        await PrepareLifecycleAsync(action);
        var before = await Stored();
        var result = await Act(action);
        Assert.True(result.IsSuccess);
        Assert.False(result.AlreadyApplied);
        Assert.False(result.AlreadyPending);
        var after = await Stored();
        Assert.Equal(expected, after.Status);
        AssertTerms(before, after, compareCompletion: action != "complete");
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        Assert.Equal(action == "complete" ? clock.GetUtcNow().UtcDateTime : before.CompletedAtUtc, after.CompletedAtUtc);
        Assert.Equal(after.CompletedAtUtc, result.Value!.CompletedAtUtc);
        if (action == "complete") Assert.Equal(DateTimeKind.Utc, after.CompletedAtUtc!.Value.Kind);
        Assert.Equal(2, await context.RentalRequests.CountAsync());
        Assert.Equal(RentalStatus.Pending, (await Stored(2)).Status);
        Assert.Empty(await context.Reviews.ToListAsync());
        Assert.Empty(context.ChangeTracker.Entries<RentalRequest>());
    }

    /// <summary>Rejects every unsupported source state and observes an already-persisted target without creating another transition.</summary>
    [Theory]
    [InlineData("activate", RentalStatus.Pending, false)]
    [InlineData("activate", RentalStatus.Approved, true)]
    [InlineData("activate", RentalStatus.Active, true)]
    [InlineData("activate", RentalStatus.Completed, false)]
    [InlineData("activate", RentalStatus.Declined, false)]
    [InlineData("activate", RentalStatus.Cancelled, false)]
    [InlineData("complete", RentalStatus.Pending, false)]
    [InlineData("complete", RentalStatus.Approved, false)]
    [InlineData("complete", RentalStatus.Active, true)]
    [InlineData("complete", RentalStatus.Completed, true)]
    [InlineData("complete", RentalStatus.Declined, false)]
    [InlineData("complete", RentalStatus.Cancelled, false)]
    public async Task Lifecycle_EnforcesSourceAndTerminalStates(string action, RentalStatus status, bool allowed)
    {
        await SetStatus(status); clock.SetDay(15);
        if (status == RentalStatus.Completed)
        {
            var request = await context.RentalRequests.SingleAsync(request => request.RentalRequestId == 1);
            request.CompletedAtUtc = DateTime.UnixEpoch.AddDays(2);
            await context.SaveChangesAsync(); context.ChangeTracker.Clear();
        }
        var before = await Stored();
        var target = action == "activate" ? RentalStatus.Active : RentalStatus.Completed;
        var result = await Act(action);
        Assert.Equal(allowed, result.IsSuccess);
        var after = await Stored();
        Assert.Equal(allowed ? target : status, after.Status);
        AssertTerms(before, after, compareCompletion: !(allowed && status != target && action == "complete"));
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        if (!allowed)
        {
            Assert.Equal(RentalRequestServiceStatus.Conflict, result.Status);
            Assert.Equal("RentalRequest.InvalidTransition", Assert.Single(result.Errors).ResourceKey);
            Assert.Null(result.Value);
        }
        else Assert.Equal(status == target, result.AlreadyApplied);
    }

    /// <summary>Activation uses the inclusive first UTC calendar day with no upper deadline, independently of pickup time.</summary>
    [Theory]
    [InlineData(9, 23, 59, false)]
    [InlineData(10, 0, 0, true)]
    [InlineData(10, 23, 59, true)]
    [InlineData(15, 0, 0, true)]
    [InlineData(20, 18, 0, true)]
    public async Task Activate_EnforcesFirstDayAndAllowsOverdue(int day, int hour, int minute, bool allowed)
    {
        await SetStatus(RentalStatus.Approved);
        clock.SetInstant(new(2026, 12, day, hour, minute, 0, TimeSpan.Zero));
        var before = await Stored();
        var result = await Act("activate");
        Assert.Equal(allowed, result.IsSuccess);
        var after = await Stored();
        AssertTerms(before, after);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        if (!allowed)
        {
            Assert.Equal(RentalStatus.Approved, after.Status);
            var error = Assert.Single(result.Errors);
            Assert.Equal("StartDate", error.Field);
            Assert.Equal("RentalRequest.ActivationTooEarly", error.ResourceKey);
        }
    }

    /// <summary>Completion waits until the exclusive end boundary, including midnight, and remains available for overdue returns.</summary>
    [Theory]
    [InlineData(10, 12, 0, false)]
    [InlineData(14, 23, 59, false)]
    [InlineData(15, 0, 0, true)]
    [InlineData(15, 23, 59, true)]
    [InlineData(20, 18, 0, true)]
    public async Task Complete_EnforcesExclusiveEndAndAllowsOverdue(int day, int hour, int minute, bool allowed)
    {
        await SetStatus(RentalStatus.Active);
        clock.SetInstant(new(2026, 12, day, hour, minute, 0, TimeSpan.Zero));
        var before = await Stored();
        var result = await Act("complete");
        Assert.Equal(allowed, result.IsSuccess);
        var after = await Stored();
        AssertTerms(before, after, compareCompletion: !allowed);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        if (!allowed)
        {
            Assert.Equal(RentalStatus.Active, after.Status);
            var error = Assert.Single(result.Errors);
            Assert.Equal("EndDate", error.Field);
            Assert.Equal("RentalRequest.CompletionTooEarly", error.ResourceKey);
            Assert.Null(after.CompletedAtUtc);
        }
        else Assert.Equal(clock.GetUtcNow().UtcDateTime, after.CompletedAtUtc);
    }

    /// <summary>An overdue Approved rental is processed manually through both established transitions without changing scheduled dates.</summary>
    [Fact]
    public async Task Lifecycle_ProcessesOverdueApprovedRentalWithoutShortcut()
    {
        await SetStatus(RentalStatus.Approved); clock.SetDay(20);
        var listing = await context.Listings.SingleAsync(); listing.Status = ListingStatus.Archived;
        await context.SaveChangesAsync(); context.ChangeTracker.Clear();
        var before = await Stored();
        Assert.False((await Act("complete")).IsSuccess);
        Assert.True((await Act("activate")).IsSuccess);
        Assert.True((await Act("complete")).IsSuccess);
        var after = await Stored();
        Assert.Equal(RentalStatus.Completed, after.Status);
        AssertTerms(before, after, compareCompletion: false);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, after.CompletedAtUtc);
        Assert.Null(after.Review);
    }

    /// <summary>Authorized repeats are read-only and retain all timestamps even after the clock advances.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_RepeatsDoNotOverwriteHistory(string action)
    {
        await PrepareLifecycleAsync(action);
        Assert.True((await Act(action)).IsSuccess);
        var before = await Stored(); clock.Advance();
        var result = await Act(action);
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        var after = await Stored();
        AssertTerms(before, after);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        Assert.Equal(1, failures.UpdateCount);
    }

    /// <summary>Missing and unrelated owners/renters receive the same opaque response and cannot change private rental history.</summary>
    [Theory]
    [InlineData("activate", "renter")]
    [InlineData("activate", "other-owner")]
    [InlineData("activate", "other-renter")]
    [InlineData("complete", "renter")]
    [InlineData("complete", "other-owner")]
    [InlineData("complete", "other-renter")]
    public async Task Lifecycle_PreservesOwnerAuthorizationAndPrivacy(string action, string actor)
    {
        await PrepareLifecycleAsync(action);
        var before = await Stored();
        var denied = await Act(action, User(actor));
        var missing = await Act(action, User(actor), 999);
        Assert.Equal(RentalRequestServiceStatus.NotFound, denied.Status);
        Assert.Equal(missing.Errors, denied.Errors);
        Assert.Null(denied.Value);
        Assert.Equal(before.Status, (await Stored()).Status);
    }

    /// <summary>Anonymous or incomplete identities cannot confirm lifecycle events.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_RequiresAuthenticatedIdentity(string action)
    {
        await PrepareLifecycleAsync(action);
        foreach (var actor in new ClaimsPrincipal?[] { null, new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") })),
            new(new ClaimsIdentity(Array.Empty<Claim>(), "TestIdentity")) })
        {
            var result = action == "activate" ? await service.ActivateAsync(1, actor) : await service.CompleteAsync(1, actor);
            Assert.Equal(RentalRequestServiceStatus.Unauthenticated, result.Status);
            Assert.Null(result.Value);
        }
    }

    /// <summary>The authenticated identity rather than an earlier unauthenticated ownership claim controls access.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_IgnoresUnauthenticatedOwnerClaims(string action)
    {
        await PrepareLifecycleAsync(action);
        var actor = new ClaimsPrincipal(new[] { new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") }), User("renter").Identities.Single() });
        Assert.Equal(RentalRequestServiceStatus.NotFound, (await Act(action, actor)).Status);
    }

    /// <summary>Rejects invalid IDs through the existing validation result contract.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_ValidatesRequestId(string action)
    {
        var result = await Act(action, id: 0);
        Assert.Equal(RentalRequestServiceStatus.ValidationFailed, result.Status);
        Assert.Equal("RentalRequest.InvalidRequestId", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Active rentals retain reservation protection and cannot be cancelled; completion releases only their original reservation.</summary>
    [Fact]
    public async Task Lifecycle_PreservesAndReleasesReservationProtection()
    {
        await SetStatus(RentalStatus.Approved); clock.SetDay(10);
        var listings = new ListingService(context, clock);
        var blocked = new ListingAvailabilityBlockUpdate(Day(11), Day(12));
        Assert.False((await listings.CreateAvailabilityBlockAsync(1, User("owner"), blocked)).IsSuccess);
        Assert.True((await Act("activate")).IsSuccess);
        Assert.False((await listings.CreateAvailabilityBlockAsync(1, User("owner"), blocked)).IsSuccess);
        Assert.Equal("RentalRequest.InvalidTransition", Assert.Single((await Act("cancel")).Errors).ResourceKey);
        clock.SetDay(15);
        Assert.True((await Act("complete")).IsSuccess);
        Assert.True((await listings.CreateAvailabilityBlockAsync(1, User("owner"), blocked)).IsSuccess);
        var request = await Stored();
        Assert.Equal(RentalStatus.Completed, request.Status);
        Assert.Equal(Day(10), request.StartDate);
        Assert.Equal(Day(15), request.EndDate);
        Assert.Empty(await context.Reviews.ToListAsync());
    }

    /// <summary>A failed update rolls back status and completion time without altering prior approval history.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_RollsBackFailedUpdate(string action)
    {
        await PrepareLifecycleAsync(action);
        var before = await Stored(); failures.AfterUpdate = new SqliteException("Synthetic lifecycle update failure.", 10);
        var result = await Act(action);
        Assert.Equal(RentalRequestServiceStatus.PersistenceFailed, result.Status);
        var after = await Stored();
        AssertTerms(before, after);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
    }

    /// <summary>Retries failed units using fresh state and commits only one lifecycle transition.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_RetriesRolledBackUpdate(string action)
    {
        await PrepareLifecycleAsync(action);
        var before = await Stored(); failures.AfterUpdate = new TimeoutException("Synthetic transient lifecycle failure.");
        await using var retryContext = new ListingTestDbContext(Options(retry: true));
        var result = await Act(action, target: Service(retryContext));
        Assert.True(result.IsSuccess);
        Assert.Equal(2, failures.UpdateCount);
        Assert.Equal(before.DecisionAtUtc, result.Value!.DecisionAtUtc);
        Assert.Equal(action == "complete" ? clock.GetUtcNow().UtcDateTime : before.CompletedAtUtc, result.Value.CompletedAtUtc);
    }

    /// <summary>A lost commit acknowledgement is resolved by an authorized read without another update.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_VerifiesAmbiguousCommit(string action)
    {
        await PrepareLifecycleAsync(action);
        var before = await Stored(); commitFailure.Enabled = true;
        var result = await Act(action);
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        Assert.Equal(before.DecisionAtUtc, result.Value!.DecisionAtUtc);
        Assert.Equal(1, failures.UpdateCount);
    }

    /// <summary>Provider retries after a committed operation preserve the saved timestamp and skip the transition update.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_ProviderRetryAfterCommitIsReadOnly(string action)
    {
        await PrepareLifecycleAsync(action);
        var expectedTime = clock.GetUtcNow().UtcDateTime;
        commitFailure.Enabled = true; commitFailure.Failure = new TimeoutException("Synthetic lifecycle acknowledgement loss.");
        commitFailure.AfterCommit = () => { clock.Advance(); return Task.CompletedTask; };
        await using var retryContext = new ListingTestDbContext(Options(retry: true));
        var result = await Act(action, target: Service(retryContext));
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        Assert.Equal(1, failures.UpdateCount);
        if (action == "complete") Assert.Equal(expectedTime, result.Value!.CompletedAtUtc);
    }

    /// <summary>A retried activation never restores Active after another operation has completed the rental.</summary>
    [Fact]
    public async Task Activate_RetryCannotOverwriteNewerCompletion()
    {
        await PrepareLifecycleAsync("activate");
        commitFailure.Enabled = true; commitFailure.Failure = new TimeoutException("Synthetic activation acknowledgement loss.");
        commitFailure.AfterCommit = async () =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE RentalRequests SET Status = 4, CompletedAtUtc = '2026-12-15 18:00:00' WHERE RentalRequestId = 1";
            await command.ExecuteNonQueryAsync();
        };
        await using var retryContext = new ListingTestDbContext(Options(retry: true));
        var result = await Act("activate", target: Service(retryContext));
        Assert.Equal(RentalRequestServiceStatus.Conflict, result.Status);
        var saved = await Stored();
        Assert.Equal(RentalStatus.Completed, saved.Status);
        Assert.NotNull(saved.CompletedAtUtc);
        Assert.Equal(1, failures.UpdateCount);
    }

    /// <summary>Conditional-update failures do not report success or change lifecycle timestamps.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_ConditionalUpdateProtectsState(string action)
    {
        await PrepareLifecycleAsync(action); var before = await Stored(); failures.SuppressUpdate = true;
        var result = await Act(action);
        Assert.Equal(RentalRequestServiceStatus.ConcurrencyFailed, result.Status);
        var after = await Stored(); AssertTerms(before, after);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
    }

    /// <summary>Caller-owned transactions remain outside lifecycle units of work.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_RejectsCallerTransactions(string action)
    {
        await PrepareLifecycleAsync(action);
        await using var transaction = await context.Database.BeginTransactionAsync();
        Assert.Equal(RentalRequestServiceStatus.Conflict, (await Act(action)).Status);
        Assert.Same(transaction, context.Database.CurrentTransaction);
    }

    /// <summary>Cancellation tokens stop lifecycle operations without mutating request history.</summary>
    [Theory]
    [InlineData("activate")]
    [InlineData("complete")]
    public async Task Lifecycle_HonorsCancellation(string action)
    {
        await PrepareLifecycleAsync(action); var before = await Stored();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => action == "activate"
            ? service.ActivateAsync(1, User("owner"), cancelled.Token) : service.CompleteAsync(1, User("owner"), cancelled.Token));
        AssertTerms(before, await Stored());
        Assert.Equal(before.Status, (await Stored()).Status);
    }

    /// <summary>Only two new structured date errors are required; their wording comes from the shared catalogue.</summary>
    [Theory]
    [InlineData("ActivationTooEarly", "StartDate")]
    [InlineData("CompletionTooEarly", "EndDate")]
    public void Lifecycle_ErrorsUseSharedResources(string key, string field)
    {
        var error = new RentalRequestError(field, "RentalRequest." + key);
        Assert.NotEqual(error.ResourceKey, error.Message);
        Assert.Equal(SharedResource.Get(error.ResourceKey), error.Message);
        Assert.Equal(field, error.Field);
    }
}
