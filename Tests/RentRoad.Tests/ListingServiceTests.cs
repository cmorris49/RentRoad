using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises listing business rules against a separate relational in-memory database for each test.
/// </summary>
public sealed class ListingServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly ManualTimeProvider clock = new();
    private ListingTestDbContext context = null!;
    private ListingService service = null!;

    /// <summary>
    /// Creates isolated tables and the minimum accounts needed for ownership checks.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        context = new ListingTestDbContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(
            new ApplicationUser { Id = "owner", DisplayName = "Owner" },
            new ApplicationUser { Id = "other", DisplayName = "Other Owner" },
            new ApplicationUser { Id = "renter", DisplayName = "Renter" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = new ListingService(context, clock);
    }

    /// <summary>
    /// Disposes the context and its private in-memory database.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
    }

    /// <summary>
    /// Verifies that an empty draft uses the authenticated account and controlled UTC timestamps.
    /// </summary>
    [Fact]
    public async Task CreateDraftAsync_AssignsAuthenticatedOwnerAndAllowsMissingDetails()
    {
        var principal = Principal("owner");
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(ClaimTypes.Name, "other"));
        var result = await service.CreateDraftAsync(principal);

        Assert.True(result.IsSuccess);
        Assert.Equal("owner", result.Value!.OwnerId);
        Assert.Equal(ListingStatus.Draft, result.Value.Status);
        Assert.Null(result.Value.Title);
        Assert.Null(result.Value.DailyPriceCents);
        Assert.Null(result.Value.PublishedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, result.Value.CreatedAtUtc);
        Assert.Equal(result.Value.CreatedAtUtc, result.Value.UpdatedAtUtc);
        context.ChangeTracker.Clear();
        Assert.Equal(DateTimeKind.Utc, (await context.Listings.SingleAsync()).CreatedAtUtc.Kind);
    }

    /// <summary>
    /// Verifies that a claims identifier alone does not authenticate any listing operation.
    /// </summary>
    [Fact]
    public async Task AllOperations_RejectAnonymousOrMissingIdentityClaims()
    {
        var principals = new ClaimsPrincipal?[]
        {
            null,
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") })),
            new(new ClaimsIdentity(Array.Empty<Claim>(), "TestIdentity"))
        };
        foreach (var principal in principals)
        {
            Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.CreateDraftAsync(principal)).Status);
            Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.UpdateAsync(1, principal, new ListingUpdate())).Status);
            Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.PublishAsync(1, principal)).Status);
            Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.ValidateForPublicationAsync(1, principal)).Status);
            Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.ArchiveAsync(1, principal)).Status);
            Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.GetOwnerListingsAsync(principal)).Status);
        }
        Assert.Empty(await context.Listings.ToListAsync());
    }

    /// <summary>
    /// Verifies that deleted or nonexistent accounts cannot create orphaned listings.
    /// </summary>
    [Fact]
    public async Task CreateDraftAsync_ReturnsMissingAccountWithoutInserting()
    {
        var result = await service.CreateDraftAsync(Principal("missing-account"));

        Assert.Equal(ListingServiceStatus.NotFound, result.Status);
        Assert.Empty(await context.Listings.ToListAsync());
    }

    /// <summary>
    /// Verifies ownership authorization for every operation that addresses an existing listing.
    /// </summary>
    [Theory]
    [InlineData("Update")]
    [InlineData("Validate")]
    [InlineData("Publish")]
    [InlineData("Archive")]
    public async Task OwnerOperations_RejectAnotherOwnerWithoutChanges(string operation)
    {
        var listing = await CreatePublishableListingAsync();
        var before = listing.UpdatedAtUtc;
        clock.Advance(TimeSpan.FromHours(1));

        var result = await InvokeAsync(operation, listing.ListingId, Principal("other"));

        Assert.Equal(ListingServiceStatus.Forbidden, result.Status);
        Assert.Null(result.Value);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal("owner", stored.OwnerId);
        Assert.Equal(ListingStatus.Draft, stored.Status);
        Assert.Equal("Cordless drill", stored.Title);
        Assert.Equal(before, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies meaningful missing-listing results independently of input validation.
    /// </summary>
    [Theory]
    [InlineData("Update")]
    [InlineData("Validate")]
    [InlineData("Publish")]
    [InlineData("Archive")]
    public async Task OwnerOperations_ReturnNotFoundForMissingListings(string operation)
    {
        var result = await InvokeAsync(operation, 999, Principal("owner"));

        Assert.Equal(ListingServiceStatus.NotFound, result.Status);
        Assert.Contains(result.Errors, error => error.Field == nameof(Listing.ListingId));
    }

    /// <summary>
    /// Verifies saving partial drafts, optional zero prices, whitespace normalization, and immutable creation data.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_SavesIncompleteDraftAndPreservesOwnershipAndCreationTime()
    {
        var listing = await CreateDraftAsync();
        clock.Advance(TimeSpan.FromHours(1));

        var result = await service.UpdateAsync(listing.ListingId, Principal("owner"),
            new ListingUpdate { Title = "  Drill  ", Description = "  ", DailyPriceCents = 0 });

        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal("Drill", stored.Title);
        Assert.Null(stored.Description);
        Assert.Null(stored.Category);
        Assert.Equal(0L, stored.DailyPriceCents);
        Assert.Equal(ListingStatus.Draft, stored.Status);
        Assert.Equal("owner", stored.OwnerId);
        Assert.Equal(listing.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies that invalid supplied draft values fail in the service before persistence.
    /// </summary>
    [Theory]
    [InlineData("Title")]
    [InlineData("Description")]
    [InlineData("PickupArea")]
    [InlineData("Category")]
    [InlineData("Condition")]
    [InlineData("DailyPriceCents")]
    [InlineData("Latitude")]
    [InlineData("Longitude")]
    public async Task UpdateAsync_RejectsInvalidDraftValuesWithoutLeakingChanges(string field)
    {
        var listing = await CreateDraftAsync();
        var invalid = field switch
        {
            "Title" => new ListingUpdate { Title = new string('a', 151) },
            "Description" => new ListingUpdate { Description = new string('a', 2001) },
            "PickupArea" => new ListingUpdate { PickupArea = new string('a', 151) },
            "Category" => new ListingUpdate { Category = (ListingCategory)999 },
            "Condition" => new ListingUpdate { Condition = (ItemCondition)999 },
            "DailyPriceCents" => new ListingUpdate { Title = "Must not leak", DailyPriceCents = -1 },
            "Latitude" => new ListingUpdate { Latitude = double.NaN },
            _ => new ListingUpdate { Longitude = 181 }
        };
        clock.Advance(TimeSpan.FromHours(1));

        var result = await service.UpdateAsync(listing.ListingId, Principal("owner"), invalid);
        await service.CreateDraftAsync(Principal("owner"));

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Contains(result.Errors, error => error.Field == field);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync(item => item.ListingId == listing.ListingId);
        Assert.Null(stored.Title);
        Assert.Equal(listing.UpdatedAtUtc, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies that absent update data yields an actionable failure.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_RejectsMissingDetails()
    {
        var listing = await CreateDraftAsync();

        var result = await service.UpdateAsync(listing.ListingId, Principal("owner"), null);

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
    }

    /// <summary>
    /// Verifies adjacent windows, null-as-unchanged, and empty-as-clear draft availability updates.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_ManagesDraftWindowsWithoutTouchingOtherListings()
    {
        var listing = await CreateDraftAsync();
        var other = await CreateDraftAsync("other");
        Assert.True((await service.UpdateAsync(other.ListingId, Principal("other"), ValidDetails())).IsSuccess);
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"), ValidDetails())).IsSuccess);

        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"), new ListingUpdate { Title = "Draft" })).IsSuccess);
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync(window => window.ListingId == listing.ListingId));
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"),
            new ListingUpdate { AvailabilityWindows = Array.Empty<ListingAvailabilityPeriod>() })).IsSuccess);
        Assert.Equal(0, await context.AvailabilityWindows.CountAsync(window => window.ListingId == listing.ListingId));
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync(window => window.ListingId == other.ListingId));
    }

    /// <summary>
    /// Verifies invalid date ranges leave previously saved draft windows unchanged.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task UpdateAsync_RejectsNonPositiveAvailabilityRanges(int days)
    {
        var listing = await CreateDraftAsync();
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"), ValidDetails())).IsSuccess);
        var start = new DateOnly(2026, 11, 15);

        var result = await service.UpdateAsync(listing.ListingId, Principal("owner"),
            new ListingUpdate { AvailabilityWindows = new[] { new ListingAvailabilityPeriod(start, start.AddDays(days)) } });

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync());
    }

    /// <summary>
    /// Verifies that publication rejects each missing required component and preserves the saved draft.
    /// </summary>
    [Theory]
    [InlineData("Title")]
    [InlineData("Description")]
    [InlineData("Category")]
    [InlineData("Condition")]
    [InlineData("DailyPriceCents")]
    [InlineData("PickupArea")]
    [InlineData("Images")]
    [InlineData("AvailabilityWindows")]
    public async Task PublishAsync_RequiresEveryPublicationComponent(string field)
    {
        var listing = await CreatePublishableListingAsync();
        var details = field switch
        {
            "Title" => ValidDetails() with { Title = null },
            "Description" => ValidDetails() with { Description = "   " },
            "Category" => ValidDetails() with { Category = null },
            "Condition" => ValidDetails() with { Condition = null },
            "DailyPriceCents" => ValidDetails() with { DailyPriceCents = 0 },
            "PickupArea" => ValidDetails() with { PickupArea = null },
            "AvailabilityWindows" => ValidDetails() with { AvailabilityWindows = Array.Empty<ListingAvailabilityPeriod>() },
            _ => ValidDetails()
        };
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"), details)).IsSuccess);
        if (field == "Images")
        {
            context.ListingImages.RemoveRange(await context.ListingImages.ToListAsync());
            await context.SaveChangesAsync();
        }
        var before = (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc;
        clock.Advance(TimeSpan.FromHours(1));

        var result = await service.PublishAsync(listing.ListingId, Principal("owner"));

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Contains(result.Errors, error => error.Field == field);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(ListingStatus.Draft, stored.Status);
        Assert.Null(stored.PublishedAtUtc);
        Assert.Equal(before, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies that validation aggregates field errors without mutating draft state or timestamps.
    /// </summary>
    [Fact]
    public async Task ValidateForPublicationAsync_ReturnsAllMissingFieldsWithoutSaving()
    {
        var listing = await CreateDraftAsync();
        clock.Advance(TimeSpan.FromHours(1));

        var result = await service.ValidateForPublicationAsync(listing.ListingId, Principal("owner"));

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        foreach (var field in new[] { "Title", "Description", "Category", "Condition", "DailyPriceCents", "PickupArea", "Images", "AvailabilityWindows" })
        {
            Assert.Contains(result.Errors, error => error.Field == field);
        }
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(listing.UpdatedAtUtc, stored.UpdatedAtUtc);
        Assert.Equal(ListingStatus.Draft, stored.Status);
    }

    /// <summary>
    /// Verifies that image metadata must already be persisted for the listing being published.
    /// </summary>
    [Fact]
    public async Task PublishAsync_DoesNotCountUnsavedOrAnotherListingsImages()
    {
        await CreatePublishableListingAsync("other");
        var listing = await CreateDraftAsync();
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"), ValidDetails())).IsSuccess);
        context.ListingImages.Add(ImageFor(listing.ListingId));

        var result = await service.PublishAsync(listing.ListingId, Principal("owner"));

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Contains(result.Errors, error => error.Field == nameof(Listing.Images));
        Assert.False(await context.ListingImages.AnyAsync(image => image.ListingId == listing.ListingId));
    }

    /// <summary>
    /// Verifies that placeholder or non-image metadata does not satisfy the stored-image requirement.
    /// </summary>
    [Theory]
    [InlineData("EmptyBlob")]
    [InlineData("EmptyContainer")]
    [InlineData("ZeroSize")]
    [InlineData("NotImage")]
    public async Task PublishAsync_RejectsInvalidStoredImageMetadata(string invalid)
    {
        var listing = await CreatePublishableListingAsync();
        var image = await context.ListingImages.SingleAsync();
        if (invalid == "EmptyBlob") image.BlobName = string.Empty;
        if (invalid == "EmptyContainer") image.ContainerName = string.Empty;
        if (invalid == "ZeroSize") image.SizeBytes = 0;
        if (invalid == "NotImage") image.ContentType = "application/pdf";
        await context.SaveChangesAsync();

        var result = await service.PublishAsync(listing.ListingId, Principal("owner"));

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Contains(result.Errors, error => error.Field == nameof(Listing.Images));
    }

    /// <summary>
    /// Verifies publication timestamps and idempotent repeat publication.
    /// </summary>
    [Fact]
    public async Task PublishAsync_PublishesCompletedListingAndPreservesFirstPublicationTime()
    {
        var listing = await CreatePublishableListingAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var publishedAt = clock.GetUtcNow().UtcDateTime;

        var result = await service.PublishAsync(listing.ListingId, Principal("owner"));

        Assert.True(result.IsSuccess);
        Assert.Equal(ListingStatus.Published, result.Value!.Status);
        Assert.Equal(listing.CreatedAtUtc, result.Value.CreatedAtUtc);
        Assert.Equal(publishedAt, result.Value.PublishedAtUtc);
        Assert.Equal(publishedAt, result.Value.UpdatedAtUtc);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True((await service.PublishAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(publishedAt, stored.PublishedAtUtc);
        Assert.Equal(publishedAt, stored.UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies that edits cannot make a published listing incomplete or remove its required windows.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_KeepsPublishedListingsComplete(bool removeTitle)
    {
        var listing = await CreatePublishableListingAsync();
        Assert.True((await service.PublishAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        var invalid = removeTitle
            ? ValidDetails() with { Title = null }
            : ValidDetails() with { AvailabilityWindows = Array.Empty<ListingAvailabilityPeriod>() };

        var result = await service.UpdateAsync(listing.ListingId, Principal("owner"), invalid);

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(ListingStatus.Published, stored.Status);
        Assert.Equal("Cordless drill", stored.Title);
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync());
    }

    /// <summary>
    /// Verifies changing the listing price cannot rewrite agreed historical rental pricing.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_PreservesHistoricalRentalPrices()
    {
        var listing = await CreatePublishableListingAsync();
        await AddHistoryAsync(listing.ListingId);
        Assert.True((await service.PublishAsync(listing.ListingId, Principal("owner"))).IsSuccess);

        var result = await service.UpdateAsync(listing.ListingId, Principal("owner"),
            ValidDetails() with { DailyPriceCents = 2400, AvailabilityWindows = null });

        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        Assert.Equal(2400L, (await context.Listings.SingleAsync()).DailyPriceCents);
        var rental = await context.RentalRequests.SingleAsync();
        Assert.Equal(1200L, rental.DailyPriceAtRequestCents);
        Assert.Equal(2400L, rental.TotalPriceCents);
        Assert.Equal("renter", rental.RenterId);
    }

    /// <summary>
    /// Verifies archival retains the listing and every historical relationship.
    /// </summary>
    [Fact]
    public async Task ArchiveAsync_PreservesRentalMessagingReviewAndImageHistory()
    {
        var listing = await CreatePublishableListingAsync();
        await AddHistoryAsync(listing.ListingId);
        Assert.True((await service.PublishAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        var publishedAt = (await context.Listings.SingleAsync()).PublishedAtUtc;
        clock.Advance(TimeSpan.FromHours(1));

        var result = await service.ArchiveAsync(listing.ListingId, Principal("owner"));

        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        var stored = await context.Listings.SingleAsync();
        Assert.Equal(ListingStatus.Archived, stored.Status);
        Assert.Equal(listing.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(publishedAt, stored.PublishedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, stored.UpdatedAtUtc);
        Assert.Single(await context.RentalRequests.ToListAsync());
        Assert.Single(await context.Conversations.ToListAsync());
        Assert.Single(await context.Messages.ToListAsync());
        Assert.Single(await context.Reviews.ToListAsync());
        Assert.Single(await context.UserActivities.ToListAsync());
        Assert.Single(await context.ListingImages.ToListAsync());
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync());
        Assert.Single(await context.AvailabilityBlocks.ToListAsync());
        Assert.Equal(RentalStatus.Completed, (await context.RentalRequests.SingleAsync()).Status);
    }

    /// <summary>
    /// Verifies archival is idempotent and owners can edit and republish the same complete listing.
    /// </summary>
    [Fact]
    public async Task ArchiveAsync_IsIdempotentAndArchivedListingsCanBeEditedAndRepublished()
    {
        var listing = await CreatePublishableListingAsync();
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True((await service.ArchiveAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        var archivedAt = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromHours(1));

        Assert.True((await service.ArchiveAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        context.ChangeTracker.Clear();
        Assert.Equal(archivedAt, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
        Assert.True((await service.UpdateAsync(listing.ListingId, Principal("owner"), ValidDetails())).IsSuccess);
        Assert.True((await service.ValidateForPublicationAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        Assert.True((await service.PublishAsync(listing.ListingId, Principal("owner"))).IsSuccess);
        context.ChangeTracker.Clear();
        Assert.Equal(ListingStatus.Published, (await context.Listings.SingleAsync()).Status);
        Assert.Equal(listing.ListingId, (await context.Listings.SingleAsync()).ListingId);
    }

    /// <summary>
    /// Verifies all owner states are returned privately and detached from persistence tracking.
    /// </summary>
    [Fact]
    public async Task GetOwnerListingsAsync_ReturnsOnlyOwnersListingsAcrossAllStates()
    {
        var draft = await CreateDraftAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var published = await CreatePublishableListingAsync();
        Assert.True((await service.PublishAsync(published.ListingId, Principal("owner"))).IsSuccess);
        var archived = await CreateDraftAsync();
        Assert.True((await service.ArchiveAsync(archived.ListingId, Principal("owner"))).IsSuccess);
        await CreatePublishableListingAsync("other");
        context.ChangeTracker.Clear();

        var result = await service.GetOwnerListingsAsync(Principal("owner"));

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value!.Count);
        Assert.All(result.Value, listing => Assert.Equal("owner", listing.OwnerId));
        Assert.Equal(new[] { archived.ListingId, published.ListingId, draft.ListingId }, result.Value.Select(listing => listing.ListingId));
        Assert.Single(result.Value.Single(listing => listing.ListingId == published.ListingId).Images);
        result.Value.Single(listing => listing.ListingId == draft.ListingId).Title = "Detached edit";
        await context.SaveChangesAsync();
        Assert.Null((await context.Listings.SingleAsync(listing => listing.ListingId == draft.ListingId)).Title);
    }

    /// <summary>
    /// Verifies that an owner with no listings receives a successful empty result.
    /// </summary>
    [Fact]
    public async Task GetOwnerListingsAsync_ReturnsEmptyCollectionForOwnerWithoutListings()
    {
        var result = await service.GetOwnerListingsAsync(Principal("owner"));

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!);
    }

    /// <summary>
    /// Calls one listing-specific operation for shared authorization tests.
    /// </summary>
    private Task<ListingServiceResult<Listing>> InvokeAsync(string operation, int listingId, ClaimsPrincipal principal) =>
        operation switch
        {
            "Update" => service.UpdateAsync(listingId, principal, ValidDetails()),
            "Validate" => service.ValidateForPublicationAsync(listingId, principal),
            "Publish" => service.PublishAsync(listingId, principal),
            _ => service.ArchiveAsync(listingId, principal)
        };

    /// <summary>
    /// Creates and detaches a persisted draft through the service.
    /// </summary>
    private async Task<Listing> CreateDraftAsync(string ownerId = "owner")
    {
        var result = await service.CreateDraftAsync(Principal(ownerId));
        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Saves complete listing details and image metadata in the isolated database.
    /// </summary>
    private async Task<Listing> CreatePublishableListingAsync(string ownerId = "owner")
    {
        var listing = await CreateDraftAsync(ownerId);
        var updated = await service.UpdateAsync(listing.ListingId, Principal(ownerId), ValidDetails());
        Assert.True(updated.IsSuccess);
        context.ListingImages.Add(ImageFor(listing.ListingId));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return updated.Value!;
    }

    /// <summary>
    /// Adds historical records solely to the private test database.
    /// </summary>
    private async Task AddHistoryAsync(int listingId)
    {
        var request = new RentalRequest
        {
            ListingId = listingId, RenterId = "renter", StartDate = new DateOnly(2026, 11, 15),
            EndDate = new DateOnly(2026, 11, 17), DailyPriceAtRequestCents = 1200, TotalPriceCents = 2400,
            Status = RentalStatus.Completed, CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            CompletedAtUtc = clock.GetUtcNow().UtcDateTime
        };
        var conversation = new Conversation { ListingId = listingId, RenterId = "renter", CreatedAtUtc = clock.GetUtcNow().UtcDateTime };
        context.AddRange(request, conversation,
            new Message { Conversation = conversation, SenderId = "owner", Content = "Pickup arranged", SentAtUtc = clock.GetUtcNow().UtcDateTime },
            new Review { RentalRequest = request, Rating = 5, CreatedAtUtc = clock.GetUtcNow().UtcDateTime },
            new UserActivity { UserId = "renter", ListingId = listingId, Category = ListingCategory.Tools, ActivityType = UserActivityType.View, CreatedAtUtc = clock.GetUtcNow().UtcDateTime },
            new AvailabilityBlock { ListingId = listingId, StartDate = new DateOnly(2026, 11, 25), EndDate = new DateOnly(2026, 11, 26) });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Supplies complete editable details with adjacent half-open availability windows.
    /// </summary>
    private static ListingUpdate ValidDetails() => new()
    {
        Title = "Cordless drill", Description = "Drill with batteries and charger.",
        Category = ListingCategory.Tools, Condition = ItemCondition.Good, DailyPriceCents = 1200,
        PickupArea = "Mount Pleasant, Vancouver", Latitude = 49.26, Longitude = -123.10,
        AvailabilityWindows = new[]
        {
            new ListingAvailabilityPeriod(new DateOnly(2026, 11, 15), new DateOnly(2026, 11, 20)),
            new ListingAvailabilityPeriod(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 30))
        }
    };

    /// <summary>
    /// Supplies stored-image metadata without contacting Azure Blob Storage.
    /// </summary>
    private ListingImage ImageFor(int listingId) => new()
    {
        ListingId = listingId, ContainerName = "listing-images", BlobName = $"{listingId}/drill.png",
        ContentType = "image/png", SizeBytes = 128, IsPrimary = true, CreatedAtUtc = clock.GetUtcNow().UtcDateTime
    };

    /// <summary>
    /// Supplies a trusted authenticated test principal with an Identity user ID.
    /// </summary>
    private static ClaimsPrincipal Principal(string userId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }, "TestIdentity"));

    /// <summary>
    /// Provides deterministic UTC timestamps without an additional mocking dependency.
    /// </summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset current = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

        /// <summary>
        /// Retrieves the controlled UTC timestamp.
        /// </summary>
        public override DateTimeOffset GetUtcNow() => current;

        /// <summary>
        /// Advances the test clock between lifecycle operations.
        /// </summary>
        public void Advance(TimeSpan elapsed) => current += elapsed;
    }
}
