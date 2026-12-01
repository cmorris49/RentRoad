using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises owner availability operations and reservation protection in isolated relational databases.
/// </summary>
public sealed class ListingAvailabilityTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly ManualTimeProvider clock = new();
    private readonly DateOnly start = new(2026, 12, 1);
    private ListingTestDbContext context = null!;
    private ListingService service = null!;

    /// <summary>
    /// Creates a private database and accounts without reading Azure configuration.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        context = new ListingTestDbContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" },
            new ApplicationUser { Id = "other", DisplayName = "Other" }, new ApplicationUser { Id = "renter", DisplayName = "Renter" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = new ListingService(context, clock);
    }

    /// <summary>
    /// Disposes the private database after each test.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
    }

    /// <summary>
    /// Verifies window CRUD, stable record ownership, and parent timestamp preservation.
    /// </summary>
    [Fact]
    public async Task Windows_CreateUpdateAndRemoveWithoutChangingListingIdentity()
    {
        var listing = await DraftAsync();
        clock.Advance();
        var created = await service.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), Period(0, 10));
        Assert.True(created.IsSuccess);
        Assert.True(created.Value!.AvailabilityWindowId > 0);
        var id = created.Value.AvailabilityWindowId;
        clock.Advance();
        var updated = await service.UpdateAvailabilityWindowAsync(listing.ListingId, id, Principal(), Period(1, 12));
        Assert.True(updated.IsSuccess);
        Assert.Equal(id, updated.Value!.AvailabilityWindowId);
        Assert.Equal(listing.ListingId, updated.Value.ListingId);
        Assert.Equal(start.AddDays(1), updated.Value.StartDate);
        clock.Advance();

        var removed = await service.RemoveAvailabilityWindowAsync(listing.ListingId, id, Principal());

        Assert.True(removed.IsSuccess);
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal("owner", stored.OwnerId);
        Assert.Equal(listing.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, stored.UpdatedAtUtc);
        Assert.Equal(ListingStatus.Draft, stored.Status);
        Assert.Null(stored.PublishedAtUtc);
    }

    /// <summary>
    /// Verifies block CRUD permits a draft without windows and normalizes private reasons.
    /// </summary>
    [Fact]
    public async Task Blocks_CreateUpdateAndRemoveWithOptionalPrivateReasons()
    {
        var listing = await DraftAsync();
        clock.Advance();
        var created = await service.CreateAvailabilityBlockAsync(listing.ListingId, Principal(), Block(2, 4, "  Maintenance  "));
        Assert.True(created.IsSuccess);
        Assert.Equal("Maintenance", created.Value!.Reason);
        var id = created.Value.AvailabilityBlockId;
        clock.Advance();
        var updated = await service.UpdateAvailabilityBlockAsync(listing.ListingId, id, Principal(), Block(3, 6, "   "));
        Assert.True(updated.IsSuccess);
        Assert.Equal(id, updated.Value!.AvailabilityBlockId);
        Assert.Equal(listing.ListingId, updated.Value.ListingId);
        Assert.Null(updated.Value.Reason);
        clock.Advance();

        Assert.True((await service.RemoveAvailabilityBlockAsync(listing.ListingId, id, Principal())).IsSuccess);

        Assert.Empty(await context.AvailabilityBlocks.ToListAsync());
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(listing.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies overlapping and adjacent windows are allowed while exact duplicates and duplicate updates are rejected.
    /// </summary>
    [Fact]
    public async Task Windows_AllowOverlapAndAdjacencyButRejectExactDuplicates()
    {
        var listing = await DraftAsync();
        var first = await WindowAsync(listing.ListingId, 0, 5);
        var adjacent = await WindowAsync(listing.ListingId, 5, 10);
        await WindowAsync(listing.ListingId, 3, 8);

        var duplicate = await service.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), Period(0, 5));
        var duplicateUpdate = await service.UpdateAvailabilityWindowAsync(listing.ListingId, adjacent.AvailabilityWindowId, Principal(), Period(0, 5));
        var unchanged = await service.UpdateAvailabilityWindowAsync(listing.ListingId, first.AvailabilityWindowId, Principal(), Period(0, 5));

        Assert.Equal(ListingServiceStatus.ValidationFailed, duplicate.Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed, duplicateUpdate.Status);
        Assert.True(unchanged.IsSuccess);
        Assert.Equal(3, await context.AvailabilityWindows.CountAsync());
    }

    /// <summary>
    /// Verifies independent overlapping blocks retain their reasons and exact duplicate ranges are rejected.
    /// </summary>
    [Fact]
    public async Task Blocks_AllowOverlapAdjacencyAndDatesOutsideWindowsButRejectDuplicates()
    {
        var listing = await DraftAsync();
        await WindowAsync(listing.ListingId, 10, 20);
        var first = await BlockAsync(listing.ListingId, 0, 3, "Maintenance");
        await BlockAsync(listing.ListingId, 3, 5, "Owner use");
        var overlapping = await BlockAsync(listing.ListingId, 2, 4, "Inspection");

        var duplicate = await service.CreateAvailabilityBlockAsync(listing.ListingId, Principal(), Block(0, 3, "Different reason"));
        var duplicateUpdate = await service.UpdateAvailabilityBlockAsync(listing.ListingId, overlapping.AvailabilityBlockId, Principal(), Block(0, 3));
        var reasonOnly = await service.UpdateAvailabilityBlockAsync(listing.ListingId, first.AvailabilityBlockId, Principal(), Block(0, 3, "Updated reason"));

        Assert.Equal(ListingServiceStatus.ValidationFailed, duplicate.Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed, duplicateUpdate.Status);
        Assert.True(reasonOnly.IsSuccess);
        Assert.Equal("Updated reason", reasonOnly.Value!.Reason);
        Assert.Equal(3, await context.AvailabilityBlocks.CountAsync());
    }

    /// <summary>
    /// Verifies duplicate rules are scoped to a listing rather than applied across the marketplace.
    /// </summary>
    [Fact]
    public async Task Availability_AllowsTheSameDatesForDifferentListings()
    {
        var first = await DraftAsync();
        var second = await DraftAsync();

        await WindowAsync(first.ListingId, 0, 10);
        await WindowAsync(second.ListingId, 0, 10);
        await BlockAsync(first.ListingId, 2, 3);
        await BlockAsync(second.ListingId, 2, 3);

        Assert.Equal(2, await context.AvailabilityWindows.CountAsync());
        Assert.Equal(2, await context.AvailabilityBlocks.CountAsync());
    }

    /// <summary>
    /// Verifies invalid or unspecified dates cannot create availability records or change timestamps.
    /// </summary>
    [Theory]
    [InlineData(false, "Equal")]
    [InlineData(false, "Reversed")]
    [InlineData(false, "Unspecified")]
    [InlineData(true, "Equal")]
    [InlineData(true, "Reversed")]
    [InlineData(true, "Unspecified")]
    public async Task Availability_RejectsInvalidDateRanges(bool block, string invalid)
    {
        var listing = await DraftAsync();
        clock.Advance();
        var from = invalid == "Unspecified" ? default : start;
        var until = invalid == "Equal" ? start : invalid == "Reversed" ? start.AddDays(-1) : start.AddDays(1);
        var status = block
            ? (await service.CreateAvailabilityBlockAsync(listing.ListingId, Principal(), new(from, until))).Status
            : (await service.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), new(from, until))).Status;

        Assert.Equal(ListingServiceStatus.ValidationFailed, status);
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
        Assert.Empty(await context.AvailabilityBlocks.ToListAsync());
        Assert.Equal(listing.UpdatedAtUtc, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies invalid updates preserve the original row even if the context is saved afterward.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Availability_RejectsInvalidUpdatesWithoutLeakingTrackedChanges(bool block)
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        var exception = await BlockAsync(listing.ListingId, 12, 13, "Original");
        var before = (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc;
        clock.Advance();

        var status = block
            ? (await service.UpdateAvailabilityBlockAsync(listing.ListingId, exception.AvailabilityBlockId, Principal(), Block(5, 5, "Changed"))).Status
            : (await service.UpdateAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal(), Period(5, 5))).Status;
        await context.SaveChangesAsync();

        Assert.Equal(ListingServiceStatus.ValidationFailed, status);
        context.ChangeTracker.Clear();
        Assert.Equal(start, (await context.AvailabilityWindows.SingleAsync()).StartDate);
        Assert.Equal("Original", (await context.AvailabilityBlocks.SingleAsync()).Reason);
        Assert.Equal(before, (await context.Listings.SingleAsync()).UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies absent input and overlong block reasons produce validation errors.
    /// </summary>
    [Fact]
    public async Task Availability_RejectsMissingInputAndOverlongReasons()
    {
        var listing = await DraftAsync();
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), null)).Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.CreateAvailabilityBlockAsync(listing.ListingId, Principal(), null)).Status);

        var invalid = await service.CreateAvailabilityBlockAsync(listing.ListingId, Principal(), Block(0, 1, new string('a', 251)));

        Assert.Equal(ListingServiceStatus.ValidationFailed, invalid.Status);
        Assert.Contains(invalid.Errors, error => error.Field == nameof(AvailabilityBlock.Reason));
        Assert.Empty(await context.AvailabilityBlocks.ToListAsync());
    }

    /// <summary>
    /// Verifies every operation authenticates and authorizes before changing stored availability.
    /// </summary>
    [Theory]
    [InlineData("CreateWindow")]
    [InlineData("UpdateWindow")]
    [InlineData("RemoveWindow")]
    [InlineData("CreateBlock")]
    [InlineData("UpdateBlock")]
    [InlineData("RemoveBlock")]
    public async Task Availability_RejectsUnauthorizedChangesAndAllowsArchivedOwners(string operation)
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        var block = await BlockAsync(listing.ListingId, 12, 13);

        Assert.Equal(ListingServiceStatus.Unauthenticated, await InvokeAsync(operation, listing.ListingId, window.AvailabilityWindowId, block.AvailabilityBlockId, null));
        Assert.Equal(ListingServiceStatus.Unauthenticated, await InvokeAsync(operation, listing.ListingId, window.AvailabilityWindowId, block.AvailabilityBlockId,
            new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") }))));
        Assert.Equal(ListingServiceStatus.Forbidden, await InvokeAsync(operation, listing.ListingId, window.AvailabilityWindowId, block.AvailabilityBlockId, Principal("other")));
        Assert.Equal(ListingServiceStatus.NotFound, await InvokeAsync(operation, 999, window.AvailabilityWindowId, block.AvailabilityBlockId, Principal()));
        Assert.True((await service.ArchiveAsync(listing.ListingId, Principal())).IsSuccess);
        Assert.Equal(ListingServiceStatus.Success, await InvokeAsync(operation, listing.ListingId, window.AvailabilityWindowId, block.AvailabilityBlockId, Principal()));
        Assert.Equal(operation == "RemoveWindow" ? 0 : operation == "CreateWindow" ? 2 : 1, await context.AvailabilityWindows.CountAsync());
        Assert.Equal(operation == "RemoveBlock" ? 0 : operation == "CreateBlock" ? 2 : 1, await context.AvailabilityBlocks.CountAsync());
        Assert.Equal(ListingStatus.Archived, (await context.Listings.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>
    /// Verifies update and removal cannot address records belonging to another listing, even for the same owner.
    /// </summary>
    [Theory]
    [InlineData("UpdateWindow")]
    [InlineData("RemoveWindow")]
    [InlineData("UpdateBlock")]
    [InlineData("RemoveBlock")]
    public async Task Availability_RejectsMissingForeignAndInvalidChildIds(string operation)
    {
        var listing = await DraftAsync();
        var other = await DraftAsync();
        var foreignWindow = await WindowAsync(other.ListingId, 0, 10);
        var foreignBlock = await BlockAsync(other.ListingId, 12, 13);

        Assert.Equal(ListingServiceStatus.NotFound, await InvokeAsync(operation, listing.ListingId,
            foreignWindow.AvailabilityWindowId, foreignBlock.AvailabilityBlockId, Principal()));
        Assert.Equal(ListingServiceStatus.NotFound, await InvokeAsync(operation, listing.ListingId, 999, 999, Principal()));
        Assert.Equal(ListingServiceStatus.ValidationFailed, await InvokeAsync(operation, listing.ListingId, 0, 0, Principal()));
        Assert.Equal(ListingServiceStatus.ValidationFailed, await InvokeAsync(operation, listing.ListingId, -1, -1, Principal()));
        Assert.Single(await context.AvailabilityWindows.ToListAsync());
        Assert.Single(await context.AvailabilityBlocks.ToListAsync());
    }

    /// <summary>
    /// Verifies approved and active rentals cannot lose any part of their covered period.
    /// </summary>
    [Theory]
    [InlineData(RentalStatus.Approved)]
    [InlineData(RentalStatus.Active)]
    public async Task Windows_ProtectApprovedAndActiveReservations(RentalStatus status)
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        await ReservationAsync(listing.ListingId, status);
        var before = (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc;
        clock.Advance();

        Assert.Equal(ListingServiceStatus.Conflict,
            (await service.RemoveAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal())).Status);
        Assert.Equal(ListingServiceStatus.Conflict,
            (await service.UpdateAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal(), Period(3, 10))).Status);
        Assert.Equal(ListingServiceStatus.Conflict,
            (await service.UpdateAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal(), Period(0, 7))).Status);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        Assert.Equal(start, (await context.AvailabilityWindows.SingleAsync()).StartDate);
        Assert.Equal(before, (await context.Listings.SingleAsync()).UpdatedAtUtc);
        Assert.True((await service.UpdateAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal(), Period(1, 9))).IsSuccess);
        var rental = await context.RentalRequests.AsNoTracking().SingleAsync();
        Assert.Equal(status, rental.Status);
        Assert.Equal(6000L, rental.TotalPriceCents);
    }

    /// <summary>
    /// Verifies overlapping blocks are rejected but exact rental boundaries remain available for owner blocks.
    /// </summary>
    [Theory]
    [InlineData(RentalStatus.Approved)]
    [InlineData(RentalStatus.Active)]
    public async Task Blocks_ProtectReservationsWithEndExclusiveBoundaries(RentalStatus status)
    {
        var listing = await DraftAsync();
        await WindowAsync(listing.ListingId, 0, 10);
        var outside = await BlockAsync(listing.ListingId, 12, 13, "Original");
        await ReservationAsync(listing.ListingId, status);

        Assert.Equal(ListingServiceStatus.Conflict,
            (await service.CreateAvailabilityBlockAsync(listing.ListingId, Principal(), Block(3, 4))).Status);
        Assert.Equal(ListingServiceStatus.Conflict,
            (await service.UpdateAvailabilityBlockAsync(listing.ListingId, outside.AvailabilityBlockId, Principal(), Block(1, 3, "Changed"))).Status);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        Assert.Equal("Original", (await context.AvailabilityBlocks.SingleAsync()).Reason);
        await BlockAsync(listing.ListingId, 0, 2);
        await BlockAsync(listing.ListingId, 8, 10);
        Assert.True((await service.RemoveAvailabilityBlockAsync(listing.ListingId, outside.AvailabilityBlockId, Principal())).IsSuccess);
        Assert.Equal(2, await context.AvailabilityBlocks.CountAsync());
    }

    /// <summary>
    /// Verifies redundant windows can be removed while the union of adjacent or overlapping windows covers a rental.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(3)]
    public async Task Windows_UseUnionCoverageInsteadOfRequiringOneContainingWindow(int secondStart)
    {
        var listing = await DraftAsync();
        var broad = await WindowAsync(listing.ListingId, 0, 10);
        await WindowAsync(listing.ListingId, 0, 5);
        await WindowAsync(listing.ListingId, secondStart, 10);
        await ReservationAsync(listing.ListingId, RentalStatus.Approved);

        var removed = await service.RemoveAvailabilityWindowAsync(listing.ListingId, broad.AvailabilityWindowId, Principal());

        Assert.True(removed.IsSuccess);
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync());
    }

    /// <summary>
    /// Verifies a one-day gap inside a protected reservation is rejected even when outer dates cover it.
    /// </summary>
    [Theory]
    [InlineData(RentalStatus.Approved)]
    [InlineData(RentalStatus.Active)]
    public async Task ListingUpdate_CannotBypassReservationCoverageOrLeakScalarChanges(RentalStatus status)
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        await ReservationAsync(listing.ListingId, status);
        var before = (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc;
        clock.Advance();

        var rejected = await service.UpdateAsync(listing.ListingId, Principal(), new ListingUpdate
        {
            Title = "Must not persist", AvailabilityWindows = new[] { Period(0, 4), Period(5, 10) }
        });
        await context.SaveChangesAsync();

        Assert.Equal(ListingServiceStatus.Conflict, rejected.Status);
        context.ChangeTracker.Clear();
        Assert.Equal(window.AvailabilityWindowId, (await context.AvailabilityWindows.SingleAsync()).AvailabilityWindowId);
        var stored = await context.Listings.SingleAsync();
        Assert.Null(stored.Title);
        Assert.Equal(before, stored.UpdatedAtUtc);
        var allowed = await service.UpdateAsync(listing.ListingId, Principal(), new ListingUpdate
        {
            AvailabilityWindows = new[] { Period(0, 4), Period(4, 10) }
        });
        Assert.True(allowed.IsSuccess);
    }

    /// <summary>
    /// Verifies the existing bulk window replacement path rejects duplicate ranges before saving.
    /// </summary>
    [Fact]
    public async Task ListingUpdate_RejectsDuplicateWindowReplacements()
    {
        var listing = await DraftAsync();

        var result = await service.UpdateAsync(listing.ListingId, Principal(), new ListingUpdate
        {
            AvailabilityWindows = new[] { Period(0, 10), Period(0, 10) }
        });

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
    }

    /// <summary>
    /// Verifies nonreserved rental states do not unnecessarily constrain owner availability changes.
    /// </summary>
    [Theory]
    [InlineData(RentalStatus.Pending)]
    [InlineData(RentalStatus.Declined)]
    [InlineData(RentalStatus.Completed)]
    [InlineData(RentalStatus.Cancelled)]
    public async Task Availability_OnlyProtectsApprovedAndActiveRentals(RentalStatus status)
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        await ReservationAsync(listing.ListingId, status);

        await BlockAsync(listing.ListingId, 3, 4);
        Assert.True((await service.RemoveAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal())).IsSuccess);

        Assert.Equal(status, (await context.RentalRequests.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
    }

    /// <summary>
    /// Verifies reservations for another listing cannot block the selected owner's changes.
    /// </summary>
    [Fact]
    public async Task Availability_ProtectsOnlyReservationsForTheSelectedListing()
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        var other = await DraftAsync("other");
        await WindowAsync(other.ListingId, 0, 10, "other");
        await ReservationAsync(other.ListingId, RentalStatus.Approved);

        await BlockAsync(listing.ListingId, 3, 4);
        Assert.True((await service.RemoveAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal())).IsSuccess);
        Assert.Single(await context.RentalRequests.ToListAsync());
    }

    /// <summary>
    /// Verifies published and paused listings retain at least one window without automatic state changes.
    /// </summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task Windows_PreservePublicationRequirementsAndTimestamps(ListingStatus status)
    {
        var listing = await PublishedAsync(status);
        var window = await context.AvailabilityWindows.AsNoTracking().SingleAsync();
        var before = listing.UpdatedAtUtc;
        clock.Advance();

        var rejected = await service.RemoveAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal());

        Assert.Equal(ListingServiceStatus.ValidationFailed, rejected.Status);
        Assert.Contains(rejected.Errors, error => error.Field == nameof(Listing.AvailabilityWindows));
        Assert.Equal(before, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
        await WindowAsync(listing.ListingId, 12, 20);
        Assert.True((await service.RemoveAvailabilityWindowAsync(listing.ListingId, window.AvailabilityWindowId, Principal())).IsSuccess);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(status, stored.Status);
        Assert.Equal(listing.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(listing.PublishedAtUtc, stored.PublishedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies full temporary blocking does not remove windows or unnecessarily unpublish the listing.
    /// </summary>
    [Fact]
    public async Task Blocks_CanTemporarilyCoverAllPublishedDatesWithoutChangingListingState()
    {
        var listing = await PublishedAsync();

        await BlockAsync(listing.ListingId, 0, 10, "Temporary owner use");

        Assert.Equal(ListingStatus.Published, (await context.Listings.AsNoTracking().SingleAsync()).Status);
        Assert.True((await service.ValidateForPublicationAsync(listing.ListingId, Principal())).IsSuccess);
        Assert.Single(await context.AvailabilityWindows.ToListAsync());
    }

    /// <summary>
    /// Verifies owner retrieval supplies editable block IDs and private reasons without changing public contracts.
    /// </summary>
    [Fact]
    public async Task GetOwnerListingsAsync_IncludesEditableWindowAndBlockMetadata()
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        var block = await BlockAsync(listing.ListingId, 2, 3, "Private maintenance");

        var result = await service.GetOwnerListingsAsync(Principal());

        Assert.Equal(window.AvailabilityWindowId, Assert.Single(Assert.Single(result.Value!).AvailabilityWindows).AvailabilityWindowId);
        Assert.Equal(block.AvailabilityBlockId, Assert.Single(result.Value![0].AvailabilityBlocks).AvailabilityBlockId);
        Assert.Equal("Private maintenance", result.Value[0].AvailabilityBlocks.Single().Reason);
    }

    /// <summary>
    /// Verifies independent availability writes never discard or silently persist caller changes.
    /// </summary>
    [Theory]
    [InlineData("CreateWindow")]
    [InlineData("UpdateWindow")]
    [InlineData("RemoveWindow")]
    [InlineData("CreateBlock")]
    [InlineData("UpdateBlock")]
    [InlineData("RemoveBlock")]
    [InlineData("BulkUpdate")]
    [InlineData("Publish")]
    public async Task Availability_PreservesPendingCallerChanges(string operation)
    {
        var listing = await DraftAsync();
        var window = await WindowAsync(listing.ListingId, 0, 10);
        var block = await BlockAsync(listing.ListingId, 12, 13);
        var tracked = await context.Listings.SingleAsync();
        tracked.Title = "Unsaved title";

        var status = operation switch
        {
            "BulkUpdate" => (await service.UpdateAsync(listing.ListingId, Principal(),
                new ListingUpdate { AvailabilityWindows = new[] { Period(0, 20) } })).Status,
            "Publish" => (await service.PublishAsync(listing.ListingId, Principal())).Status,
            _ => await InvokeAsync(operation, listing.ListingId, window.AvailabilityWindowId, block.AvailabilityBlockId, Principal())
        };

        Assert.Equal(ListingServiceStatus.Conflict, status);
        Assert.Equal(EntityState.Modified, context.Entry(tracked).State);
        Assert.Equal("Unsaved title", tracked.Title);
        Assert.Null((await context.Listings.AsNoTracking().SingleAsync()).Title);
        Assert.Single(await context.AvailabilityWindows.AsNoTracking().ToListAsync());
        Assert.Single(await context.AvailabilityBlocks.AsNoTracking().ToListAsync());
    }

    /// <summary>
    /// Verifies availability refuses to open an independent unit of work inside a caller transaction.
    /// </summary>
    [Fact]
    public async Task Availability_RejectsCallerTransactionWithoutChangingIt()
    {
        var listing = await DraftAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();

        var result = await service.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), Period(0, 10));

        Assert.Equal(ListingServiceStatus.Conflict, result.Status);
        Assert.Same(transaction, context.Database.CurrentTransaction);
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
    }

    /// <summary>
    /// Verifies failures after a database save roll back availability and the parent timestamp together.
    /// </summary>
    [Fact]
    public async Task Availability_RollsBackFailedSaveWithoutLeakingTrackedState()
    {
        var listing = await DraftAsync();
        var interceptor = new FailAfterSaveInterceptor(new InvalidOperationException("Simulated save failure"));
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).AddInterceptors(interceptor).Options;
        await using var failingContext = new ListingTestDbContext(options);
        var failingService = new ListingService(failingContext, clock);
        clock.Advance();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingService.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), Period(0, 10)));
        await failingContext.SaveChangesAsync();

        Assert.Empty(await context.AvailabilityWindows.AsNoTracking().ToListAsync());
        Assert.Equal(listing.UpdatedAtUtc, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
        Assert.False(failingContext.ChangeTracker.HasChanges());
        Assert.True((await failingService.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), Period(0, 10))).IsSuccess);
    }

    /// <summary>
    /// Verifies a retry rechecks persisted dates using fresh state and commits exactly one window.
    /// </summary>
    [Fact]
    public async Task Availability_RetriesTheWholeTransactionWithFreshState()
    {
        var listing = await DraftAsync();
        var interceptor = new FailAfterSaveInterceptor(new TimeoutException("Simulated transient save failure"));
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(dependencies => new TestRetryStrategy(dependencies)))
            .AddInterceptors(interceptor).Options;
        await using var retryContext = new ListingTestDbContext(options);
        var retryService = new ListingService(retryContext, clock);
        clock.Advance();

        var result = await retryService.CreateAvailabilityWindowAsync(listing.ListingId, Principal(), Period(0, 10));

        Assert.True(result.IsSuccess);
        Assert.Equal(2, interceptor.SaveAttempts);
        Assert.Equal(result.Value!.AvailabilityWindowId,
            (await context.AvailabilityWindows.AsNoTracking().SingleAsync()).AvailabilityWindowId);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
        Assert.False(retryContext.ChangeTracker.HasChanges());
    }

    /// <summary>
    /// Invokes a selected availability operation for shared ownership and missing-record tests.
    /// </summary>
    private async Task<ListingServiceStatus> InvokeAsync(string operation, int listingId, int windowId, int blockId, ClaimsPrincipal? user) =>
        operation switch
        {
            "CreateWindow" => (await service.CreateAvailabilityWindowAsync(listingId, user, Period(20, 25))).Status,
            "UpdateWindow" => (await service.UpdateAvailabilityWindowAsync(listingId, windowId, user, Period(0, 9))).Status,
            "RemoveWindow" => (await service.RemoveAvailabilityWindowAsync(listingId, windowId, user)).Status,
            "CreateBlock" => (await service.CreateAvailabilityBlockAsync(listingId, user, Block(20, 25))).Status,
            "UpdateBlock" => (await service.UpdateAvailabilityBlockAsync(listingId, blockId, user, Block(14, 16))).Status,
            _ => (await service.RemoveAvailabilityBlockAsync(listingId, blockId, user)).Status
        };

    /// <summary>
    /// Creates an owned draft through the listing service and detaches fixture state.
    /// </summary>
    private async Task<Listing> DraftAsync(string ownerId = "owner")
    {
        var result = await service.CreateDraftAsync(Principal(ownerId));
        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Creates a valid window through the availability API.
    /// </summary>
    private async Task<AvailabilityWindow> WindowAsync(int listingId, int from, int until, string ownerId = "owner")
    {
        var result = await service.CreateAvailabilityWindowAsync(listingId, Principal(ownerId), Period(from, until));
        Assert.True(result.IsSuccess, string.Join("; ", result.Errors.Select(error => error.Message)));
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Creates a valid owner block through the availability API.
    /// </summary>
    private async Task<AvailabilityBlock> BlockAsync(int listingId, int from, int until, string? reason = null)
    {
        var result = await service.CreateAvailabilityBlockAsync(listingId, Principal(), Block(from, until, reason));
        Assert.True(result.IsSuccess, string.Join("; ", result.Errors.Select(error => error.Message)));
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Seeds only an isolated rental record to exercise reservation preservation without implementing booking.
    /// </summary>
    private async Task ReservationAsync(int listingId, RentalStatus status)
    {
        context.RentalRequests.Add(new RentalRequest
        {
            ListingId = listingId, RenterId = "renter", StartDate = start.AddDays(2), EndDate = start.AddDays(8),
            DailyPriceAtRequestCents = 1000, TotalPriceCents = 6000, Status = status,
            CreatedAtUtc = clock.GetUtcNow().UtcDateTime
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Creates a complete published fixture using existing management operations and isolated image metadata.
    /// </summary>
    private async Task<Listing> PublishedAsync(ListingStatus status = ListingStatus.Published)
    {
        var listing = await DraftAsync();
        await WindowAsync(listing.ListingId, 0, 10);
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal(), new ListingUpdate
        {
            Title = "Drill", Description = "Drill with charger", Category = ListingCategory.Tools,
            Condition = ItemCondition.Good, DailyPriceCents = 1000, PickupArea = "Vancouver"
        })).IsSuccess);
        context.ListingImages.Add(new ListingImage
        {
            ListingId = listing.ListingId, ContainerName = "images", BlobName = "drill.png", ContentType = "image/png",
            SizeBytes = 100, CreatedAtUtc = clock.GetUtcNow().UtcDateTime
        });
        await context.SaveChangesAsync();
        var published = await service.PublishAsync(listing.ListingId, Principal());
        Assert.True(published.IsSuccess);
        if (status != ListingStatus.Published)
        {
            context.Listings.Attach(published.Value!);
            published.Value!.Status = status;
            await context.SaveChangesAsync();
        }
        context.ChangeTracker.Clear();
        return published.Value!;
    }

    /// <summary>
    /// Produces a half-open availability period relative to the controlled fixture date.
    /// </summary>
    private ListingAvailabilityPeriod Period(int from, int until) => new(start.AddDays(from), start.AddDays(until));

    /// <summary>
    /// Produces an unavailable period and optional reason relative to the controlled fixture date.
    /// </summary>
    private ListingAvailabilityBlockUpdate Block(int from, int until, string? reason = null) =>
        new(start.AddDays(from), start.AddDays(until), reason);

    /// <summary>
    /// Produces a trusted Identity test principal without using the live authentication configuration.
    /// </summary>
    private static ClaimsPrincipal Principal(string ownerId = "owner") =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, ownerId) }, "TestIdentity"));

    /// <summary>
    /// Injects one post-save failure to exercise rollback before the transaction can commit.
    /// </summary>
    private sealed class FailAfterSaveInterceptor : SaveChangesInterceptor
    {
        private readonly Exception failure;
        public int SaveAttempts { get; private set; }

        /// <summary>
        /// Selects the exception thrown after the first isolated database save.
        /// </summary>
        public FailAfterSaveInterceptor(Exception failure) => this.failure = failure;

        /// <summary>
        /// Fails only the first completed save while allowing subsequent retries to succeed.
        /// </summary>
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            SaveAttempts++;
            if (SaveAttempts == 1)
            {
                throw failure;
            }
            return new ValueTask<int>(result);
        }
    }

    /// <summary>
    /// Retries one simulated timeout without relying on a live SQL Server or network failure.
    /// </summary>
    private sealed class TestRetryStrategy : ExecutionStrategy
    {
        /// <summary>
        /// Configures one immediate retry for the isolated test provider.
        /// </summary>
        public TestRetryStrategy(ExecutionStrategyDependencies dependencies) : base(dependencies, 1, TimeSpan.Zero)
        {
        }

        /// <summary>
        /// Treats only injected timeout failures as transient.
        /// </summary>
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    /// <summary>
    /// Supplies deterministic timestamps for successful and rejected availability changes.
    /// </summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset current = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

        /// <summary>
        /// Retrieves the current controlled UTC time.
        /// </summary>
        public override DateTimeOffset GetUtcNow() => current;

        /// <summary>
        /// Advances the fixture clock by one hour.
        /// </summary>
        public void Advance() => current = current.AddHours(1);
    }
}
