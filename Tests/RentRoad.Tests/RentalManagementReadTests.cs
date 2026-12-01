using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Controllers;
using Microsoft.AspNetCore.Mvc;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies participant scoping, projections and pagination with private relational data only.</summary>
public sealed class RentalManagementReadTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly ReadCounter counter = new();
    private ListingTestDbContext database = null!;
    private RentalManagementReadService service = null!;

    /// <summary>Creates two owners and renters with deliberately overlapping histories and confidential metadata.</summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        database = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).AddInterceptors(counter).Options);
        await database.Database.EnsureCreatedAsync();
        database.Users.AddRange(new[] { "owner", "renter", "other-owner", "other-renter" }.Select(id => new ApplicationUser
        { Id = id, DisplayName = "Public " + id, Email = "secret@example.invalid", SecurityStamp = "secret-security-stamp" }));
        database.Listings.AddRange(new Listing { ListingId = 1, OwnerId = "owner", Title = "Current title", DailyPriceCents = 99999,
            Status = ListingStatus.Published, CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch },
            new Listing { ListingId = 2, OwnerId = "other-owner", Title = "Archived title", Status = ListingStatus.Archived,
                CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch });
        database.ListingImages.AddRange(new ListingImage { ListingImageId = 10, ListingId = 1, ContainerName = "secret-container", BlobName = "secret-first", ContentType = "image/jpeg", DisplayOrder = 0 },
            new ListingImage { ListingImageId = 11, ListingId = 1, ContainerName = "secret-container", BlobName = "secret-primary", ContentType = "image/jpeg", IsPrimary = true, DisplayOrder = 99, AltText = "Public alt" });
        for (var id = 1; id <= 6; id++) database.RentalRequests.Add(Request(id, 1, "renter", (RentalStatus)(id - 1)));
        database.RentalRequests.AddRange(Request(7, 1, "other-renter", RentalStatus.Pending), Request(8, 2, "renter", RentalStatus.Completed), Request(9, 2, "other-renter", RentalStatus.Pending));
        await database.SaveChangesAsync(); database.ChangeTracker.Clear(); counter.Commands.Clear();
        service = new(database, new HistoryClock(), NullLogger<RentalManagementReadService>.Instance);
    }

    /// <summary>Disposes the in-memory database and connection.</summary>
    public async Task DisposeAsync() { await database.DisposeAsync(); await connection.DisposeAsync(); }

    /// <summary>Creates immutable synthetic rental terms independent of the listing's current price.</summary>
    private static RentalRequest Request(int id, int listing, string renter, RentalStatus status) => new()
    {
        RentalRequestId = id, ListingId = listing, RenterId = renter, Status = status, StartDate = new(2026, 12, 10), EndDate = new(2026, 12, 12),
        DailyPriceAtRequestCents = 1250, TotalPriceCents = 2500, PickupTime = new(9, 30), ReturnTime = new(17, 45),
        CreatedAtUtc = DateTime.UnixEpoch, DecisionAtUtc = status == RentalStatus.Pending ? null : DateTime.UnixEpoch,
        CompletedAtUtc = status == RentalStatus.Completed ? DateTime.UnixEpoch : null
    };

    /// <summary>Both scopes return only the principal's relationships, including closed and archived history.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_ScopesCountsRowsAndCounterparty(bool incoming)
    {
        var result = incoming ? await service.GetIncomingAsync(OwnerMvcTestContext.Principal(), new()) : await service.GetMineAsync(OwnerMvcTestContext.Principal("renter"), new());
        Assert.True(result.IsSuccess); var page = result.Value!;
        Assert.Equal(7, page.TotalCount); Assert.Equal(7, page.Items.Count);
        Assert.Equal(incoming ? new[] { 7, 6, 5, 4, 3, 2, 1 } : new[] { 8, 6, 5, 4, 3, 2, 1 }, page.Items.Select(row => row.RentalRequestId));
        Assert.Equal(incoming ? "Public other-renter" : "Public other-owner", page.Items[0].CounterpartyDisplayName);
        Assert.Equal(incoming ? "Public renter" : "Public owner", page.Items[1].CounterpartyDisplayName);
        Assert.Equal(2, counter.Commands.Count); Assert.Empty(database.ChangeTracker.Entries());
        var sql = string.Join(" ", counter.Commands);
        foreach (var confidential in new[] { "Email", "SecurityStamp", "BlobName", "ContainerName", "PasswordHash" }) Assert.DoesNotContain(confidential, sql);
        var json = JsonSerializer.Serialize(new RentalManagementViewModel(page, incoming));
        Assert.DoesNotContain("secret-", json); Assert.DoesNotContain("RenterId", json); Assert.DoesNotContain("OwnerId", json);
        var row = page.Items.Single(row => row.RentalRequestId == 1);
        Assert.Equal(11, row.PrimaryImage!.ListingImageId); Assert.Equal("Public alt", row.PrimaryImage.AltText);
        var view = new RentalManagementItemViewModel(row);
        Assert.Equal(new DateOnly(2026, 12, 11), view.LastDay); Assert.Equal(2, view.RentalDays);
        Assert.Equal(1250, view.DailyPrice.Cents); Assert.Equal(2500, view.TotalPrice.Cents);
        Assert.Equal("CA$25.00", view.TotalPrice.FormattedAmount); Assert.Equal("Pending", view.StatusText);
        Assert.Equal(new TimeOnly(9, 30), view.PickupTime); Assert.Equal(new TimeOnly(17, 45), view.ReturnTime);
        if (!incoming) Assert.Null(page.Items.Single(row => row.RentalRequestId == 8).PrimaryImage);
    }

    /// <summary>Projects only exact rental pairs for both participants, reusing one conversation across repeated rentals without extra row queries.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task MessagingShortcuts_RespectPairScopeAndKeepTwoQueries(bool incoming)
    {
        database.Conversations.AddRange(new Conversation { ConversationId = 11, ListingId = 1, RenterId = "renter", CreatedAtUtc = DateTime.UnixEpoch },
            new Conversation { ConversationId = 12, ListingId = 1, RenterId = "other-renter", CreatedAtUtc = DateTime.UnixEpoch },
            new Conversation { ConversationId = 13, ListingId = 2, RenterId = "renter", CreatedAtUtc = DateTime.UnixEpoch });
        await database.SaveChangesAsync(); database.ChangeTracker.Clear(); counter.Commands.Clear();
        var result = incoming ? await service.GetIncomingAsync(OwnerMvcTestContext.Principal(), new())
            : await service.GetMineAsync(OwnerMvcTestContext.Principal("renter"), new());
        Assert.True(result.IsSuccess); Assert.Equal(2, counter.Commands.Count);
        foreach (var row in result.Value!.Items.Where(row => row.RentalRequestId <= 6)) Assert.Equal(11, row.ConversationId);
        Assert.Equal(incoming ? 12 : 13, result.Value.Items[0].ConversationId);
        Assert.Equal(11, new RentalManagementItemViewModel(result.Value.Items.Single(row => row.RentalRequestId == 1)).ConversationId);
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.DoesNotContain("[Messages]", string.Join(" ", counter.Commands));
    }

    /// <summary>Page boundaries remain stable for equal timestamps and preserve genuinely empty or out-of-range pages.</summary>
    [Theory]
    [InlineData(1, 3, 3, 8)]
    [InlineData(2, 3, 3, 4)]
    [InlineData(3, 3, 1, 1)]
    [InlineData(4, 3, 0, 0)]
    public async Task Pagination_IsBoundedAndDeterministic(int number, int size, int count, int first)
    {
        var result = await service.GetMineAsync(OwnerMvcTestContext.Principal("renter"), new(number, size));
        Assert.True(result.IsSuccess); var page = result.Value!;
        Assert.Equal(number, page.PageNumber); Assert.Equal(size, page.PageSize); Assert.Equal(3, page.TotalPages); Assert.Equal(count, page.Items.Count);
        if (count > 0) Assert.Equal(first, page.Items[0].RentalRequestId);
    }

    /// <summary>Invalid ranges and overflowing SQL offsets fail before any database access.</summary>
    [Theory]
    [InlineData(0, 20)]
    [InlineData(-1, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    [InlineData(int.MaxValue, 100)]
    public async Task InvalidPagination_DoesNotQuery(int page, int size)
    {
        var result = await service.GetMineAsync(OwnerMvcTestContext.Principal(), new(page, size));
        Assert.Equal(RentalRequestServiceStatus.ValidationFailed, result.Status); Assert.Null(result.Value); Assert.Empty(counter.Commands);
    }

    /// <summary>Null, anonymous and malformed identities cannot turn user-supplied claims into access.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Read_RequiresAuthenticatedIdentifier(int scenario)
    {
        var principal = scenario switch { 0 => null, 1 => new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "renter") })),
            _ => new ClaimsPrincipal(new ClaimsIdentity(Array.Empty<Claim>(), "TestIdentity")) };
        Assert.Equal(RentalRequestServiceStatus.Unauthenticated, (await service.GetMineAsync(principal, new())).Status);
        Assert.Equal(RentalRequestServiceStatus.Unauthenticated, (await service.GetIncomingAsync(principal, new())).Status);
        Assert.Empty(counter.Commands);
    }

    /// <summary>Empty histories do not reveal whether some unrelated participant has requests.</summary>
    [Fact]
    public async Task EmptyHistory_IsSuccessful()
    {
        var result = await service.GetMineAsync(OwnerMvcTestContext.Principal("owner"), new());
        Assert.True(result.IsSuccess); Assert.Empty(result.Value!.Items); Assert.Equal(0, result.Value.TotalPages);
    }

    /// <summary>Display hints respect status, role and UTC date cutoffs while remaining advisory.</summary>
    [Theory]
    [InlineData(RentalStatus.Pending, -1, true, false, true, false, false)]
    [InlineData(RentalStatus.Pending, 0, true, true, true, false, false)]
    [InlineData(RentalStatus.Approved, 1, true, false, false, false, false)]
    [InlineData(RentalStatus.Approved, 0, false, false, false, true, false)]
    [InlineData(RentalStatus.Approved, -5, false, false, false, true, false)]
    [InlineData(RentalStatus.Active, 0, false, false, false, false, false)]
    [InlineData(RentalStatus.Active, -2, false, false, false, false, true)]
    [InlineData(RentalStatus.Completed, -2, false, false, false, false, false)]
    [InlineData(RentalStatus.Declined, 0, false, false, false, false, false)]
    [InlineData(RentalStatus.Cancelled, 0, false, false, false, false, false)]
    public async Task Actions_FollowRoleAndCalendar(RentalStatus status, int offset, bool cancel, bool approve, bool decline, bool activate, bool complete)
    {
        await database.RentalRequests.Where(row => row.RentalRequestId == 1).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, status)
            .SetProperty(row => row.StartDate, new DateOnly(2026, 12, 10).AddDays(offset)).SetProperty(row => row.EndDate, new DateOnly(2026, 12, 12).AddDays(offset)));
        var mine = (await service.GetMineAsync(OwnerMvcTestContext.Principal("renter"), new())).Value!.Items.Single(row => row.RentalRequestId == 1).Actions;
        var incoming = (await service.GetIncomingAsync(OwnerMvcTestContext.Principal(), new())).Value!.Items.Single(row => row.RentalRequestId == 1).Actions;
        Assert.Equal(new RentalAvailableActions(cancel, false, false, false, false), mine);
        Assert.Equal(new RentalAvailableActions(false, approve, decline, activate, complete), incoming);
    }

    /// <summary>Private listing status hides approval but never blocks historical lifecycle hints.</summary>
    [Fact]
    public async Task ArchivedListing_CannotOfferApproval()
    {
        await database.Listings.Where(row => row.ListingId == 1).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, ListingStatus.Archived));
        var page = (await service.GetIncomingAsync(OwnerMvcTestContext.Principal(), new())).Value!;
        Assert.False(page.Items.Single(row => row.RentalRequestId == 1).Actions.CanApprove);
        Assert.True(page.Items.Single(row => row.RentalRequestId == 1).Actions.CanDecline);
        Assert.True(page.Items.Single(row => row.RentalRequestId == 2).Actions.CanActivate);
    }

    /// <summary>Dependency failures return safe messages and cancellation remains cancellation.</summary>
    [Fact]
    public async Task FailureAndCancellation_DoNotExposeDetails()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetMineAsync(OwnerMvcTestContext.Principal(), new(), cancelled.Token));
        await connection.CloseAsync();
        var result = await service.GetMineAsync(OwnerMvcTestContext.Principal(), new());
        Assert.Equal(RentalRequestServiceStatus.PersistenceFailed, result.Status); Assert.Null(result.Value);
        Assert.Equal("RentalManagement.ReadUnavailable", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Real MVC transitions retain the established authorization, stored prices, timestamps and repeat semantics.</summary>
    [Theory]
    [InlineData("approve", RentalStatus.Pending, RentalStatus.Approved)]
    [InlineData("decline", RentalStatus.Pending, RentalStatus.Declined)]
    [InlineData("cancel", RentalStatus.Pending, RentalStatus.Cancelled)]
    [InlineData("activate", RentalStatus.Approved, RentalStatus.Active)]
    [InlineData("complete", RentalStatus.Active, RentalStatus.Completed)]
    public async Task RealTransitions_PreserveExistingRules(string action, RentalStatus source, RentalStatus target)
    {
        await database.RentalRequests.Where(row => row.RentalRequestId != 1).ExecuteDeleteAsync();
        await database.RentalRequests.Where(row => row.RentalRequestId == 1).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, source)
            .SetProperty(row => row.StartDate, new DateOnly(2026, 12, 8)).SetProperty(row => row.EndDate, new DateOnly(2026, 12, 10)));
        if (action == "approve") await database.RentalRequests.Where(row => row.RentalRequestId == 1).ExecuteUpdateAsync(set =>
            set.SetProperty(row => row.StartDate, new DateOnly(2026, 12, 10)).SetProperty(row => row.EndDate, new DateOnly(2026, 12, 12)));
        database.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = 1, StartDate = new(2026, 12, 1), EndDate = new(2027, 1, 1) });
        await database.SaveChangesAsync(); database.ChangeTracker.Clear();
        var writes = new RentalRequestService(database, new HistoryClock(), NullLogger<RentalRequestService>.Instance);
        using var mvc = new OwnerMvcTestContext();
        var controller = mvc.ConfigureController(new RentalsController(service, writes), "Rentals", OwnerMvcTestContext.Principal(action == "cancel" ? "renter" : "owner"));
        var intruder = mvc.ConfigureController(new RentalsController(service, writes), "Rentals", OwnerMvcTestContext.Principal("other-owner"));
        Assert.IsType<NotFoundResult>(await RentalManagementMvcTests.Invoke(intruder, action, 1));
        Assert.IsType<NotFoundResult>(await RentalManagementMvcTests.Invoke(intruder, action, 999));
        Assert.IsType<RedirectToActionResult>(await RentalManagementMvcTests.Invoke(controller, action, 1));
        var stored = await database.RentalRequests.AsNoTracking().SingleAsync();
        Assert.Equal(target, stored.Status); Assert.Equal(1250, stored.DailyPriceAtRequestCents); Assert.Equal(2500, stored.TotalPriceCents);
        Assert.Equal(DateTime.UnixEpoch, stored.CreatedAtUtc); Assert.Equal("renter", stored.RenterId); Assert.Equal(1, stored.ListingId);
        Assert.IsType<RedirectToActionResult>(await RentalManagementMvcTests.Invoke(controller, action, 1));
        Assert.Equal("secret-container", (await database.ListingImages.AsNoTracking().FirstAsync()).ContainerName);
        var repeat = await database.RentalRequests.AsNoTracking().SingleAsync();
        Assert.Equal(stored.DecisionAtUtc, repeat.DecisionAtUtc); Assert.Equal(stored.CompletedAtUtc, repeat.CompletedAtUtc);
        Assert.Equal(SharedResource.Get("RentalManagement." + char.ToUpperInvariant(action[0]) + action[1..] + "Repeated"), controller.TempData["RentalManagementFeedback"]);
    }

    /// <summary>Supplies one deterministic UTC date for every advisory action calculation.</summary>
    private sealed class HistoryClock : TimeProvider
    {
        /// <summary>Returns the test calendar boundary independent of the machine timezone.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
    }

    /// <summary>Counts actual relational reads to detect per-rental queries or confidential columns.</summary>
    private sealed class ReadCounter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();
        /// <summary>Observes generated SQL without altering command execution.</summary>
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command,
            CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        { Commands.Add(command.CommandText); return ValueTask.FromResult(result); }
    }
}
