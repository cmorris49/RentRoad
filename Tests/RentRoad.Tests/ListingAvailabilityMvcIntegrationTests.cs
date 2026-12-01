using System.Security.Claims;
using System.Text.Json;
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
/// Exercises availability MVC and existing date/rental/publication rules against private SQLite databases only.
/// </summary>
public sealed class ListingAvailabilityMvcIntegrationTests : IAsyncLifetime
{
    private readonly OwnerMvcTestContext mvc = new();
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly DateOnly start = new(2026, 12, 1);
    private ListingTestDbContext context = null!;
    private ListingService service = null!;

    /// <summary>
    /// Creates a private relational schema and synthetic accounts without loading application configuration.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        context = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" }, new ApplicationUser { Id = "other", DisplayName = "Other" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = new ListingService(context, TimeProvider.System);
    }

    /// <summary>
    /// Disposes the private database and ephemeral MVC services.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
        mvc.Dispose();
    }

    /// <summary>
    /// Verifies window/block CRUD uses server-selected relationships and preserves half-open dates and private reasons.
    /// </summary>
    [Fact]
    public async Task WindowAndBlockCrud_PersistsThroughExistingServiceRules()
    {
        var id = await DraftAsync();
        Assert.IsType<RedirectToActionResult>(await Controller().CreateWindowAsync(id, Window(0, 10)));
        var window = await context.AvailabilityWindows.AsNoTracking().SingleAsync();
        Assert.IsType<RedirectToActionResult>(await Controller().UpdateWindowAsync(id, window.AvailabilityWindowId, Window(1, 11)));
        Assert.IsType<RedirectToActionResult>(await Controller().CreateBlockAsync(id, Block(3, 4, "  Maintenance  ")));
        var block = await context.AvailabilityBlocks.AsNoTracking().SingleAsync();
        Assert.Equal("Maintenance", block.Reason);
        Assert.IsType<RedirectToActionResult>(await Controller().UpdateBlockAsync(id, block.AvailabilityBlockId, Block(4, 6, "Owner use")));
        var snapshot = Assert.IsType<ListingAvailabilityManagementViewModel>(Assert.IsType<ViewResult>(await Controller().IndexAsync(id)).Model);
        Assert.Equal(start.AddDays(1), Assert.Single(snapshot.AvailabilityWindows).Period.StartDate);
        Assert.Equal(start.AddDays(11), snapshot.AvailabilityWindows[0].Period.EndDate);
        Assert.Equal("Owner use", Assert.Single(snapshot.AvailabilityBlocks).Reason);
        Assert.IsType<RedirectToActionResult>(await Controller().RemoveBlockAsync(id, block.AvailabilityBlockId));
        Assert.IsType<RedirectToActionResult>(await Controller().RemoveWindowAsync(id, window.AvailabilityWindowId));
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
        Assert.Empty(await context.AvailabilityBlocks.ToListAsync());
        Assert.Equal(ListingStatus.Draft, (await context.Listings.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>
    /// Verifies invalid, unspecified, and duplicate dates fail without changing availability or parent timestamps.
    /// </summary>
    [Theory]
    [InlineData(false, "Equal")]
    [InlineData(false, "Reversed")]
    [InlineData(false, "Default")]
    [InlineData(true, "Equal")]
    [InlineData(true, "Reversed")]
    [InlineData(true, "Default")]
    public async Task InvalidRanges_ReturnFieldErrorsWithoutWrites(bool block, string invalid)
    {
        var id = await DraftAsync();
        var before = (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc;
        var from = invalid == "Default" ? default(DateOnly) : start;
        var until = invalid == "Equal" ? start : invalid == "Reversed" ? start.AddDays(-1) : start.AddDays(1);
        var controller = Controller();

        var result = block
            ? await controller.CreateBlockAsync(id, new() { StartDate = from, LastDay = until.AddDays(-1) })
            : await controller.CreateWindowAsync(id, new() { StartDate = from, LastDay = until.AddDays(-1) });

        Assert.Equal(400, Assert.IsType<ViewResult>(result).StatusCode);
        Assert.NotEmpty(controller.ModelState["LastDay"]!.Errors);
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
        Assert.Empty(await context.AvailabilityBlocks.ToListAsync());
        Assert.Equal(before, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies existing overlap/adjacency policies are preserved and only exact duplicate pairs are rejected.
    /// </summary>
    [Fact]
    public async Task OverlapsAndAdjacentPeriods_RemainAllowedWhileDuplicatesFail()
    {
        var id = await DraftAsync();
        foreach (var pair in new[] { (0, 5), (5, 10), (3, 8) })
        {
            Assert.IsType<RedirectToActionResult>(await Controller().CreateWindowAsync(id, Window(pair.Item1, pair.Item2)));
        }
        Assert.Equal(400, Assert.IsType<ViewResult>(await Controller().CreateWindowAsync(id, Window(0, 5))).StatusCode);
        foreach (var pair in new[] { (10, 12), (12, 15), (11, 13) })
        {
            Assert.IsType<RedirectToActionResult>(await Controller().CreateBlockAsync(id, Block(pair.Item1, pair.Item2)));
        }
        Assert.Equal(400, Assert.IsType<ViewResult>(await Controller().CreateBlockAsync(id, Block(10, 12))).StatusCode);
        Assert.Equal(3, await context.AvailabilityWindows.CountAsync());
        Assert.Equal(3, await context.AvailabilityBlocks.CountAsync());
    }

    /// <summary>
    /// Verifies protected rentals reject window removals/shrinks/replacements and intersecting block changes.
    /// </summary>
    [Theory]
    [InlineData(RentalStatus.Approved)]
    [InlineData(RentalStatus.Active)]
    public async Task RentalConflicts_Use409WithoutInvalidatingReservations(RentalStatus status)
    {
        var id = await DraftAsync();
        await Controller().CreateWindowAsync(id, Window(0, 10));
        await Controller().CreateBlockAsync(id, Block(10, 12));
        var window = await context.AvailabilityWindows.AsNoTracking().SingleAsync();
        var block = await context.AvailabilityBlocks.AsNoTracking().SingleAsync();
        await ReservationAsync(id, status);
        var operations = new Func<ListingAvailabilityController, Task<IActionResult>>[]
        {
            controller => controller.RemoveWindowAsync(id, window.AvailabilityWindowId),
            controller => controller.UpdateWindowAsync(id, window.AvailabilityWindowId, Window(3, 10)),
            controller => controller.CreateBlockAsync(id, Block(3, 4)),
            controller => controller.UpdateBlockAsync(id, block.AvailabilityBlockId, Block(1, 3)),
            controller => controller.ReplaceWindowsAsync(id, new() { Windows = new() { Window(0, 4), Window(5, 10) } })
        };
        foreach (var operation in operations)
        {
            var controller = Controller();
            var view = Assert.IsType<ViewResult>(await operation(controller));
            Assert.Equal(409, view.StatusCode);
            var model = Assert.IsType<ListingAvailabilityManagementViewModel>(view.Model);
            Assert.Equal(ListingServiceStatus.Conflict, model.Feedback!.Status);
            Assert.NotEmpty(controller.ModelState[string.Empty]!.Errors);
        }
        Assert.Equal(window.StartDate, (await context.AvailabilityWindows.AsNoTracking().SingleAsync()).StartDate);
        Assert.Equal(block.StartDate, (await context.AvailabilityBlocks.AsNoTracking().SingleAsync()).StartDate);
        Assert.Equal(status, (await context.RentalRequests.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(6000, (await context.RentalRequests.AsNoTracking().SingleAsync()).TotalPriceCents);
        Assert.IsType<RedirectToActionResult>(await Controller().CreateBlockAsync(id, Block(0, 2)));
        Assert.IsType<RedirectToActionResult>(await Controller().CreateBlockAsync(id, Block(8, 10)));
        Assert.IsType<RedirectToActionResult>(await Controller().ReplaceWindowsAsync(id, new() { Windows = new() { Window(0, 5), Window(5, 10) } }));
    }

    /// <summary>
    /// Verifies replacement preserves scalar fields exactly, including legacy whitespace, private blocks, and creation identity.
    /// </summary>
    [Fact]
    public async Task Replacement_ChangesOnlyWindowsAndUpdateTimestamp()
    {
        var id = await DraftAsync();
        await Controller().CreateWindowAsync(id, Window(0, 10));
        await Controller().CreateBlockAsync(id, Block(12, 14, "Keep private note"));
        await context.Listings.Where(listing => listing.ListingId == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(listing => listing.Title, "  Legacy title  ").SetProperty(listing => listing.PickupArea, "  Vancouver  "));
        var before = await context.Listings.AsNoTracking().SingleAsync();

        Assert.IsType<RedirectToActionResult>(await Controller().ReplaceWindowsAsync(id,
            new() { Windows = new() { Window(1, 8), Window(9, 15) } }));

        var after = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.Description, after.Description);
        Assert.Equal(before.PickupArea, after.PickupArea);
        Assert.Equal(before.DailyPriceCents, after.DailyPriceCents);
        Assert.Equal(before.Category, after.Category);
        Assert.Equal(before.Condition, after.Condition);
        Assert.Equal(before.OwnerId, after.OwnerId);
        Assert.Equal(before.CreatedAtUtc, after.CreatedAtUtc);
        Assert.Equal(before.PublishedAtUtc, after.PublishedAtUtc);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal("Keep private note", (await context.AvailabilityBlocks.AsNoTracking().SingleAsync()).Reason);
        Assert.Equal(2, await context.AvailabilityWindows.CountAsync());
        Assert.IsType<RedirectToActionResult>(await Controller().ReplaceWindowsAsync(id, new()));
        Assert.Empty(await context.AvailabilityWindows.ToListAsync());
        Assert.Single(await context.AvailabilityBlocks.ToListAsync());
    }

    /// <summary>
    /// Verifies whole-set validation rejects duplicates/null requests atomically without deleting existing windows.
    /// </summary>
    [Fact]
    public async Task Replacement_RejectsInvalidSetsBeforeMutation()
    {
        var id = await DraftAsync();
        await Controller().CreateWindowAsync(id, Window(0, 10));
        var windowId = await context.AvailabilityWindows.Select(window => window.AvailabilityWindowId).SingleAsync();
        var controller = Controller();
        var result = Assert.IsType<ViewResult>(await controller.ReplaceWindowsAsync(id, new() { Windows = new() { Window(1, 5), Window(1, 5) } }));
        Assert.Equal(400, result.StatusCode);
        Assert.NotEmpty(controller.ModelState["Windows[1]"]!.Errors);
        Assert.Equal(windowId, await context.AvailabilityWindows.Select(window => window.AvailabilityWindowId).SingleAsync());
        Assert.Equal(ListingServiceStatus.ValidationFailed, (await service.ReplaceAvailabilityWindowsAsync(id, OwnerMvcTestContext.Principal(), null)).Status);
    }

    /// <summary>
    /// Verifies published and unavailable listings retain valid windows through both single and bulk paths.
    /// </summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task AvailabilityChanges_PreservePublicationConsistency(ListingStatus status)
    {
        var id = await DraftAsync();
        await Controller().CreateWindowAsync(id, Window(0, 10));
        context.ListingImages.Add(new ListingImage { ListingId = id, ContainerName = "test", BlobName = "test.png", ContentType = "image/png", SizeBytes = 8, CreatedAtUtc = DateTime.UtcNow });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        Assert.True((await service.PublishAsync(id, OwnerMvcTestContext.Principal())).IsSuccess);
        if (status == ListingStatus.Unavailable)
            await context.Listings.Where(listing => listing.ListingId == id).ExecuteUpdateAsync(setters => setters.SetProperty(listing => listing.Status, status));
        var windowId = await context.AvailabilityWindows.Select(window => window.AvailabilityWindowId).SingleAsync();
        Assert.Equal(400, Assert.IsType<ViewResult>(await Controller().RemoveWindowAsync(id, windowId)).StatusCode);
        Assert.Equal(400, Assert.IsType<ViewResult>(await Controller().ReplaceWindowsAsync(id, new())).StatusCode);
        Assert.IsType<RedirectToActionResult>(await Controller().ReplaceWindowsAsync(id, new() { Windows = new() { Window(10, 20) } }));
        Assert.Equal(status, (await context.Listings.AsNoTracking().SingleAsync()).Status);
        Assert.Single(await context.AvailabilityWindows.ToListAsync());
    }

    /// <summary>
    /// Verifies child IDs must belong to the route-selected listing, even when both listings share an owner.
    /// </summary>
    [Fact]
    public async Task MissingAndForeignRecords_Return404()
    {
        var id = await DraftAsync();
        var other = await DraftAsync();
        await Controller().CreateWindowAsync(other, Window(0, 10));
        await Controller().CreateBlockAsync(other, Block(2, 4));
        var windowId = await context.AvailabilityWindows.Select(window => window.AvailabilityWindowId).SingleAsync();
        var blockId = await context.AvailabilityBlocks.Select(block => block.AvailabilityBlockId).SingleAsync();
        Assert.IsType<NotFoundResult>(await Controller().UpdateWindowAsync(id, windowId, Window(1, 8)));
        Assert.IsType<NotFoundResult>(await Controller().RemoveWindowAsync(id, windowId));
        Assert.IsType<NotFoundResult>(await Controller().UpdateBlockAsync(id, blockId, Block(3, 5)));
        Assert.IsType<NotFoundResult>(await Controller().RemoveBlockAsync(id, blockId));
        Assert.IsType<NotFoundResult>(await Controller().IndexAsync(999));
        Assert.IsType<NotFoundResult>(await Controller().CreateWindowAsync(999, Window(0, 10)));
        Assert.Single(await context.AvailabilityWindows.ToListAsync());
        Assert.Single(await context.AvailabilityBlocks.ToListAsync());
    }

    /// <summary>
    /// Verifies all mutations require the authenticated owner and archived owners retain availability management.
    /// </summary>
    [Fact]
    public async Task AvailabilityActions_EnforceOwnerAndArchivedState()
    {
        var id = await DraftAsync();
        await Controller().CreateWindowAsync(id, Window(0, 10));
        await Controller().CreateBlockAsync(id, Block(2, 4));
        var windowId = await context.AvailabilityWindows.Select(window => window.AvailabilityWindowId).SingleAsync();
        var blockId = await context.AvailabilityBlocks.Select(block => block.AvailabilityBlockId).SingleAsync();
        var operations = new Func<ListingAvailabilityController, Task<IActionResult>>[]
        {
            controller => controller.CreateWindowAsync(id, Window(10, 20)),
            controller => controller.UpdateWindowAsync(id, windowId, Window(1, 9)),
            controller => controller.RemoveWindowAsync(id, windowId),
            controller => controller.ReplaceWindowsAsync(id, new() { Windows = new() { Window(0, 20) } }),
            controller => controller.CreateBlockAsync(id, Block(5, 6)),
            controller => controller.UpdateBlockAsync(id, blockId, Block(3, 5)),
            controller => controller.RemoveBlockAsync(id, blockId)
        };
        foreach (var operation in operations) Assert.IsType<ForbidResult>(await operation(Controller(OwnerMvcTestContext.Principal("other"))));
        Assert.IsType<ForbidResult>(await Controller(OwnerMvcTestContext.Principal("other")).IndexAsync(id));
        Assert.IsType<ChallengeResult>(await Controller(new ClaimsPrincipal(new ClaimsIdentity())).IndexAsync(id));
        await service.ArchiveAsync(id, OwnerMvcTestContext.Principal());
        foreach (var operation in operations) Assert.IsType<RedirectToActionResult>(await operation(Controller()));
        var archived = Assert.IsType<ListingAvailabilityManagementViewModel>(Assert.IsType<ViewResult>(await Controller().IndexAsync(id)).Model);
        Assert.True(archived.CanEdit);
    }

    /// <summary>
    /// Verifies the private owner read is detached and private block reasons never enter the existing public detail contract.
    /// </summary>
    [Fact]
    public async Task OwnerAvailabilityRead_IsDetachedAndDoesNotChangePublicPrivacy()
    {
        var id = await DraftAsync();
        await Controller().CreateWindowAsync(id, Window(0, 10));
        await Controller().CreateBlockAsync(id, Block(2, 4, "private-secret-reason"));
        context.ListingImages.Add(new ListingImage { ListingId = id, ContainerName = "test", BlobName = "test.png", ContentType = "image/png", SizeBytes = 8, CreatedAtUtc = DateTime.UtcNow });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        await service.PublishAsync(id, OwnerMvcTestContext.Principal());
        var snapshot = await service.GetOwnerAvailabilityAsync(id, OwnerMvcTestContext.Principal());
        Assert.Equal("private-secret-reason", snapshot.Value!.AvailabilityBlocks.Single().Reason);
        Assert.Empty(context.ChangeTracker.Entries());
        snapshot.Value.AvailabilityBlocks.Single().Reason = "Not saved";
        await context.SaveChangesAsync();
        Assert.Equal("private-secret-reason", (await context.AvailabilityBlocks.AsNoTracking().SingleAsync()).Reason);
        var publicDetails = await service.GetPublishedDetailsAsync(id);
        Assert.DoesNotContain("private-secret-reason", JsonSerializer.Serialize(publicDetails.Value));
        var controller = mvc.ConfigureController(new ListingsController(service, new MessagingMvcStub()), "Listings");
        var publicModel = Assert.IsType<ViewResult>(await controller.DetailsAsync(id)).Model;
        Assert.DoesNotContain("private-secret-reason", JsonSerializer.Serialize(publicModel));
    }

    /// <summary>
    /// Creates an owned draft without availability or live external dependencies.
    /// </summary>
    private async Task<int> DraftAsync()
    {
        var created = await service.CreateDraftAsync(OwnerMvcTestContext.Principal(), new ListingUpdate
        {
            Title = "Camera", Description = "Camera with lens", Category = ListingCategory.Cameras,
            Condition = ItemCondition.Good, DailyPriceCents = 1000, PickupArea = "Vancouver"
        });
        context.ChangeTracker.Clear();
        return created.Value!.ListingId;
    }

    /// <summary>
    /// Seeds only a private test reservation to verify existing protection rules without implementing rental operations.
    /// </summary>
    private async Task ReservationAsync(int listingId, RentalStatus status)
    {
        context.RentalRequests.Add(new RentalRequest
        {
            ListingId = listingId, RenterId = "other", StartDate = start.AddDays(2), EndDate = start.AddDays(8),
            DailyPriceAtRequestCents = 1000, TotalPriceCents = 6000, Status = status, CreatedAtUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>
    /// Supplies window input relative to a stable DateOnly fixture.
    /// </summary>
    private ListingAvailabilityWindowInputViewModel Window(int from, int until) => new() { StartDate = start.AddDays(from), LastDay = start.AddDays(until - 1) };

    /// <summary>
    /// Supplies private block input with the same half-open convention.
    /// </summary>
    private ListingAvailabilityBlockInputViewModel Block(int from, int until, string? reason = null) => new()
        { StartDate = start.AddDays(from), LastDay = start.AddDays(until - 1), Reason = reason };

    /// <summary>
    /// Configures a fresh request context using the isolated service and selected principal.
    /// </summary>
    private ListingAvailabilityController Controller(ClaimsPrincipal? user = null) => mvc.ConfigureController(new ListingAvailabilityController(service), "ListingAvailability", user);
}
