using System.Data.Common;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises rental submissions against a private relational database without application startup, secrets or Azure.</summary>
public sealed partial class RentalRequestServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly FixedClock clock = new();
    private readonly RentalSaveFailure failure = new();
    private readonly RentalCommitFailure commitFailure = new();
    private ListingTestDbContext context = null!;
    private RentalRequestService service = null!;

    /// <summary>Creates isolated production constraints and minimal fictional accounts and listing availability.</summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).AddInterceptors(failure, commitFailure).Options;
        context = new ListingTestDbContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" },
            new ApplicationUser { Id = "renter", DisplayName = "Renter" }, new ApplicationUser { Id = "other", DisplayName = "Other" });
        context.Listings.Add(new Listing
        {
            ListingId = 1, OwnerId = "owner", Status = ListingStatus.Published, DailyPriceCents = 1250,
            Title = "Test camera", CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch,
            AvailabilityWindows = new List<AvailabilityWindow> { new() { StartDate = Day(1), EndDate = Day(31) } }
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = Service(context);
    }

    /// <summary>Releases only the private context and in-memory connection.</summary>
    public async Task DisposeAsync() { await context.DisposeAsync(); await connection.DisposeAsync(); }

    /// <summary>Creates the service using the fixed clock and a nonpersistent logger.</summary>
    private RentalRequestService Service(ApplicationDbContext database) => new(database, clock, NullLogger<RentalRequestService>.Instance);

    /// <summary>Provides future calendar boundaries without parsing culture-sensitive strings.</summary>
    private static DateOnly Day(int day) => new(2026, 12, day);

    /// <summary>Creates a genuine authenticated identity solely within the isolated test boundary.</summary>
    private static ClaimsPrincipal Renter(string id = "renter") => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, "TestIdentity"));

    /// <summary>Supplies a common half-open five-day rental with informational times.</summary>
    private static RentalRequestCreate Input() => new(1, Day(10), Day(15), new TimeOnly(9, 30), new TimeOnly(18, 0));

    /// <summary>Ensures every expected rejection has localized structured feedback and no request insertion.</summary>
    private async Task RejectAsync(RentalRequestServiceResult result, RentalRequestServiceStatus status, string resourceKey)
    {
        Assert.Equal(status, result.Status);
        Assert.False(result.IsSuccess);
        Assert.All(result.Errors, error => Assert.NotEqual(error.ResourceKey, error.Message));
        Assert.Null(result.Value);
        Assert.False(result.AlreadyPending);
        Assert.Contains(result.Errors, error => error.ResourceKey == resourceKey && error.Message == SharedResource.Get(resourceKey));
        Assert.Empty(await context.RentalRequests.AsNoTracking().ToListAsync());
    }

    /// <summary>Persists pending state, FK relationships, calendar dates, exact prices and only the creation timestamp.</summary>
    [Fact]
    public async Task Create_PersistsExpectedInitialTerms()
    {
        var result = await service.CreateAsync(Renter(), Input());
        Assert.True(result.IsSuccess);
        Assert.False(result.AlreadyPending);
        Assert.Empty(result.Errors);
        var stored = await context.RentalRequests.AsNoTracking().Include(request => request.Renter).Include(request => request.Listing).SingleAsync();
        Assert.Equal(result.Value!.RentalRequestId, stored.RentalRequestId);
        Assert.Equal("renter", stored.RenterId);
        Assert.Equal("owner", stored.Listing.OwnerId);
        Assert.Equal("Renter", stored.Renter.DisplayName);
        Assert.Equal(Input().StartDate, stored.StartDate);
        Assert.Equal(Input().EndDate, stored.EndDate);
        Assert.Equal(Input().PickupTime, stored.PickupTime);
        Assert.Equal(Input().ReturnTime, stored.ReturnTime);
        Assert.Equal(1250, stored.DailyPriceAtRequestCents);
        Assert.Equal(6250, stored.TotalPriceCents);
        Assert.Equal(RentalStatus.Pending, stored.Status);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, stored.CreatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, stored.CreatedAtUtc.Kind);
        Assert.Null(stored.DecisionAtUtc);
        Assert.Null(stored.CompletedAtUtc);
        Assert.Empty(context.ChangeTracker.Entries<RentalRequest>());
    }

    /// <summary>Rejects absent, unauthenticated, empty and missing renter identities without writing.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Create_RequiresAuthenticatedIdentity(int kind)
    {
        ClaimsPrincipal? user = kind switch
        {
            0 => null,
            1 => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "renter") })),
            2 => new(new ClaimsIdentity(Array.Empty<Claim>(), "TestIdentity")),
            _ => Renter(" ")
        };
        await RejectAsync(await service.CreateAsync(user, Input()), RentalRequestServiceStatus.Unauthenticated, "RentalRequest.SignInRequired");
    }

    /// <summary>Uses a claim from an authenticated identity rather than an earlier unauthenticated identity.</summary>
    [Fact]
    public async Task Create_DoesNotTrustUnauthenticatedClaims()
    {
        var user = new ClaimsPrincipal(new[] { new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") }), Renter().Identities.Single() });
        var result = await service.CreateAsync(user, Input());
        Assert.True(result.IsSuccess);
        Assert.Equal("renter", result.Value!.RenterId);
        Assert.DoesNotContain(typeof(RentalRequestCreate).GetProperties(), property => property.Name is "RenterId" or "Status" or "TotalPriceCents" or "DailyPriceAtRequestCents");
    }

    /// <summary>Requires an existing renter account instead of relying solely on a stale authenticated claim.</summary>
    [Fact]
    public async Task Create_RejectsMissingAccount() => await RejectAsync(await service.CreateAsync(Renter("deleted"), Input()),
        RentalRequestServiceStatus.NotFound, "RentalRequest.AccountNotFound");

    /// <summary>Prevents owners from requesting their own published listing.</summary>
    [Fact]
    public async Task Create_RejectsSelfRental() => await RejectAsync(await service.CreateAsync(Renter("owner"), Input()),
        RentalRequestServiceStatus.Forbidden, "RentalRequest.SelfRentalForbidden");

    /// <summary>Returns missing-resource feedback for a valid but nonexistent listing ID.</summary>
    [Fact]
    public async Task Create_RejectsMissingListing() => await RejectAsync(await service.CreateAsync(Renter(), Input() with { ListingId = 999 }),
        RentalRequestServiceStatus.NotFound, "RentalRequest.ListingNotFound");

    /// <summary>Rejects every currently nonpublic lifecycle state without changing that listing.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Archived)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task Create_RejectsUnpublishedListing(ListingStatus status)
    {
        var listing = await context.Listings.SingleAsync();
        listing.Status = status;
        await context.SaveChangesAsync();
        await RejectAsync(await service.CreateAsync(Renter(), Input()), RentalRequestServiceStatus.Conflict, "RentalRequest.ListingNotPublished");
    }

    /// <summary>Rejects missing input, nonpositive IDs, default dates, past/today starts and nonpositive duration.</summary>
    [Theory]
    [InlineData("null", "RentalRequest.DetailsRequired")]
    [InlineData("id", "RentalRequest.InvalidListingId")]
    [InlineData("start", "RentalRequest.StartRequired")]
    [InlineData("end", "RentalRequest.EndRequired")]
    [InlineData("past", "RentalRequest.FutureStartRequired")]
    [InlineData("today", "RentalRequest.FutureStartRequired")]
    [InlineData("same", "RentalRequest.PositiveDurationRequired")]
    [InlineData("reverse", "RentalRequest.PositiveDurationRequired")]
    public async Task Create_RejectsInvalidDatesAndInput(string scenario, string key)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var input = scenario switch
        {
            "null" => null,
            "id" => Input() with { ListingId = 0 },
            "start" => Input() with { StartDate = default },
            "end" => Input() with { EndDate = default },
            "past" => Input() with { StartDate = today.AddDays(-1) },
            "today" => Input() with { StartDate = today },
            "same" => Input() with { EndDate = Day(10) },
            _ => Input() with { EndDate = Day(9) }
        };
        await RejectAsync(await service.CreateAsync(Renter(), input), RentalRequestServiceStatus.ValidationFailed, key);
    }

    /// <summary>Combines adjacent/overlapping windows while rejecting any uncovered part or internal gap.</summary>
    [Theory]
    [InlineData("none", false)]
    [InlineData("enclosed", true)]
    [InlineData("adjacent", true)]
    [InlineData("overlap", true)]
    [InlineData("gap", false)]
    [InlineData("late", false)]
    [InlineData("early", false)]
    public async Task Create_RequiresCompleteWindowUnion(string scenario, bool expected)
    {
        context.AvailabilityWindows.RemoveRange(context.AvailabilityWindows);
        var periods = scenario switch
        {
            "enclosed" => new[] { (1, 31) }, "adjacent" => new[] { (12, 15), (10, 12) }, "overlap" => new[] { (12, 15), (10, 13) },
            "gap" => new[] { (10, 12), (13, 15) }, "late" => new[] { (11, 15) }, "early" => new[] { (10, 14) }, _ => Array.Empty<(int, int)>()
        };
        context.AvailabilityWindows.AddRange(periods.Select(period => new AvailabilityWindow { ListingId = 1, StartDate = Day(period.Item1), EndDate = Day(period.Item2) }));
        await context.SaveChangesAsync();
        var result = await service.CreateAsync(Renter(), Input());
        if (expected) Assert.True(result.IsSuccess);
        else await RejectAsync(result, RentalRequestServiceStatus.Conflict, "RentalRequest.OutsideAvailability");
    }

    /// <summary>Applies half-open block intersections and permits blocks touching either endpoint.</summary>
    [Theory]
    [InlineData(9, 10, true)]
    [InlineData(15, 16, true)]
    [InlineData(9, 11, false)]
    [InlineData(14, 16, false)]
    [InlineData(11, 12, false)]
    [InlineData(9, 16, false)]
    [InlineData(10, 15, false)]
    public async Task Create_ExcludesIntersectingBlocks(int start, int end, bool allowed)
    {
        context.AvailabilityBlocks.Add(new AvailabilityBlock { ListingId = 1, StartDate = Day(start), EndDate = Day(end), Reason = "Private owner note" });
        await context.SaveChangesAsync();
        var result = await service.CreateAsync(Renter(), Input());
        if (allowed) Assert.True(result.IsSuccess);
        else await RejectAsync(result, RentalRequestServiceStatus.Conflict, "RentalRequest.BlockedDates");
        Assert.DoesNotContain(result.Errors, error => error.Message.Contains("Private owner note", StringComparison.Ordinal));
    }

    /// <summary>Creates a historical fixture request directly in the private database for overlap tests only.</summary>
    private async Task AddExistingAsync(RentalStatus status, int start = 11, int end = 14, string renter = "other")
    {
        context.RentalRequests.Add(new RentalRequest { ListingId = 1, RenterId = renter, StartDate = Day(start), EndDate = Day(end),
            DailyPriceAtRequestCents = 1200, TotalPriceCents = 1200 * (end - start), Status = status, CreatedAtUtc = DateTime.UnixEpoch });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>Only approved/active requests reserve dates; other renters' pending and historical requests do not.</summary>
    [Theory]
    [InlineData(RentalStatus.Pending, true)]
    [InlineData(RentalStatus.Approved, false)]
    [InlineData(RentalStatus.Active, false)]
    [InlineData(RentalStatus.Declined, true)]
    [InlineData(RentalStatus.Cancelled, true)]
    [InlineData(RentalStatus.Completed, true)]
    public async Task Create_RespectsReservationStatuses(RentalStatus status, bool allowed)
    {
        await AddExistingAsync(status);
        var result = await service.CreateAsync(Renter(), Input());
        Assert.Equal(allowed, result.IsSuccess);
        Assert.Equal(allowed ? 2 : 1, await context.RentalRequests.CountAsync());
        if (!allowed) Assert.Equal("RentalRequest.ReservedDates", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Approved/active reservations touching the exclusive boundary do not conflict.</summary>
    [Theory]
    [InlineData(RentalStatus.Approved, 8, 10)]
    [InlineData(RentalStatus.Approved, 15, 18)]
    [InlineData(RentalStatus.Active, 8, 10)]
    [InlineData(RentalStatus.Active, 15, 18)]
    public async Task Create_AllowsAdjacentReservations(RentalStatus status, int start, int end)
    {
        await AddExistingAsync(status, start, end);
        Assert.True((await service.CreateAsync(Renter(), Input())).IsSuccess);
    }

    /// <summary>Prices calendar days exactly, independent of pickup/return times and month/leap-year boundaries.</summary>
    [Theory]
    [InlineData(2026, 12, 10, 2026, 12, 11, 1)]
    [InlineData(2026, 12, 31, 2027, 1, 2, 2)]
    [InlineData(2028, 2, 28, 2028, 3, 1, 2)]
    public async Task Create_CalculatesCalendarDuration(int sy, int sm, int sd, int ey, int em, int ed, int days)
    {
        var start = new DateOnly(sy, sm, sd); var end = new DateOnly(ey, em, ed);
        context.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = 1, StartDate = start, EndDate = end });
        await context.SaveChangesAsync();
        var result = await service.CreateAsync(Renter(), new(1, start, end, new TimeOnly(23, 59), new TimeOnly(0, 1)));
        Assert.True(result.IsSuccess);
        Assert.Equal(1250 * days, result.Value!.TotalPriceCents);
    }

    /// <summary>Reuses identical pending submissions across service instances and preserves original prices after listing changes.</summary>
    [Fact]
    public async Task Create_RecognizesRepeatWithoutChangingStoredTerms()
    {
        var first = await service.CreateAsync(Renter(), Input());
        var listing = await context.Listings.SingleAsync(); listing.DailyPriceCents = 9999;
        await context.SaveChangesAsync();
        var repeated = await Service(context).CreateAsync(Renter(), Input());
        Assert.True(repeated.IsSuccess);
        Assert.True(repeated.AlreadyPending);
        Assert.Equal(first.Value!.RentalRequestId, repeated.Value!.RentalRequestId);
        Assert.Equal(1250, repeated.Value.DailyPriceAtRequestCents);
        Assert.Equal(6250, repeated.Value.TotalPriceCents);
        Assert.Equal(first.Value.CreatedAtUtc, repeated.Value.CreatedAtUtc);
        Assert.Equal(1, await context.RentalRequests.CountAsync());
        var different = await service.CreateAsync(Renter(), Input() with { EndDate = Day(16) });
        Assert.True(different.IsSuccess);
        Assert.False(different.AlreadyPending);
        Assert.Equal(9999 * 6, different.Value!.TotalPriceCents);
        Assert.Equal(2, await context.RentalRequests.CountAsync());
    }

    /// <summary>Different renter identities may submit exactly the same pending rental period.</summary>
    [Fact]
    public async Task Create_AllowsIdenticalPendingDatesForDifferentRenters()
    {
        Assert.True((await service.CreateAsync(Renter(), Input())).IsSuccess);
        var second = await service.CreateAsync(Renter("other"), Input());
        Assert.True(second.IsSuccess);
        Assert.False(second.AlreadyPending);
        Assert.Equal(2, await context.RentalRequests.CountAsync());
    }

    /// <summary>Reports overflow before insertion while allowing the largest valid one-day integer-cent total.</summary>
    [Fact]
    public async Task Create_ChecksMonetaryOverflow()
    {
        var listing = await context.Listings.SingleAsync(); listing.DailyPriceCents = long.MaxValue;
        await context.SaveChangesAsync();
        await RejectAsync(await service.CreateAsync(Renter(), Input()), RentalRequestServiceStatus.ValidationFailed, "RentalRequest.PriceOverflow");
        var single = await service.CreateAsync(Renter(), Input() with { EndDate = Day(11) });
        Assert.True(single.IsSuccess);
        Assert.Equal(long.MaxValue, single.Value!.TotalPriceCents);
    }

    /// <summary>Defensively rejects corrupt price data even though published-listing constraints normally prevent it.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task Create_RejectsInvalidDailyPrice(long? price)
    {
        await context.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints=ON");
        var listing = await context.Listings.SingleAsync(); listing.DailyPriceCents = price;
        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints=OFF");
        await RejectAsync(await service.CreateAsync(Renter(), Input()), RentalRequestServiceStatus.Conflict, "RentalRequest.InvalidPrice");
    }

    /// <summary>Reads committed prices and never persists unrelated edits in the caller's tracker.</summary>
    [Fact]
    public async Task Create_UsesFreshTrackerAndCommittedValues()
    {
        var listing = await context.Listings.SingleAsync(); listing.DailyPriceCents = 9000; listing.Title = "Unsaved change";
        var result = await service.CreateAsync(Renter(), Input());
        Assert.True(result.IsSuccess);
        Assert.Equal(1250, result.Value!.DailyPriceAtRequestCents);
        Assert.Equal(9000, listing.DailyPriceCents);
        Assert.True(context.ChangeTracker.HasChanges());
        Assert.Equal("Test camera", await context.Listings.AsNoTracking().Select(item => item.Title).SingleAsync());
        context.ChangeTracker.Clear();
    }

    /// <summary>Rejects caller transactions instead of committing or joining an unknown unit of work.</summary>
    [Fact]
    public async Task Create_RejectsCallerTransaction()
    {
        await using var transaction = await context.Database.BeginTransactionAsync();
        await RejectAsync(await service.CreateAsync(Renter(), Input()), RentalRequestServiceStatus.Conflict, "RentalRequest.TransactionInProgress");
    }

    /// <summary>Rolls back failed writes, returns safe structured feedback and permits a later explicit successful submission.</summary>
    [Fact]
    public async Task Create_RollsBackPersistenceFailure()
    {
        failure.Enabled = true;
        await RejectAsync(await service.CreateAsync(Renter(), Input()), RentalRequestServiceStatus.PersistenceFailed, "RentalRequest.PersistenceUnconfirmed");
        failure.Enabled = false;
        Assert.True((await service.CreateAsync(Renter(), Input())).IsSuccess);
        Assert.Equal(1, await context.RentalRequests.CountAsync());
    }

    /// <summary>Propagates cancellation without inserting a request or returning success.</summary>
    [Fact]
    public async Task Create_ObservesCancellation()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateAsync(Renter(), Input(), cancellation.Token));
        Assert.Empty(await context.RentalRequests.ToListAsync());
    }

    /// <summary>Accepts tomorrow as the first future calendar day and retains the supplied exclusive boundary.</summary>
    [Fact]
    public async Task Create_AcceptsTomorrow()
    {
        var start = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(1);
        var end = start.AddDays(1);
        context.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = 1, StartDate = start, EndDate = end });
        await context.SaveChangesAsync();
        var result = await service.CreateAsync(Renter(), new(1, start, end));
        Assert.True(result.IsSuccess);
        Assert.Equal(start, result.Value!.StartDate);
        Assert.Equal(end, result.Value.EndDate);
        Assert.Equal(1250, result.Value.TotalPriceCents);
        Assert.Equal(TimeOnly.MinValue, result.Value.PickupTime);
    }

    /// <summary>Recognizes a committed request after a lost commit acknowledgement instead of inserting a duplicate on retry.</summary>
    [Fact]
    public async Task Create_RecoversFromUnconfirmedCommit()
    {
        commitFailure.Enabled = true;
        var uncertain = await service.CreateAsync(Renter(), Input());
        Assert.Equal(RentalRequestServiceStatus.PersistenceFailed, uncertain.Status);
        Assert.Equal("RentalRequest.PersistenceUnconfirmed", Assert.Single(uncertain.Errors).ResourceKey);
        Assert.Null(uncertain.Value);
        var storedId = await context.RentalRequests.Select(request => request.RentalRequestId).SingleAsync();
        var repeat = await service.CreateAsync(Renter(), Input());
        Assert.True(repeat.IsSuccess);
        Assert.True(repeat.AlreadyPending);
        Assert.Equal(storedId, repeat.Value!.RentalRequestId);
        Assert.Equal(1, await context.RentalRequests.CountAsync());
        Assert.Single(await context.Messages.AsNoTracking().ToListAsync());
        Assert.Single(await context.Conversations.AsNoTracking().ToListAsync());
    }

    /// <summary>Validates every new stable error key against the single shared catalogue.</summary>
    [Fact]
    public void ErrorKeys_ResolveWithoutIndependentEnglishMessages()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RentRoad.csproj"))) directory = directory.Parent;
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "Services/Rentals/RentalRequestService.cs"));
        var keys = System.Text.RegularExpressions.Regex.Matches(source, "\"(RentalRequest\\.[A-Za-z]+)\"")
            .Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.Equal(18, keys.Length);
        foreach (var key in keys)
        {
            var error = new RentalRequestError("EndDate", key);
            Assert.Equal("EndDate", error.Field);
            Assert.NotEqual(key, error.Message);
            Assert.Equal(SharedResource.Get(key), error.Message);
        }
    }

    /// <summary>Supplies a stable UTC creation clock without changing rental calendar dates.</summary>
    private sealed class FixedClock : TimeProvider
    {
        /// <summary>Returns the deterministic current instant used by date and timestamp assertions.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 11, 18, 30, 0, TimeSpan.Zero);
    }

    /// <summary>Simulates a provider save failure only for rental requests within this fixture.</summary>
    private sealed class RentalSaveFailure : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }
        /// <summary>Rejects the isolated rental write without touching any real database.</summary>
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) => Enabled && eventData.Context!.ChangeTracker.Entries<RentalRequest>().Any(entry => entry.State == EntityState.Added)
                ? throw new DbUpdateException("Synthetic rental persistence failure.") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }
    /// <summary>Simulates a lost acknowledgement after a real private database commit.</summary>
    private sealed class RentalCommitFailure : DbTransactionInterceptor
    {
        public bool Enabled { get; set; }
        /// <summary>Throws only after commit so the service must report an unconfirmed outcome without assuming rollback.</summary>
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Enabled)
            {
                Enabled = false;
                throw new SqliteException("Synthetic lost commit acknowledgement.", 10);
            }
            return Task.CompletedTask;
        }
    }

}
