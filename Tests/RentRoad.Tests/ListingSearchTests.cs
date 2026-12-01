using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises public search, pagination, privacy, and detail retrieval in private relational databases.
/// </summary>
public sealed class ListingSearchTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly QueryRecorder recorder = new();
    private readonly DateTime referenceTime = new(2026, 11, 8, 12, 0, 0, DateTimeKind.Utc);
    private ListingTestDbContext context = null!;
    private ListingService service = null!;

    /// <summary>
    /// Creates a private schema and an owner with sensitive fields that must never enter public results.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .AddInterceptors(recorder).Options;
        context = new ListingTestDbContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Users.Add(new ApplicationUser
        {
            Id = "private-owner-id", DisplayName = "Public Owner", Email = "private-email@example.test",
            UserName = "private-login", PhoneNumber = "private-phone", PasswordHash = "private-password-hash",
            SecurityStamp = "private-security-stamp", ConcurrencyStamp = "private-concurrency-stamp"
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        recorder.Commands.Clear();
        service = new ListingService(context, TimeProvider.System);
    }

    /// <summary>
    /// Disposes the private context and in-memory connection.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
    }

    /// <summary>
    /// Verifies that browsing is a bounded public search, even when no filters are supplied.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_DefaultsToTwentyItemsAndReportsTotal()
    {
        for (var index = 0; index < 25; index++)
        {
            await AddListingAsync($"Listing {index}");
        }

        var result = await service.SearchPublishedAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(25, result.Value!.TotalCount);
        Assert.Equal(20, result.Value.Items.Count);
        Assert.Equal(1, result.Value.PageNumber);
        Assert.Equal(20, result.Value.PageSize);
        Assert.Equal(2, result.Value.TotalPages);
    }

    /// <summary>
    /// Verifies keyword matches span title and description and combine with every scalar filter.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_CombinesKeywordsCategoryPriceConditionAndPickupArea()
    {
        var expected = await AddListingAsync("Cordless drill", "Battery tools with charger", 1200);
        await AddListingAsync("Drill press", "Workshop charger", 2000, condition: ItemCondition.Fair);
        await AddListingAsync("Camera kit", "Drill documentary movies", 4500, category: ListingCategory.Cameras);
        await AddListingAsync("Camping stove", "Portable burner", 800, category: ListingCategory.CampingGear);

        var result = await service.SearchPublishedAsync(new ListingSearchParameters
        {
            SearchText = "  drill\tcharger  ", Category = ListingCategory.Tools,
            MinimumDailyPriceCents = 1200, MaximumDailyPriceCents = 2000, Condition = ItemCondition.Good,
            PickupArea = "  Mount Pleasant  "
        });

        Assert.True(result.IsSuccess);
        Assert.Equal(expected.ListingId, Assert.Single(result.Value!.Items).ListingId);
        Assert.Equal(1, result.Value.TotalCount);
    }

    /// <summary>
    /// Verifies description-only matches are returned alongside title matches.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_SearchesRelevantDescriptionKeywords()
    {
        var title = await AddListingAsync("Battery kit", "Tools");
        var description = await AddListingAsync("Camera", "Spare Battery included");
        await AddListingAsync("Camping stove", "Portable burner");

        var result = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = "Battery" });

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { description.ListingId, title.ListingId }, result.Value!.Items.Select(item => item.ListingId));
    }

    /// <summary>
    /// Verifies nullable legacy text is handled within SQL predicates without losing matching listings.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_HandlesNullableTextFields()
    {
        var titleOnly = await AddListingAsync("Camera", null);
        var descriptionOnly = await AddListingAsync(null, "Camera with lens");
        await AddListingAsync(null, null);

        var result = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = "Camera" });

        Assert.Equal(2, result.Value!.TotalCount);
        Assert.Contains(result.Value.Items, item => item.ListingId == titleOnly.ListingId);
        Assert.Contains(result.Value.Items, item => item.ListingId == descriptionOnly.ListingId);
    }

    /// <summary>
    /// Verifies wildcard characters in user text are literal substring searches.
    /// </summary>
    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("[")]
    public async Task SearchPublishedAsync_TreatsWildcardCharactersLiterally(string text)
    {
        var expected = await AddListingAsync("100%_[kit]");
        await AddListingAsync("Ordinary kit");

        var result = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = text });

        Assert.Equal(expected.ListingId, Assert.Single(result.Value!.Items).ListingId);
    }

    /// <summary>
    /// Verifies price bounds are inclusive and retain 64-bit integer-cent precision.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_UsesInclusiveLongPriceBounds()
    {
        await AddListingAsync("Small price", price: 1200);
        var expensive = await AddListingAsync("Large price", price: 5_000_000_000L);
        await AddListingAsync("Larger price", price: 5_000_000_001L);

        var result = await service.SearchPublishedAsync(new ListingSearchParameters
        {
            MinimumDailyPriceCents = 5_000_000_000L, MaximumDailyPriceCents = 5_000_000_000L
        });

        Assert.Equal(expensive.ListingId, Assert.Single(result.Value!.Items).ListingId);
        Assert.Equal(5_000_000_000L, result.Value.Items[0].DailyPriceCents);
    }

    /// <summary>
    /// Verifies inclusive ordinary endpoints and partial pickup-area matching without requiring other filters.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_AppliesPriceAndLocationFiltersIndependently()
    {
        var low = await AddListingAsync("Low", price: 1000, pickupArea: "Kitsilano, Vancouver");
        var high = await AddListingAsync("High", price: 2000, pickupArea: "Downtown, Vancouver");
        await AddListingAsync("Outside", price: 2001, pickupArea: "Burnaby");

        var prices = await service.SearchPublishedAsync(new ListingSearchParameters { MinimumDailyPriceCents = 1000, MaximumDailyPriceCents = 2000 });
        var location = await service.SearchPublishedAsync(new ListingSearchParameters { PickupArea = "Kitsilano" });

        Assert.Equal(2, prices.Value!.TotalCount);
        Assert.Contains(prices.Value.Items, item => item.ListingId == low.ListingId);
        Assert.Contains(prices.Value.Items, item => item.ListingId == high.ListingId);
        Assert.Equal(low.ListingId, Assert.Single(location.Value!.Items).ListingId);
    }

    /// <summary>
    /// Verifies both price orders have stable ascending listing-ID tie breakers.
    /// </summary>
    [Theory]
    [InlineData(ListingSortOrder.PriceLowToHigh)]
    [InlineData(ListingSortOrder.PriceHighToLow)]
    public async Task SearchPublishedAsync_SortsPricesDeterministically(ListingSortOrder order)
    {
        var first = await AddListingAsync("First", price: 1000);
        var cheapest = await AddListingAsync("Cheapest", price: 500);
        var tied = await AddListingAsync("Tied", price: 1000);

        var result = await service.SearchPublishedAsync(new ListingSearchParameters { SortOrder = order });

        var expected = order == ListingSortOrder.PriceLowToHigh
            ? new[] { cheapest.ListingId, first.ListingId, tied.ListingId }
            : new[] { first.ListingId, tied.ListingId, cheapest.ListingId };
        Assert.Equal(expected, result.Value!.Items.Select(item => item.ListingId));
    }

    /// <summary>
    /// Verifies newest means publication time, with a creation-time fallback and stable ties.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_SortsNewestByPublicationRatherThanLastEdit()
    {
        var older = await AddListingAsync("Older", publishedAt: referenceTime.AddDays(-1));
        var newer = await AddListingAsync("Newer", publishedAt: referenceTime);
        var tied = await AddListingAsync("Newer tie", publishedAt: referenceTime);
        var legacy = await AddListingAsync("Legacy");
        context.Listings.Attach(older);
        older.UpdatedAtUtc = referenceTime.AddDays(100);
        context.Listings.Attach(legacy);
        legacy.PublishedAtUtc = null;
        legacy.CreatedAtUtc = referenceTime.AddDays(1);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var result = await service.SearchPublishedAsync();

        Assert.Equal(new[] { legacy.ListingId, tied.ListingId, newer.ListingId, older.ListingId },
            result.Value!.Items.Select(item => item.ListingId));
    }

    /// <summary>
    /// Verifies filters and totals are evaluated before bounded page selection.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_ReturnsRequestedPageAndEmptyOutOfRangePage()
    {
        var listings = new List<Listing>();
        for (var index = 1; index <= 5; index++)
        {
            listings.Add(await AddListingAsync($"Tool {index}", price: index * 100));
        }
        await AddListingAsync("Not a tool", category: ListingCategory.Cameras);
        var parameters = new ListingSearchParameters
        {
            Category = ListingCategory.Tools, PageNumber = 2, PageSize = 2, SortOrder = ListingSortOrder.PriceLowToHigh
        };

        var result = await service.SearchPublishedAsync(parameters);
        var beyond = await service.SearchPublishedAsync(parameters with { PageNumber = 4 });

        Assert.Equal(new[] { listings[2].ListingId, listings[3].ListingId }, result.Value!.Items.Select(item => item.ListingId));
        Assert.Equal(5, result.Value.TotalCount);
        Assert.Equal(3, result.Value.TotalPages);
        Assert.Equal(2, result.Value.PageNumber);
        Assert.True(beyond.IsSuccess);
        Assert.Empty(beyond.Value!.Items);
        Assert.Equal(5, beyond.Value.TotalCount);
    }

    /// <summary>
    /// Verifies pages do not duplicate rows when price or publication keys are tied.
    /// </summary>
    [Theory]
    [InlineData(ListingSortOrder.NewestFirst)]
    [InlineData(ListingSortOrder.PriceLowToHigh)]
    [InlineData(ListingSortOrder.PriceHighToLow)]
    public async Task SearchPublishedAsync_PaginatesTiedSortKeysWithoutDuplicates(ListingSortOrder order)
    {
        for (var index = 0; index < 4; index++)
        {
            await AddListingAsync($"Tied {index}");
        }
        var parameters = new ListingSearchParameters { SortOrder = order, PageSize = 2 };

        var first = await service.SearchPublishedAsync(parameters);
        var second = await service.SearchPublishedAsync(parameters with { PageNumber = 2 });

        Assert.Equal(4, first.Value!.Items.Concat(second.Value!.Items).Select(item => item.ListingId).Distinct().Count());
    }

    /// <summary>
    /// Verifies all nonpublic listing statuses are excluded from results and matching counts.
    /// </summary>
    [Fact]
    public async Task PublicReads_ExcludeDraftArchivedAndUnavailableListings()
    {
        var published = await AddListingAsync("Drill published");
        foreach (var status in new[] { ListingStatus.Draft, ListingStatus.Archived, ListingStatus.Unavailable })
        {
            var hidden = await AddListingAsync("Drill hidden", status: status);
            var details = await service.GetPublishedDetailsAsync(hidden.ListingId);
            Assert.Equal(ListingServiceStatus.NotFound, details.Status);
            Assert.Null(details.Value);
        }

        var results = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = "Drill" });

        Assert.Equal(1, results.Value!.TotalCount);
        Assert.Equal(published.ListingId, Assert.Single(results.Value.Items).ListingId);
    }

    /// <summary>
    /// Verifies zero matches and an empty database are successful empty pages.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_ReturnsSuccessfulEmptyPages()
    {
        var empty = await service.SearchPublishedAsync();
        await AddListingAsync("Camera");
        var unmatched = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = "Nonexistent" });

        foreach (var result in new[] { empty, unmatched })
        {
            Assert.True(result.IsSuccess);
            Assert.Empty(result.Value!.Items);
            Assert.Equal(0, result.Value.TotalCount);
            Assert.Equal(0, result.Value.TotalPages);
        }
    }

    /// <summary>
    /// Verifies whitespace-only filters browse normally and repeated words do not change keyword semantics.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_NormalizesBlankAndRepeatedTerms()
    {
        var listing = await AddListingAsync("Camera");

        var blank = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = " \t ", PickupArea = "   " });
        var repeated = await service.SearchPublishedAsync(new ListingSearchParameters { SearchText = "Camera Camera" });

        Assert.Equal(listing.ListingId, Assert.Single(blank.Value!.Items).ListingId);
        Assert.Equal(listing.ListingId, Assert.Single(repeated.Value!.Items).ListingId);
    }

    /// <summary>
    /// Verifies cover selection prioritizes the primary image and otherwise uses display order.
    /// </summary>
    [Fact]
    public async Task SearchPublishedAsync_SelectsPrimaryOrFirstDisplayedCoverWithoutDroppingImagelessListings()
    {
        var primary = await AddListingAsync("Primary cover");
        var fallback = await AddListingAsync("Fallback cover");
        var noImages = await AddListingAsync("No images");
        context.ListingImages.AddRange(Image(primary.ListingId, "first", 0), Image(primary.ListingId, "primary", 5, true),
            Image(fallback.ListingId, "later", 3), Image(fallback.ListingId, "fallback", 1));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var result = await service.SearchPublishedAsync();

        Assert.Equal("primary", result.Value!.Items.Single(item => item.ListingId == primary.ListingId).CoverImage!.BlobName);
        Assert.Equal("fallback", result.Value.Items.Single(item => item.ListingId == fallback.ListingId).CoverImage!.BlobName);
        Assert.Null(result.Value.Items.Single(item => item.ListingId == noImages.ListingId).CoverImage);
    }

    /// <summary>Loads ordered gallery references only for the requested result page in a bounded SQL query.</summary>
    [Fact]
    public async Task BrowseGallery_UsesPrimaryThenOrderWithoutExtraPerListingQueries()
    {
        var first = await AddListingAsync("First");
        var second = await AddListingAsync("Second");
        context.ListingImages.AddRange(Image(first.ListingId, "first-only", 0, true),
            Image(second.ListingId, "second-later", 5), Image(second.ListingId, "second-primary", 9, true), Image(second.ListingId, "second-first", 0));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        recorder.Commands.Clear();
        var page = (await service.SearchPublishedAsync(new ListingSearchParameters { PageSize = 1 })).Value!;
        var summary = Assert.Single(page.Items);
        Assert.Equal(second.ListingId, summary.ListingId);
        Assert.Equal(new[] { 9, 0, 5 }, summary.Images.Select(image => image.DisplayOrder));
        Assert.True(summary.Images[0].IsPrimary);
        Assert.Equal(summary.CoverImage!.ListingImageId, summary.Images[0].ListingImageId);
        Assert.InRange(recorder.Commands.Count, 2, 3);
        Assert.Empty(context.ChangeTracker.Entries());
        var json = JsonSerializer.Serialize(summary.Images);
        Assert.DoesNotContain("BlobName", json);
        Assert.DoesNotContain("ContainerName", json);
        Assert.DoesNotContain("OriginalFileName", json);
        Assert.DoesNotContain("first-only", json);
    }

    /// <summary>Compiles the expanded summary projection with SQL Server without opening a connection.</summary>
    [Fact]
    public void BrowseGallery_TranslatesForSqlServer()
    {
        using var database = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=localhost;Database=TranslationOnly;Integrated Security=true;TrustServerCertificate=true").Options);
        var method = typeof(ListingService).GetMethod("ProjectSummaries", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var query = (IQueryable<ListingSummary>)method.Invoke(null, new object[] { database.Listings.AsNoTracking()
            .Where(listing => listing.Status == ListingStatus.Published).OrderBy(listing => listing.ListingId).Skip(2).Take(3) })!;
        var sql = query.ToQueryString();
        Assert.Contains("OFFSET", sql);
        Assert.Contains("FETCH NEXT", sql);
        Assert.Contains("ListingImages", sql);
        Assert.DoesNotContain("PasswordHash", sql);
    }

    /// <summary>
    /// Verifies public detail fields and deterministic ordering of images, windows, and blocks.
    /// </summary>
    [Fact]
    public async Task GetPublishedDetailsAsync_ReturnsCompletePublicDataAndOrderedRelationships()
    {
        var listing = await AddListingAsync("Camera", "Full description", 2500, ListingCategory.Cameras, ItemCondition.LikeNew);
        var later = Image(listing.ListingId, "primary", 5, true);
        var first = Image(listing.ListingId, "first", 0);
        var tied = Image(listing.ListingId, "tied", 0);
        context.AddRange(later, first, tied,
            new AvailabilityWindow { ListingId = listing.ListingId, StartDate = new DateOnly(2026, 12, 10), EndDate = new DateOnly(2026, 12, 20) },
            new AvailabilityWindow { ListingId = listing.ListingId, StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2026, 12, 10) },
            new AvailabilityBlock { ListingId = listing.ListingId, StartDate = new DateOnly(2026, 12, 15), EndDate = new DateOnly(2026, 12, 16), Reason = "private-owner-note" },
            new AvailabilityBlock { ListingId = listing.ListingId, StartDate = new DateOnly(2026, 12, 5), EndDate = new DateOnly(2026, 12, 6) });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        recorder.Commands.Clear();

        var result = await service.GetPublishedDetailsAsync(listing.ListingId);

        Assert.True(result.IsSuccess);
        var details = result.Value!;
        Assert.Equal("Camera", details.Title);
        Assert.Equal("Full description", details.Description);
        Assert.Equal(2500L, details.DailyPriceCents);
        Assert.Equal(ListingCategory.Cameras, details.Category);
        Assert.Equal(ItemCondition.LikeNew, details.Condition);
        Assert.Equal("Public Owner", details.OwnerDisplayName);
        Assert.Equal(new[] { first.ListingImageId, tied.ListingImageId, later.ListingImageId }, details.Images.Select(image => image.ListingImageId));
        Assert.Equal(new[] { 0, 0, 5 }, details.Images.Select(image => image.DisplayOrder));
        Assert.Equal(new DateOnly(2026, 12, 1), details.AvailabilityWindows[0].StartDate);
        Assert.Equal(new DateOnly(2026, 12, 5), details.AvailabilityBlocks[0].StartDate);
        Assert.Equal(2, details.AvailabilityWindows.Count);
        Assert.Equal(2, details.AvailabilityBlocks.Count);
        Assert.Equal(DateTimeKind.Utc, details.CreatedAtUtc.Kind);
        Assert.Empty(context.ChangeTracker.Entries());
        AssertNoPrivateFields(details);
        foreach (var command in recorder.Commands)
        {
            Assert.DoesNotContain("PasswordHash", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SecurityStamp", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PhoneNumber", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Email", command, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Verifies missing listings return NotFound and invalid IDs return validation errors.
    /// </summary>
    [Theory]
    [InlineData(0, ListingServiceStatus.ValidationFailed)]
    [InlineData(-1, ListingServiceStatus.ValidationFailed)]
    [InlineData(999, ListingServiceStatus.NotFound)]
    public async Task GetPublishedDetailsAsync_HandlesInvalidAndMissingIds(int listingId, ListingServiceStatus expected)
    {
        var result = await service.GetPublishedDetailsAsync(listingId);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Value);
        Assert.Contains(result.Errors, error => error.Field == nameof(Listing.ListingId));
    }

    /// <summary>
    /// Verifies invalid filters are rejected before executing a database query.
    /// </summary>
    [Theory]
    [InlineData("Category")]
    [InlineData("Condition")]
    [InlineData("SortOrder")]
    [InlineData("MinimumDailyPriceCents")]
    [InlineData("MaximumDailyPriceCents")]
    [InlineData("PriceRange")]
    [InlineData("PageNumber")]
    [InlineData("PageSizeZero")]
    [InlineData("PageSizeLarge")]
    [InlineData("PageOverflow")]
    [InlineData("SearchText")]
    [InlineData("SearchTerms")]
    [InlineData("PickupArea")]
    public async Task SearchPublishedAsync_RejectsInvalidFiltersBeforeQuerying(string invalid)
    {
        var parameters = invalid switch
        {
            "Category" => new ListingSearchParameters { Category = (ListingCategory)999 },
            "Condition" => new ListingSearchParameters { Condition = (ItemCondition)(-1) },
            "SortOrder" => new ListingSearchParameters { SortOrder = (ListingSortOrder)999 },
            "MinimumDailyPriceCents" => new ListingSearchParameters { MinimumDailyPriceCents = -1 },
            "MaximumDailyPriceCents" => new ListingSearchParameters { MaximumDailyPriceCents = -1 },
            "PriceRange" => new ListingSearchParameters { MinimumDailyPriceCents = 2000, MaximumDailyPriceCents = 1000 },
            "PageNumber" => new ListingSearchParameters { PageNumber = 0 },
            "PageSizeZero" => new ListingSearchParameters { PageSize = 0 },
            "PageSizeLarge" => new ListingSearchParameters { PageSize = 101 },
            "PageOverflow" => new ListingSearchParameters { PageNumber = int.MaxValue, PageSize = 100 },
            "SearchText" => new ListingSearchParameters { SearchText = new string('a', 201) },
            "SearchTerms" => new ListingSearchParameters { SearchText = "a b c d e f g h i j k" },
            _ => new ListingSearchParameters { PickupArea = new string('a', 151) }
        };
        recorder.Commands.Clear();

        var result = await service.SearchPublishedAsync(parameters);

        Assert.Equal(ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Null(result.Value);
        Assert.NotEmpty(result.Errors);
        Assert.Empty(recorder.Commands);
    }

    /// <summary>Limits temporary Home selection in SQL and resolves identical publication times by descending ID.</summary>
    [Fact]
    public async Task PopularRow_IsBoundedDeterministicAndReadOnly()
    {
        var ids = new List<int>();
        for (var index = 0; index < 14; index++) ids.Add((await AddListingAsync($"Public {index}")).ListingId);
        foreach (var status in new[] { ListingStatus.Draft, ListingStatus.Archived, ListingStatus.Unavailable })
            await AddListingAsync($"Hidden {status}", status: status);
        recorder.Commands.Clear();
        var row = await service.GetPopularListingsAsync();
        Assert.Equal(ids.OrderDescending().Take(10), row.Select(item => item.ListingId));
        Assert.Single(recorder.Commands);
        Assert.Contains("LIMIT", recorder.Commands[0]);
        Assert.DoesNotContain("COUNT(", recorder.Commands[0]);
        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal(row.Select(item => item.ListingId), (await service.GetPopularListingsAsync()).Select(item => item.ListingId));
    }

    /// <summary>Uses publication time with creation time as a legacy fallback, rather than insertion order.</summary>
    [Fact]
    public async Task PopularRow_OrdersByPublicationOrCreationTime()
    {
        var newest = await AddListingAsync("Newest", publishedAt: referenceTime.AddDays(2));
        var older = await AddListingAsync("Older", publishedAt: referenceTime.AddDays(-1));
        var legacy = await AddListingAsync("Legacy");
        await context.Listings.Where(item => item.ListingId == legacy.ListingId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.PublishedAtUtc, (DateTime?)null));
        var row = await service.GetPopularListingsAsync();
        Assert.Equal(new[] { newest.ListingId, older.ListingId, legacy.ListingId }, row.Select(item => item.ListingId));
    }

    /// <summary>Filters category, visibility and current ID before limiting similar cards in one query.</summary>
    [Fact]
    public async Task SimilarRow_FiltersBeforeTakeAndPreservesGalleryProjection()
    {
        var source = await AddListingAsync("Source");
        var ids = new List<int>();
        for (var index = 0; index < 13; index++) ids.Add((await AddListingAsync($"Similar {index}")).ListingId);
        await AddListingAsync("Other category", category: ListingCategory.Cameras);
        foreach (var status in new[] { ListingStatus.Draft, ListingStatus.Archived, ListingStatus.Unavailable })
            await AddListingAsync("Private", status: status);
        context.ListingImages.AddRange(Image(ids[^1], "later", 0), Image(ids[^1], "primary", 4, true));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        recorder.Commands.Clear();
        var row = await service.GetSimilarListingsAsync(source.ListingId);
        Assert.Equal(ids.OrderDescending().Take(10), row.Select(item => item.ListingId));
        Assert.All(row, item => Assert.Equal(ListingCategory.Tools, item.Category));
        Assert.DoesNotContain(row, item => item.ListingId == source.ListingId);
        Assert.Equal(new[] { 4, 0 }, row[0].Images.Select(image => image.DisplayOrder));
        Assert.Single(recorder.Commands);
        Assert.Contains("EXISTS", recorder.Commands[0]);
        Assert.Contains("LIMIT", recorder.Commands[0]);
        Assert.Empty(context.ChangeTracker.Entries());
        AssertNoPrivateFields(row);
    }

    /// <summary>Returns no similar cards for private, missing or invalid source IDs.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Archived)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task SimilarRow_DoesNotUsePrivateSource(ListingStatus status)
    {
        var hidden = await AddListingAsync("Hidden source", status: status);
        await AddListingAsync("Public candidate");
        Assert.Empty(await service.GetSimilarListingsAsync(hidden.ListingId));
        Assert.Empty(await service.GetSimilarListingsAsync(-1));
        Assert.Empty(await service.GetSimilarListingsAsync(int.MaxValue));
    }

    /// <summary>Allows an empty marketplace and hides unmatched or uncategorized related rows.</summary>
    [Fact]
    public async Task PublicRows_AllowEmptyResults()
    {
        Assert.Empty(await service.GetPopularListingsAsync());
        var source = await AddListingAsync("Only item");
        Assert.Empty(await service.GetSimilarListingsAsync(source.ListingId));
        await AddListingAsync("Other", category: ListingCategory.Cameras);
        Assert.Empty(await service.GetSimilarListingsAsync(source.ListingId));
        await context.Listings.Where(item => item.ListingId == source.ListingId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Category, (ListingCategory?)null));
        Assert.Empty(await service.GetSimilarListingsAsync(source.ListingId));
    }

    /// <summary>Compiles both bounded card queries against SQL Server without connecting to any server.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public void PublicRows_TranslateForSqlServer(int? sourceId)
    {
        using var database = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=localhost;Database=TranslationOnly;Integrated Security=true;TrustServerCertificate=true").Options);
        var implementation = new ListingService(database, TimeProvider.System);
        var flags = System.Reflection.BindingFlags.NonPublic;
        var bounded = (IQueryable<Listing>)typeof(ListingService).GetMethod("BuildPublicRowQuery", flags | System.Reflection.BindingFlags.Instance)!
            .Invoke(implementation, new object?[] { sourceId })!;
        var projected = (IQueryable<ListingSummary>)typeof(ListingService).GetMethod("ProjectSummaries", flags | System.Reflection.BindingFlags.Static)!
            .Invoke(null, new object[] { bounded })!;
        var sql = projected.ToQueryString();
        Assert.Contains("TOP(@", sql);
        Assert.Contains("ListingImages", sql);
        Assert.Contains("COALESCE", sql);
        if (sourceId.HasValue) Assert.Contains("EXISTS", sql);
        Assert.DoesNotContain("PasswordHash", sql);
    }

    /// <summary>
    /// Creates one controlled listing solely in the isolated database.
    /// </summary>
    private async Task<Listing> AddListingAsync(string? title, string? description = "Item description", long price = 1200,
        ListingCategory category = ListingCategory.Tools, ItemCondition condition = ItemCondition.Good,
        string pickupArea = "Mount Pleasant, Vancouver", ListingStatus status = ListingStatus.Published, DateTime? publishedAt = null)
    {
        var listing = new Listing
        {
            OwnerId = "private-owner-id", Title = title, Description = description, DailyPriceCents = price,
            Category = category, Condition = condition, PickupArea = pickupArea, Status = status,
            CreatedAtUtc = referenceTime.AddDays(-10), UpdatedAtUtc = referenceTime,
            PublishedAtUtc = status == ListingStatus.Published ? publishedAt ?? referenceTime : null
        };
        context.Listings.Add(listing);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return listing;
    }

    /// <summary>
    /// Creates test image metadata without uploading files or generating access credentials.
    /// </summary>
    private ListingImage Image(int listingId, string blobName, int displayOrder, bool primary = false) => new()
    {
        ListingId = listingId, ContainerName = "listing-images", BlobName = blobName, ContentType = "image/png",
        SizeBytes = 128, AltText = $"Photo {blobName}", OriginalFileName = "private-original-filename",
        DisplayOrder = displayOrder, IsPrimary = primary, CreatedAtUtc = referenceTime
    };

    /// <summary>
    /// Verifies serialized public contracts do not include sensitive account, upload, or private-note values.
    /// </summary>
    private static void AssertNoPrivateFields(object value)
    {
        var json = JsonSerializer.Serialize(value);
        foreach (var secret in new[] { "private-owner-id", "private-email", "private-login", "private-phone", "private-password-hash",
            "private-security-stamp", "private-concurrency-stamp", "private-owner-note", "private-original-filename" })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Records executed reads to verify early validation and narrow public projections.
    /// </summary>
    private sealed class QueryRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();

        /// <summary>
        /// Records each asynchronous read without changing its execution.
        /// </summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
