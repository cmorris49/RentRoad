using System.Data;
using System.Reflection;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises competing decisions on separate SQLite connections and checks SQL Server query generation without opening a server connection.</summary>
public sealed partial class RentalDecisionConcurrencyTests
{
    /// <summary>Creates an Identity-shaped test principal without using the real authentication configuration.</summary>
    private static ClaimsPrincipal User(string id) => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, "TestIdentity"));

    /// <summary>Creates independent rental services using a deterministic future-date clock.</summary>
    private static RentalRequestService Service(ApplicationDbContext context) => new(context, new Clock(), NullLogger<RentalRequestService>.Instance);

    /// <summary>Seeds two overlapping pending requests and complete listing metadata only in the private test file.</summary>
    private static async Task SeedAsync(ApplicationDbContext database)
    {
        await database.Database.EnsureCreatedAsync();
        database.Users.AddRange(new[] { "owner", "renter-one", "renter-two" }.Select(id => new ApplicationUser { Id = id, DisplayName = id }));
        var listing = new Listing { ListingId = 1, OwnerId = "owner", Title = "Concurrency fixture", Status = ListingStatus.Published,
            DailyPriceCents = 1250, CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch };
        listing.AvailabilityWindows.Add(new AvailabilityWindow { StartDate = new(2026, 12, 1), EndDate = new(2027, 1, 1) });
        database.Listings.Add(listing);
        database.RentalRequests.AddRange(new RentalRequest { RentalRequestId = 1, ListingId = 1, RenterId = "renter-one",
            StartDate = new(2026, 12, 10), EndDate = new(2026, 12, 15), DailyPriceAtRequestCents = 1250, TotalPriceCents = 6250, CreatedAtUtc = DateTime.UnixEpoch },
            new RentalRequest { RentalRequestId = 2, ListingId = 1, RenterId = "renter-two", StartDate = new(2026, 12, 12), EndDate = new(2026, 12, 16),
                DailyPriceAtRequestCents = 1250, TotalPriceCents = 5000, CreatedAtUtc = DateTime.UnixEpoch });
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
    }

    /// <summary>Releases two operations simultaneously, with each operation using its own connection and context.</summary>
    private static async Task<(T, U)> RaceAsync<T, U>(Func<Task<T>> first, Func<Task<U>> second)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = Task.Run(async () => { await gate.Task; return await first(); });
        var two = Task.Run(async () => { await gate.Task; return await second(); });
        gate.SetResult();
        await Task.WhenAll(one, two);
        return (await one, await two);
    }

    /// <summary>Conflicting pending requests cannot both acquire a committed reservation.</summary>
    [Fact]
    public async Task ConcurrentApprovals_ApproveOnlyOneOverlap()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (first, second) = await RaceAsync(() => Service(one.Context).ApproveAsync(1, User("owner")),
            () => Service(two.Context).ApproveAsync(2, User("owner")));
        Assert.NotEqual(first.IsSuccess, second.IsSuccess);
        Assert.Equal("RentalRequest.ReservedDates", Assert.Single((first.IsSuccess ? second : first).Errors).ResourceKey);
        var statuses = await fixture.Seed.Context.RentalRequests.AsNoTracking().Select(request => request.Status).ToListAsync();
        Assert.Single(statuses, status => status == RentalStatus.Approved);
        Assert.Single(statuses, status => status == RentalStatus.Pending);
    }

    /// <summary>Competing approvals for one request observe one transition and one already-applied state.</summary>
    [Fact]
    public async Task ConcurrentSameApproval_IsIdempotent()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (first, second) = await RaceAsync(() => Service(one.Context).ApproveAsync(1, User("owner")),
            () => Service(two.Context).ApproveAsync(1, User("owner")));
        Assert.True(first.IsSuccess && second.IsSuccess);
        Assert.NotEqual(first.AlreadyApplied, second.AlreadyApplied);
        Assert.Equal(first.Value!.DecisionAtUtc, second.Value!.DecisionAtUtc);
        var approvalMessage = Assert.Single(await fixture.Seed.Context.Messages.AsNoTracking().ToListAsync());
        Assert.Equal(RentalMessageEventType.RequestApproved, approvalMessage.RentalEventType);
        Assert.Equal(1, approvalMessage.RentalRequestId);
    }

    /// <summary>Competing owner decisions cannot overwrite one another's successful status.</summary>
    [Fact]
    public async Task ConcurrentApprovalAndDecline_PreserveWinner()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (approve, decline) = await RaceAsync(() => Service(one.Context).ApproveAsync(1, User("owner")),
            () => Service(two.Context).DeclineAsync(1, User("owner")));
        Assert.NotEqual(approve.IsSuccess, decline.IsSuccess);
        var stored = await fixture.Seed.Context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == 1);
        Assert.Equal(approve.IsSuccess ? RentalStatus.Approved : RentalStatus.Declined, stored.Status);
        Assert.Equal("RentalRequest.InvalidTransition", Assert.Single((approve.IsSuccess ? decline : approve).Errors).ResourceKey);
    }

    /// <summary>Concurrent approval and cancellation can serialize through approved cancellation but never restore a cancelled request.</summary>
    [Fact]
    public async Task ConcurrentApprovalAndCancellation_PreserveCancellation()
    {
        await using var fixture = await FileFixture.CreateAsync();
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var (_, cancellation) = await RaceAsync(() => Service(one.Context).ApproveAsync(1, User("owner")),
            () => Service(two.Context).CancelAsync(1, User("renter-one")));
        Assert.True(cancellation.IsSuccess);
        var stored = await fixture.Seed.Context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == 1);
        Assert.Equal(RentalStatus.Cancelled, stored.Status);
        Assert.Equal(6250, stored.TotalPriceCents);
        Assert.Equal(DateTime.UnixEpoch, stored.CreatedAtUtc);
    }

    /// <summary>A concurrent block or window removal cannot leave an approved rental outside valid availability.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentAvailabilityEdit_AndApprovalPreserveReservation(bool replaceWindows)
    {
        await using var fixture = await FileFixture.CreateAsync();
        await using var one = await fixture.OpenAsync(); await using var two = await fixture.OpenAsync();
        var listingService = new ListingService(two.Context, new Clock());
        var (approval, edit) = await RaceAsync(() => Service(one.Context).ApproveAsync(1, User("owner")), async () =>
        {
            if (replaceWindows)
                return (await listingService.ReplaceAvailabilityWindowsAsync(1, User("owner"), new[] {
                    new ListingAvailabilityPeriod(new(2026, 12, 1), new(2026, 12, 5)),
                    new ListingAvailabilityPeriod(new(2026, 12, 20), new(2027, 1, 1)) })).IsSuccess;
            return (await listingService.CreateAvailabilityBlockAsync(1, User("owner"), new(new(2026, 12, 11), new(2026, 12, 12)))).IsSuccess;
        });
        Assert.NotEqual(approval.IsSuccess, edit);
        var request = await fixture.Seed.Context.RentalRequests.AsNoTracking().SingleAsync(request => request.RentalRequestId == 1);
        if (request.Status == RentalStatus.Approved)
        {
            Assert.False(await fixture.Seed.Context.AvailabilityBlocks.AnyAsync());
            Assert.True(await fixture.Seed.Context.AvailabilityWindows.AnyAsync(window => window.StartDate <= request.StartDate && window.EndDate >= request.EndDate));
        }
        else Assert.Equal(RentalStatus.Pending, request.Status);
    }

    /// <summary>Verifies parameterized lock hints and a primary-key predicate through the SQL Server provider without executing SQL.</summary>
    [Fact]
    public void SqlServerListingLock_IsParameterizedAndTargetsOneListing()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(
            "Server=127.0.0.1;Database=RentRoadOfflineQuery;Integrated Security=True;Encrypt=False").Options;
        using var database = new ApplicationDbContext(options);
        var type = typeof(ListingService).Assembly.GetType("RentRoad.Services.Listings.ListingTransactionLock")!;
        var query = (IQueryable<int>)type.GetMethod("Query", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { database, 42 })!;
        var sql = query.ToQueryString();
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK, ROWLOCK)", sql);
        Assert.Contains("WHERE [ListingId] = @p0", sql);
        Assert.DoesNotContain("TABLOCK", sql);
        Assert.Equal(ConnectionState.Closed, database.Database.GetDbConnection().State);
    }

    /// <summary>Supplies a stable UTC decision time for independent connections.</summary>
    private sealed class Clock : TimeProvider
    {
        /// <summary>Returns a date before the synthetic rental period.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);
    }

    /// <summary>Owns an independent connection to the fixture's file database.</summary>
    private sealed class Connection : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        public ListingTestDbContext Context { get; }
        /// <summary>Creates a private provider context with the established SQL Server model adapter.</summary>
        private Connection(SqliteConnection connection)
        {
            this.connection = connection;
            Context = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        }
        /// <summary>Opens an independent connection with bounded busy handling for the SQLite writer lock.</summary>
        public static async Task<Connection> OpenAsync(string path)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 10, Pooling = false }.ToString());
            await connection.OpenAsync();
            connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
            return new Connection(connection);
        }
        /// <summary>Releases the context before its owned file connection.</summary>
        public async ValueTask DisposeAsync() { await Context.DisposeAsync(); await connection.DisposeAsync(); }
    }

    /// <summary>Creates and removes exclusively its uniquely named temporary database and journal files.</summary>
    private sealed class FileFixture : IAsyncDisposable
    {
        private readonly string path;
        public Connection Seed { get; }
        /// <summary>Retains the seed connection and exact temporary path.</summary>
        private FileFixture(string path, Connection seed) { this.path = path; Seed = seed; }
        /// <summary>Creates an isolated database without loading production configuration.</summary>
        public static async Task<FileFixture> CreateAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), "rentroad-rental-decisions-" + Guid.NewGuid().ToString("N") + ".db");
            var seed = await Connection.OpenAsync(path);
            await SeedAsync(seed.Context);
            return new FileFixture(path, seed);
        }
        /// <summary>Creates another independent connection to this fixture only.</summary>
        public Task<Connection> OpenAsync() => Connection.OpenAsync(path);
        /// <summary>Closes the seed connection and deletes only this fixture's disposable files.</summary>
        public async ValueTask DisposeAsync()
        {
            await Seed.DisposeAsync();
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }
}
