using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RentRoad.Controllers;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies owner MVC and service workflows together using private SQLite databases without Azure dependencies.
/// </summary>
public sealed class OwnerListingIntegrationTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly OwnerMvcTestContext mvc = new();
    private ListingTestDbContext context = null!;
    private ListingService service = null!;

    /// <summary>
    /// Creates an isolated schema and synthetic Identity accounts without loading application configuration.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        context = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" },
            new ApplicationUser { Id = "other", DisplayName = "Other" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = new ListingService(context, TimeProvider.System);
    }

    /// <summary>
    /// Releases the private database and ephemeral MVC services after each test.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
        mvc.Dispose();
    }

    /// <summary>
    /// Verifies incomplete create/edit submissions persist as drafts and never require publication-only fields.
    /// </summary>
    [Fact]
    public async Task DraftForms_CreateAndEditIncompleteListingsWithoutChangingOwnership()
    {
        await Controller().CreateAsync();
        Assert.Empty(await context.Listings.ToListAsync());
        var id = await CreateAsync(new ListingCreateViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "  Tripod  ", DailyPriceCents = 0 });
        var initial = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal("Tripod", initial.Title);
        Assert.Equal(0, initial.DailyPriceCents);
        Assert.Null(initial.Description);
        Assert.Equal("owner", initial.OwnerId);
        Assert.Equal(ListingStatus.Draft, initial.Status);
        context.ChangeTracker.Clear();

        var edited = Assert.IsType<RedirectToActionResult>(await Controller().EditAsync(id,
            new ListingFormViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Description = "Unfinished description" }));

        Assert.Equal("Edit", edited.ActionName);
        var stored = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Null(stored.Title);
        Assert.Null(stored.DailyPriceCents);
        Assert.Equal("Unfinished description", stored.Description);
        Assert.Equal(initial.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(initial.OwnerId, stored.OwnerId);
        Assert.Equal(ListingStatus.Draft, stored.Status);
    }

    /// <summary>
    /// Verifies invalid submitted draft fields do not leave an empty database row or pending tracked entity behind.
    /// </summary>
    [Theory]
    [InlineData("Title")]
    [InlineData("Price")]
    [InlineData("Category")]
    [InlineData("Latitude")]
    public async Task DraftCreation_ValidatesBeforeSavingAnyRecord(string invalid)
    {
        var input = new ListingCreateViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } };
        switch (invalid)
        {
            case "Title": input.Title = new string('a', 151); break;
            case "Price": input.DailyPriceCents = -1; break;
            case "Category": input.Category = (ListingCategory)999; break;
            default: input.Latitude = double.NaN; break;
        }

        var result = Assert.IsType<ViewResult>(await Controller().CreateAsync(input));

        Assert.Equal(400, result.StatusCode);
        Assert.Empty(await context.Listings.ToListAsync());
        Assert.False(context.ChangeTracker.HasChanges());
        await context.SaveChangesAsync();
        Assert.Empty(await context.Listings.ToListAsync());
    }

    /// <summary>
    /// Verifies the atomic overload uses existing date rules when invoked with its optional service-level windows.
    /// </summary>
    [Fact]
    public async Task DraftCreation_ReusesExistingWindowValidationAndAtomicSave()
    {
        var period = new ListingAvailabilityPeriod(new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 1));
        var invalid = await service.CreateDraftAsync(OwnerMvcTestContext.Principal(),
            new ListingUpdate { AvailabilityWindows = new[] { period, period } });
        Assert.Equal(ListingServiceStatus.ValidationFailed, invalid.Status);
        Assert.Empty(await context.Listings.ToListAsync());
        var valid = await service.CreateDraftAsync(OwnerMvcTestContext.Principal(),
            new ListingUpdate { Title = "Tripod", AvailabilityWindows = new[] { period } });
        Assert.True(valid.IsSuccess);
        Assert.Equal(valid.Value!.ListingId, (await context.AvailabilityWindows.AsNoTracking().SingleAsync()).ListingId);
    }

    /// <summary>
    /// Verifies the focused owner read authenticates, checks ownership, permits archived history, and leaves no tracked state.
    /// </summary>
    [Fact]
    public async Task OwnerRead_IsDetachedAndOwnerScoped()
    {
        var id = await CreateAsync(new ListingCreateViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } });
        await service.ArchiveAsync(id, OwnerMvcTestContext.Principal());
        context.ChangeTracker.Clear();
        Assert.Equal(ListingServiceStatus.Unauthenticated, (await service.GetOwnerListingAsync(id, null)).Status);
        Assert.Equal(ListingServiceStatus.Forbidden, (await service.GetOwnerListingAsync(id, OwnerMvcTestContext.Principal("other"))).Status);
        Assert.Equal(ListingServiceStatus.NotFound, (await service.GetOwnerListingAsync(999, OwnerMvcTestContext.Principal())).Status);

        var result = await service.GetOwnerListingAsync(id, OwnerMvcTestContext.Principal());

        Assert.True(result.IsSuccess);
        Assert.Equal(ListingStatus.Archived, result.Value!.Status);
        Assert.Empty(context.ChangeTracker.Entries());
        result.Value.Title = "Must not be saved";
        await context.SaveChangesAsync();
        Assert.Null((await context.Listings.AsNoTracking().SingleAsync()).Title);
    }

    /// <summary>
    /// Verifies owner management includes drafts and archived listings but excludes another account's listings.
    /// </summary>
    [Fact]
    public async Task OwnerIndex_IncludesOwnDraftsAndArchivedHistoryOnly()
    {
        var draft = await CreateAsync(new ListingCreateViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Draft" });
        var archived = await CreateAsync(new ListingCreateViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Archived" });
        await service.ArchiveAsync(archived, OwnerMvcTestContext.Principal());
        await service.CreateDraftAsync(OwnerMvcTestContext.Principal("other"));
        context.ChangeTracker.Clear();

        var model = Assert.IsType<OwnerListingManagementViewModel>(Assert.IsType<ViewResult>(await Controller().IndexAsync()).Model);

        Assert.Equal(2, model.Listings.Count);
        Assert.Contains(model.Listings, listing => listing.ListingId == draft && listing.Status == ListingStatus.Draft);
        Assert.Contains(model.Listings, listing => listing.ListingId == archived && listing.Status == ListingStatus.Archived);
    }

    /// <summary>
    /// Verifies publication returns service field errors without changing an incomplete draft.
    /// </summary>
    [Fact]
    public async Task PublishPost_RejectsIncompletePersistedData()
    {
        var id = await CreateAsync(new ListingCreateViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Tripod" });
        context.ChangeTracker.Clear();
        var redirect = Assert.IsType<RedirectToActionResult>(await Controller().PublishAsync(id));
        Assert.Equal("SavedReview", redirect.ActionName);
        var validation = await service.ValidateForPublicationAsync(id, OwnerMvcTestContext.Principal());
        Assert.Equal(ListingServiceStatus.ValidationFailed, validation.Status);
        Assert.Contains(validation.Errors, error => error.Field == nameof(Listing.Images));
        Assert.DoesNotContain(validation.Errors, error => error.Field == nameof(Listing.AvailabilityWindows));
        Assert.Equal(ListingStatus.Draft, (await context.Listings.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>
    /// Verifies valid publication and archival preserve listing identity and historical rental/image/availability records.
    /// </summary>
    [Fact]
    public async Task PublishAndArchive_PreserveHistoricalRecords()
    {
        var id = await CompleteListingAsync();
        Assert.IsType<RedirectToActionResult>(await Controller().PublishAsync(id));
        Assert.True((await service.PublishAsync(id, OwnerMvcTestContext.Principal())).IsSuccess);
        var published = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal(ListingStatus.Published, published.Status);
        Assert.NotNull(published.PublishedAtUtc);
        context.RentalRequests.Add(new RentalRequest
        {
            ListingId = id, RenterId = "other", StartDate = new DateOnly(2026, 12, 2), EndDate = new DateOnly(2026, 12, 4),
            DailyPriceAtRequestCents = 1200, TotalPriceCents = 2400, Status = RentalStatus.Completed,
            CreatedAtUtc = DateTime.UtcNow, CompletedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var redirect = Assert.IsType<RedirectToActionResult>(await Controller().ArchiveAsync(id));

        Assert.Equal("Index", redirect.ActionName);
        var archived = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal(ListingStatus.Archived, archived.Status);
        Assert.Equal(published.OwnerId, archived.OwnerId);
        Assert.Equal(published.CreatedAtUtc, archived.CreatedAtUtc);
        Assert.Equal(published.PublishedAtUtc, archived.PublishedAtUtc);
        Assert.Single(await context.RentalRequests.ToListAsync());
        Assert.Single(await context.ListingImages.ToListAsync());
        Assert.Single(await context.AvailabilityWindows.ToListAsync());
        var edit = Assert.IsType<ListingEditViewModel>(Assert.IsType<ViewResult>(await Controller().EditAsync(id)).Model);
        Assert.True(edit.Publication.CanEdit);
    }

    /// <summary>
    /// Verifies every resource operation rejects another account even when form data is otherwise valid.
    /// </summary>
    [Fact]
    public async Task OwnerActions_EnforceOwnershipThroughTheRealService()
    {
        var created = await service.CreateDraftAsync(OwnerMvcTestContext.Principal("other"));
        var id = created.Value!.ListingId;
        context.ChangeTracker.Clear();
        Assert.IsType<ForbidResult>(await Controller().EditAsync(id));
        Assert.IsType<ForbidResult>(await Controller().EditAsync(id, new ListingFormViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Hijack" }));
        Assert.IsType<ForbidResult>(await Controller().PublishAsync(id));
        Assert.IsType<ForbidResult>(await Controller().ArchiveAsync(id));
        Assert.Null((await context.Listings.AsNoTracking().SingleAsync()).Title);
        Assert.Equal(ListingStatus.Draft, (await context.Listings.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>
    /// Verifies invalid edits to a published listing preserve submitted values and leave stored publication data intact.
    /// </summary>
    [Fact]
    public async Task EditPost_PreservesPublishedListingValidation()
    {
        var id = await CompleteListingAsync();
        await service.PublishAsync(id, OwnerMvcTestContext.Principal());
        var input = new ListingFormViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Submitted title", DailyPriceCents = 0 };

        var view = Assert.IsType<ViewResult>(await Controller().EditAsync(id, input));

        Assert.Equal(400, view.StatusCode);
        var model = Assert.IsType<ListingEditViewModel>(view.Model);
        Assert.Equal(input.Title, model.Title);
        Assert.Equal(0, model.DailyPriceCents);
        Assert.Equal(ListingStatus.Published, model.Publication.Status);
        var saved = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal("Tripod", saved.Title);
        Assert.Equal(1200, saved.DailyPriceCents);
    }

    /// <summary>
    /// Creates a complete private fixture using MVC draft creation and isolated image/window metadata.
    /// </summary>
    private async Task<int> CompleteListingAsync()
    {
        var id = await CreateAsync(new ListingCreateViewModel
        { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },
            Title = "Tripod", Description = "Tripod with carry case", Category = ListingCategory.Cameras,
            Condition = ItemCondition.Good, DailyPriceCents = 1200, PickupArea = "Vancouver"
        });
        context.ListingImages.Add(new ListingImage
        {
            ListingId = id, ContainerName = "test-images", BlobName = "test-image.png", ContentType = "image/png",
            SizeBytes = 8, CreatedAtUtc = DateTime.UtcNow
        });
        context.AvailabilityWindows.RemoveRange(context.AvailabilityWindows);
        context.AvailabilityWindows.Add(new AvailabilityWindow
            { ListingId = id, StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2027, 1, 1) });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return id;
    }

    /// <summary>
    /// Creates a draft through MVC and reads only its server-generated redirect ID.
    /// </summary>
    private async Task<int> CreateAsync(ListingCreateViewModel input)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(await Controller().CreateAsync(input));
        context.ChangeTracker.Clear();
        return Assert.IsType<int>(redirect.RouteValues!["id"]);
    }

    /// <summary>
    /// Constructs a fresh request controller using the same private service fixture.
    /// </summary>
    private MyListingsController Controller() => mvc.Controller(service);
}
