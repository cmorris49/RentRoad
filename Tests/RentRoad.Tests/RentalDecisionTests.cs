using System.Data.Common;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Checks rental decision rules and recovery against private relational fixtures, never Azure.</summary>
public sealed partial class RentalDecisionTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly DecisionClock clock = new();
    private readonly DecisionFailures failures = new();
    private readonly CommitFailure commitFailure = new();
    private ListingTestDbContext context = null!;
    private RentalRequestService service = null!;

    /// <summary>Creates unrelated owners/renters, a published listing, and overlapping pending requests with snapshotted terms.</summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        context = new ListingTestDbContext(Options());
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new[] { "owner", "renter", "other-owner", "other-renter" }
            .Select(id => new ApplicationUser { Id = id, DisplayName = id }));
        context.Listings.Add(new Listing { ListingId = 1, OwnerId = "owner", Status = ListingStatus.Published,
            Title = "Private test listing", DailyPriceCents = 1500, CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch,
            AvailabilityWindows = new List<AvailabilityWindow> { new() { StartDate = Day(1), EndDate = Day(31) } } });
        context.RentalRequests.AddRange(Request(1, "renter", 10, 15), Request(2, "other-renter", 12, 16));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = Service(context);
    }

    /// <summary>Releases only the fixture context and private SQLite connection.</summary>
    public async Task DisposeAsync() { await context.DisposeAsync(); await connection.DisposeAsync(); }

    /// <summary>Creates provider options preserving production constraints and isolated failure injection.</summary>
    private DbContextOptions<ApplicationDbContext> Options(bool retry = false)
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>().AddInterceptors(failures, commitFailure);
        if (retry) builder.UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(dependencies => new DecisionRetryStrategy(dependencies)));
        else builder.UseSqlite(connection);
        return builder.Options;
    }

    /// <summary>Creates a service without application startup, credentials or external dependencies.</summary>
    private RentalRequestService Service(ApplicationDbContext database) => new(database, clock, NullLogger<RentalRequestService>.Instance);

    /// <summary>Provides deterministic future calendar dates.</summary>
    private static DateOnly Day(int day) => new(2026, 12, day);

    /// <summary>Creates an authenticated Identity-shaped test principal.</summary>
    private static ClaimsPrincipal User(string id) => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, "TestIdentity"));

    /// <summary>Creates synthetic request history only inside this disposable fixture.</summary>
    private static RentalRequest Request(int id, string renter, int first, int end) => new()
    {
        RentalRequestId = id, ListingId = 1, RenterId = renter, StartDate = Day(first), EndDate = Day(end),
        PickupTime = new TimeOnly(9, 30), ReturnTime = new TimeOnly(17, 45), DailyPriceAtRequestCents = 1250,
        TotalPriceCents = 1250 * (end - first), CreatedAtUtc = DateTime.UnixEpoch, Status = RentalStatus.Pending
    };

    /// <summary>Invokes the same public service contracts available to future MVC adapters.</summary>
    private Task<RentalRequestServiceResult> Act(string action, ClaimsPrincipal? user = null, int id = 1,
        RentalRequestService? target = null) => action switch
    {
        "approve" => (target ?? service).ApproveAsync(id, user ?? User("owner")),
        "decline" => (target ?? service).DeclineAsync(id, user ?? User("owner")),
        "activate" => (target ?? service).ActivateAsync(id, user ?? User("owner")),
        "complete" => (target ?? service).CompleteAsync(id, user ?? User("owner")),
        _ => (target ?? service).CancelAsync(id, user ?? User("renter"))
    };

    /// <summary>Loads committed terms without relying on a potentially stale caller tracker.</summary>
    private Task<RentalRequest> Stored(int id = 1) => context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == id);

    /// <summary>Changes fixture status only to represent states not yet implemented by application lifecycle services.</summary>
    private async Task SetStatus(RentalStatus status, int id = 1)
    {
        var request = await context.RentalRequests.SingleAsync(request => request.RentalRequestId == id);
        request.Status = status;
        request.DecisionAtUtc = status == RentalStatus.Pending ? null : DateTime.UnixEpoch.AddDays(1);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>Compares every immutable request term independently of the status/decision fields under test.</summary>
    private static void AssertTerms(RentalRequest before, RentalRequest after, bool compareCompletion = true)
    {
        Assert.Equal(before.RentalRequestId, after.RentalRequestId);
        Assert.Equal(before.ListingId, after.ListingId);
        Assert.Equal(before.RenterId, after.RenterId);
        Assert.Equal(before.StartDate, after.StartDate);
        Assert.Equal(before.EndDate, after.EndDate);
        Assert.Equal(before.PickupTime, after.PickupTime);
        Assert.Equal(before.ReturnTime, after.ReturnTime);
        Assert.Equal(before.DailyPriceAtRequestCents, after.DailyPriceAtRequestCents);
        Assert.Equal(before.TotalPriceCents, after.TotalPriceCents);
        Assert.Equal(before.CreatedAtUtc, after.CreatedAtUtc);
        if (compareCompletion) Assert.Equal(before.CompletedAtUtc, after.CompletedAtUtc);
    }

    /// <summary>Enforces the full status/action matrix, treating already-persisted targets as read-only observations.</summary>
    [Theory]
    [InlineData(RentalStatus.Pending, "approve", RentalStatus.Approved, true)]
    [InlineData(RentalStatus.Pending, "decline", RentalStatus.Declined, true)]
    [InlineData(RentalStatus.Pending, "cancel", RentalStatus.Cancelled, true)]
    [InlineData(RentalStatus.Approved, "approve", RentalStatus.Approved, true)]
    [InlineData(RentalStatus.Approved, "decline", RentalStatus.Approved, false)]
    [InlineData(RentalStatus.Approved, "cancel", RentalStatus.Cancelled, true)]
    [InlineData(RentalStatus.Declined, "approve", RentalStatus.Declined, false)]
    [InlineData(RentalStatus.Declined, "decline", RentalStatus.Declined, true)]
    [InlineData(RentalStatus.Declined, "cancel", RentalStatus.Declined, false)]
    [InlineData(RentalStatus.Active, "approve", RentalStatus.Active, false)]
    [InlineData(RentalStatus.Active, "decline", RentalStatus.Active, false)]
    [InlineData(RentalStatus.Active, "cancel", RentalStatus.Active, false)]
    [InlineData(RentalStatus.Completed, "approve", RentalStatus.Completed, false)]
    [InlineData(RentalStatus.Completed, "decline", RentalStatus.Completed, false)]
    [InlineData(RentalStatus.Completed, "cancel", RentalStatus.Completed, false)]
    [InlineData(RentalStatus.Cancelled, "approve", RentalStatus.Cancelled, false)]
    [InlineData(RentalStatus.Cancelled, "decline", RentalStatus.Cancelled, false)]
    [InlineData(RentalStatus.Cancelled, "cancel", RentalStatus.Cancelled, true)]
    public async Task Decisions_EnforceTransitionMatrix(RentalStatus start, string action, RentalStatus expected, bool success)
    {
        await SetStatus(start);
        var before = await Stored();
        var result = await Act(action);
        var after = await Stored();
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(expected, after.Status);
        AssertTerms(before, after);
        if (!success)
        {
            Assert.Equal(RentalRequestServiceStatus.Conflict, result.Status);
            Assert.Equal("RentalRequest.InvalidTransition", Assert.Single(result.Errors).ResourceKey);
            Assert.Null(result.Value);
            Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        }
        else
        {
            Assert.Equal(start == expected, result.AlreadyApplied);
            Assert.False(result.AlreadyPending);
            Assert.Equal(action == "cancel" || start == expected ? before.DecisionAtUtc : clock.GetUtcNow().UtcDateTime, after.DecisionAtUtc);
            Assert.Equal(2, await context.RentalRequests.CountAsync());
        }
    }

    /// <summary>Does not overwrite snapshotted prices after the listing price changes or automatically decline overlapping pending requests.</summary>
    [Fact]
    public async Task Approve_PreservesTermsAndOtherPendingRequests()
    {
        var before = await Stored();
        var listing = await context.Listings.SingleAsync(); listing.DailyPriceCents = 9999;
        await context.SaveChangesAsync();
        var result = await Act("approve");
        Assert.True(result.IsSuccess);
        AssertTerms(before, result.Value!);
        Assert.Equal(RentalStatus.Pending, (await Stored(2)).Status);
        Assert.Equal(DateTimeKind.Utc, (await Stored()).DecisionAtUtc!.Value.Kind);
    }

    /// <summary>Repeating an authorized operation observes persisted state without rewriting its decision timestamp.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task RepeatedDecision_DoesNotWriteAgain(string action)
    {
        Assert.True((await Act(action)).IsSuccess);
        var before = await Stored();
        clock.Advance();
        var result = await Act(action);
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        var after = await Stored();
        AssertTerms(before, after);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        Assert.Equal(1, failures.UpdateCount);
    }

    /// <summary>All public mutation methods reject absent, unauthenticated or incomplete identities.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Decisions_RequireAuthentication(string action)
    {
        foreach (var user in new ClaimsPrincipal?[] { null, new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") })),
            new(new ClaimsIdentity(Array.Empty<Claim>(), "TestIdentity")) })
        {
            var result = action switch
            {
                "approve" => await service.ApproveAsync(1, user), "decline" => await service.DeclineAsync(1, user), _ => await service.CancelAsync(1, user)
            };
            Assert.Equal(RentalRequestServiceStatus.Unauthenticated, result.Status);
            Assert.Null(result.Value);
        }
        Assert.Equal(RentalStatus.Pending, (await Stored()).Status);
    }

    /// <summary>Owners cannot cancel on a renter's behalf, and renters or unrelated owners cannot decide another owner's request.</summary>
    [Theory]
    [InlineData("approve", "renter")]
    [InlineData("decline", "renter")]
    [InlineData("approve", "other-owner")]
    [InlineData("decline", "other-owner")]
    [InlineData("cancel", "owner")]
    [InlineData("cancel", "other-renter")]
    public async Task Decisions_HideUnauthorizedResources(string action, string actor)
    {
        var denied = await Act(action, User(actor));
        var missing = await Act(action, User(actor), 999);
        Assert.Equal(RentalRequestServiceStatus.NotFound, denied.Status);
        Assert.Equal(missing.Status, denied.Status);
        Assert.Equal(missing.Errors, denied.Errors);
        Assert.Null(denied.Value);
        Assert.Equal(RentalStatus.Pending, (await Stored()).Status);
    }

    /// <summary>Rejects nonpositive request identifiers with localized field-specific errors.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Decisions_ValidateIds(string action)
    {
        var result = await Act(action, id: 0);
        Assert.Equal(RentalRequestServiceStatus.ValidationFailed, result.Status);
        Assert.Equal("RentalRequest.InvalidRequestId", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Rechecks publication status at approval time rather than trusting the earlier valid pending submission.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Unavailable)]
    [InlineData(ListingStatus.Archived)]
    public async Task Approve_RejectsUnpublishedListings(ListingStatus status)
    {
        var listing = await context.Listings.SingleAsync(); listing.Status = status;
        await context.SaveChangesAsync();
        var result = await Act("approve");
        Assert.Equal("RentalRequest.ListingNotPublished", Assert.Single(result.Errors).ResourceKey);
        Assert.Equal(RentalStatus.Pending, (await Stored()).Status);
    }

    /// <summary>Declining and cancelling pending history remain possible after a listing is archived and its availability is removed.</summary>
    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task NonReservationDecisions_DoNotRequirePublishedAvailability(string action)
    {
        var listing = await context.Listings.SingleAsync(); listing.Status = ListingStatus.Archived;
        context.AvailabilityWindows.RemoveRange(context.AvailabilityWindows);
        await context.SaveChangesAsync();
        Assert.True((await Act(action)).IsSuccess);
    }

    /// <summary>Rejects past starts for approval but allows the current UTC calendar date.</summary>
    [Theory]
    [InlineData(9, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task Approve_RespectsStartDate(int today, bool allowed)
    {
        clock.SetDay(today);
        var result = await Act("approve");
        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed) Assert.Equal("RentalRequest.ApprovalTooLate", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Approved cancellation is allowed only before the first UTC rental day; pending cancellation remains allowed after it.</summary>
    [Theory]
    [InlineData(RentalStatus.Approved, 9, true)]
    [InlineData(RentalStatus.Approved, 10, false)]
    [InlineData(RentalStatus.Approved, 11, false)]
    [InlineData(RentalStatus.Pending, 11, true)]
    public async Task Cancel_RespectsStartBoundary(RentalStatus status, int today, bool allowed)
    {
        await SetStatus(status); clock.SetDay(today);
        var before = await Stored();
        var result = await Act("cancel");
        Assert.Equal(allowed, result.IsSuccess);
        var after = await Stored();
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        if (!allowed) Assert.Equal("RentalRequest.CancellationTooLate", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Blocks new approvals when current windows no longer fully cover the requested period.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approve_RechecksWindowCoverage(bool gap)
    {
        context.AvailabilityWindows.RemoveRange(context.AvailabilityWindows);
        if (gap) context.AvailabilityWindows.AddRange(new AvailabilityWindow { ListingId = 1, StartDate = Day(1), EndDate = Day(12) },
            new AvailabilityWindow { ListingId = 1, StartDate = Day(13), EndDate = Day(31) });
        await context.SaveChangesAsync();
        var result = await Act("approve");
        Assert.Equal("RentalRequest.OutsideAvailability", Assert.Single(result.Errors).ResourceKey);
        Assert.Equal(RentalStatus.Pending, (await Stored()).Status);
    }

    /// <summary>Rechecks a block added through the existing owner service after the original pending request.</summary>
    [Fact]
    public async Task Approve_CoordinatesWithRealAvailabilityService()
    {
        var listingService = new ListingService(context, clock);
        var block = await listingService.CreateAvailabilityBlockAsync(1, User("owner"), new(Day(11), Day(12), "Owner private note"));
        Assert.True(block.IsSuccess);
        var rejected = await Act("approve");
        Assert.Equal("RentalRequest.BlockedDates", Assert.Single(rejected.Errors).ResourceKey);
        Assert.True((await listingService.RemoveAvailabilityBlockAsync(1, block.Value!.AvailabilityBlockId, User("owner"))).IsSuccess);
        Assert.True((await Act("approve")).IsSuccess);
        var conflict = await listingService.CreateAvailabilityBlockAsync(1, User("owner"), new(Day(11), Day(12)));
        Assert.Equal(ListingServiceStatus.Conflict, conflict.Status);
        Assert.True((await Act("cancel")).IsSuccess);
        Assert.True((await listingService.CreateAvailabilityBlockAsync(1, User("owner"), new(Day(11), Day(12)))).IsSuccess);
    }

    /// <summary>Excludes only actual approved/active intersections and permits adjacent reservations.</summary>
    [Theory]
    [InlineData(RentalStatus.Approved, 5, 10, true)]
    [InlineData(RentalStatus.Approved, 15, 20, true)]
    [InlineData(RentalStatus.Approved, 11, 14, false)]
    [InlineData(RentalStatus.Approved, 8, 20, false)]
    [InlineData(RentalStatus.Approved, 8, 12, false)]
    [InlineData(RentalStatus.Approved, 14, 20, false)]
    [InlineData(RentalStatus.Active, 5, 10, true)]
    [InlineData(RentalStatus.Active, 15, 20, true)]
    [InlineData(RentalStatus.Active, 11, 14, false)]
    [InlineData(RentalStatus.Active, 8, 20, false)]
    [InlineData(RentalStatus.Active, 8, 12, false)]
    [InlineData(RentalStatus.Active, 14, 20, false)]
    public async Task Approve_ProtectsReservations(RentalStatus status, int start, int end, bool allowed)
    {
        var other = await context.RentalRequests.SingleAsync(request => request.RentalRequestId == 2);
        other.Status = status; other.StartDate = Day(start); other.EndDate = Day(end);
        await context.SaveChangesAsync(); context.ChangeTracker.Clear();
        var result = await Act("approve");
        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed) Assert.Equal("RentalRequest.ReservedDates", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Cancelled rentals no longer prevent an overlapping pending request from being approved.</summary>
    [Fact]
    public async Task Cancel_ReleasesReservation()
    {
        await SetStatus(RentalStatus.Approved);
        Assert.False((await Act("approve", id: 2)).IsSuccess);
        var before = await Stored();
        Assert.True((await Act("cancel")).IsSuccess);
        Assert.True((await Act("approve", id: 2)).IsSuccess);
        AssertTerms(before, await Stored());
        Assert.Equal(before.DecisionAtUtc, (await Stored()).DecisionAtUtc);
    }

    /// <summary>Own transactions are not joined or committed by a service mutation.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Decisions_RejectCallerTransactions(string action)
    {
        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await Act(action);
        Assert.Equal(RentalRequestServiceStatus.Conflict, result.Status);
        Assert.Same(transaction, context.Database.CurrentTransaction);
    }

    /// <summary>Restores database state after a command succeeds but fails before commit.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Decisions_RollBackFailedUpdates(string action)
    {
        var before = await Stored(); failures.AfterUpdate = new SqliteException("Synthetic post-update failure.", 10);
        var result = await Act(action);
        Assert.Equal(RentalRequestServiceStatus.PersistenceFailed, result.Status);
        Assert.Equal("RentalRequest.DecisionUnconfirmed", Assert.Single(result.Errors).ResourceKey);
        var after = await Stored();
        AssertTerms(before, after);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc);
        Assert.False(context.ChangeTracker.HasChanges());
    }

    /// <summary>After a lost commit acknowledgement the authorized read verifies success without issuing another update.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Decisions_VerifyUnconfirmedCommit(string action)
    {
        commitFailure.Enabled = true;
        var result = await Act(action);
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        var before = await Stored(); clock.Advance();
        Assert.True((await Act(action)).AlreadyApplied);
        Assert.Equal(before.DecisionAtUtc, (await Stored()).DecisionAtUtc);
        Assert.Equal(1, failures.UpdateCount);
    }

    /// <summary>Retries the complete rolled-back unit with a fresh tracker instead of reusing mutated state.</summary>
    [Fact]
    public async Task Decisions_RetryFreshTransaction()
    {
        failures.AfterUpdate = new TimeoutException("Synthetic transient decision failure.");
        await using var retryContext = new ListingTestDbContext(Options(retry: true));
        var result = await Act("approve", target: Service(retryContext));
        Assert.True(result.IsSuccess);
        Assert.Equal(2, failures.UpdateCount);
        Assert.Equal(RentalStatus.Approved, (await Stored()).Status);
    }

    /// <summary>Provider retries after an acknowledged database commit observe the target status instead of issuing a second transition.</summary>
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Decisions_ProviderRetryVerifiesCommittedState(string action)
    {
        commitFailure.Enabled = true;
        commitFailure.Failure = new TimeoutException("Synthetic transient commit acknowledgement failure.");
        await using var retryContext = new ListingTestDbContext(Options(retry: true));
        var result = await Act(action, target: Service(retryContext));
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        Assert.Equal(1, failures.UpdateCount);
        Assert.Equal(result.Value!.DecisionAtUtc, (await Stored()).DecisionAtUtc);
    }

    /// <summary>A retry cannot restore an approval after another operation has already cancelled the committed request.</summary>
    [Fact]
    public async Task Decisions_RetryDoesNotOverwriteNewerTransition()
    {
        commitFailure.Enabled = true;
        commitFailure.Failure = new TimeoutException("Synthetic lost approval acknowledgement.");
        commitFailure.AfterCommit = async () =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE RentalRequests SET Status = 5 WHERE RentalRequestId = 1";
            await command.ExecuteNonQueryAsync();
        };
        await using var retryContext = new ListingTestDbContext(Options(retry: true));
        var result = await Act("approve", target: Service(retryContext));
        Assert.Equal(RentalRequestServiceStatus.Conflict, result.Status);
        Assert.Equal("RentalRequest.InvalidTransition", Assert.Single(result.Errors).ResourceKey);
        Assert.Equal(RentalStatus.Cancelled, (await Stored()).Status);
        Assert.Equal(1, failures.UpdateCount);
    }

    /// <summary>A failed conditional update reports a concurrency conflict rather than overwriting a changed status.</summary>
    [Fact]
    public async Task Decisions_CheckConditionalUpdateCount()
    {
        failures.SuppressUpdate = true;
        var result = await Act("approve");
        Assert.Equal(RentalRequestServiceStatus.ConcurrencyFailed, result.Status);
        Assert.Equal(RentalStatus.Pending, (await Stored()).Status);
        Assert.Null(result.Value);
    }

    /// <summary>Detached service reads ignore a stale tracked request and do not save unrelated caller changes.</summary>
    [Fact]
    public async Task Decisions_UseCommittedState()
    {
        var tracked = await context.RentalRequests.SingleAsync(request => request.RentalRequestId == 1);
        tracked.TotalPriceCents = 9999;
        var result = await Act("approve");
        Assert.True(result.IsSuccess);
        Assert.Equal(6250, result.Value!.TotalPriceCents);
        Assert.Equal(9999, tracked.TotalPriceCents);
        Assert.True(context.ChangeTracker.HasChanges());
        Assert.Equal(6250, (await Stored()).TotalPriceCents);
        context.ChangeTracker.Clear();
    }

    /// <summary>Checks new error keys resolve through the existing catalogue rather than an independent message system.</summary>
    [Fact]
    public void DecisionErrors_AreLocalized()
    {
        foreach (var key in new[] { "SignInToManage", "InvalidRequestId", "RequestUnavailable", "InvalidTransition", "CancellationTooLate",
            "ApprovalTooLate", "ConcurrentChange", "DecisionUnconfirmed" })
        {
            var error = new RentalRequestError("Status", "RentalRequest." + key);
            Assert.NotEqual(error.ResourceKey, error.Message);
            Assert.Equal(SharedResource.Get(error.ResourceKey), error.Message);
        }
    }

    /// <summary>Supplies deterministic UTC decision boundaries for these tests.</summary>
    private sealed class DecisionClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);
        /// <summary>Returns the fixture's current instant.</summary>
        public override DateTimeOffset GetUtcNow() => now;
        /// <summary>Advances time without changing a saved timestamp.</summary>
        public void Advance() => now = now.AddHours(1);
        /// <summary>Sets an exact UTC instant for midnight boundary assertions.</summary>
        public void SetInstant(DateTimeOffset instant) => now = instant;
        /// <summary>Moves the calendar boundary for date-specific lifecycle tests.</summary>
        public void SetDay(int day) => now = new(2026, 12, day, 18, 0, 0, TimeSpan.Zero);
    }

    /// <summary>Injects private command failures without changing real SQL data or application models.</summary>
    private sealed class DecisionFailures : DbCommandInterceptor
    {
        public Exception? AfterUpdate { get; set; }
        public bool SuppressUpdate { get; set; }
        public int UpdateCount { get; private set; }
        /// <summary>Identifies only conditional rental status updates.</summary>
        private static bool IsDecision(DbCommand command) => command.CommandText.Contains("UPDATE \"RentalRequests\"", StringComparison.Ordinal);
        /// <summary>Simulates a status predicate that no longer matches the saved row.</summary>
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) => IsDecision(command) && SuppressUpdate
                ? ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0)) : ValueTask.FromResult(result);
        /// <summary>Fails after the SQL update but before transaction commit to verify rollback/retry behavior.</summary>
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (IsDecision(command))
            {
                UpdateCount++;
                var failure = AfterUpdate; AfterUpdate = null;
                if (failure is not null) throw failure;
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Simulates commit acknowledgement loss after the private database has already persisted the transition.</summary>
    private sealed class CommitFailure : DbTransactionInterceptor
    {
        public bool Enabled { get; set; }
        public Exception? Failure { get; set; }
        public Func<Task>? AfterCommit { get; set; }
        /// <summary>Throws once after a successful commit so the service must verify instead of assuming rollback.</summary>
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Enabled)
            {
                Enabled = false;
                if (AfterCommit is not null) await AfterCommit();
                throw Failure ?? new SqliteException("Synthetic lost decision acknowledgement.", 10);
            }
        }
    }

    /// <summary>Exercises the production retry delegate without requiring a real SQL Server outage.</summary>
    private sealed class DecisionRetryStrategy : ExecutionStrategy
    {
        /// <summary>Allows one immediate retry exclusively for the injected timeout.</summary>
        public DecisionRetryStrategy(ExecutionStrategyDependencies dependencies) : base(dependencies, 1, TimeSpan.Zero) { }
        /// <summary>Treats only the injected timeout as transient.</summary>
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }
}
