using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentRoad.Controllers;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises MVC, actual image/storage services, private SQL metadata, and an in-memory Azure SDK substitute together.
/// </summary>
public sealed class ListingImageMvcIntegrationTests : IAsyncLifetime
{
    private readonly OwnerMvcTestContext mvc = new();
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly ImageMvcBlobContainer container = new();
    private ListingTestDbContext context = null!;
    private ListingImageService images = null!;
    private ListingService listings = null!;

    /// <summary>
    /// Builds isolated SQL and real storage validation with a tiny test size limit and no Azure configuration.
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
        var options = Options.Create(new BlobImageStorageOptions { MaxImageSizeBytes = 16 });
        var storage = new AzureBlobImageStorageService(container, options);
        images = new ListingImageService(context, storage, TimeProvider.System, options, NullLogger<ListingImageService>.Instance);
        listings = new ListingService(context, TimeProvider.System);
    }

    /// <summary>
    /// Releases the private database and ephemeral MVC state after each test.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
        mvc.Dispose();
    }

    /// <summary>
    /// Verifies controller uploads use actual storage type/signature/byte-limit validation rather than trusting form MIME/length.
    /// </summary>
    [Theory]
    [InlineData("Png", true)]
    [InlineData("Jpeg", true)]
    [InlineData("Webp", true)]
    [InlineData("Unsupported", false)]
    [InlineData("Mismatched", false)]
    [InlineData("Oversized", false)]
    [InlineData("Empty", false)]
    public async Task Upload_UsesExistingStorageValidation(string kind, bool valid)
    {
        var id = await DraftAsync();
        var bytes = kind switch
        {
            "Jpeg" => new byte[] { 0xff, 0xd8, 0xff, 0xe0, 0, 0, 0xff, 0xd9 },
            "Webp" => "RIFFxxxxWEBPVP8 "u8.ToArray(),
            "Oversized" => Png().Concat(new byte[20]).ToArray(), "Empty" => Array.Empty<byte>(), _ => Png()
        };
        var type = kind switch { "Jpeg" or "Mismatched" => "image/jpeg", "Webp" => "image/webp", "Unsupported" => "image/gif", _ => "image/png" };
        var controller = Owner();

        var result = await controller.UploadAsync(id, new ListingImageUploadViewModel { File = File(bytes, type), AltText = "Camera" });

        if (valid)
        {
            Assert.IsType<RedirectToActionResult>(result);
            var metadata = await context.ListingImages.AsNoTracking().SingleAsync();
            Assert.Equal(type, metadata.ContentType);
            Assert.Equal(bytes.Length, metadata.SizeBytes);
            Assert.Equal("camera.png", metadata.OriginalFileName);
            Assert.Single(container.Blobs);
        }
        else
        {
            Assert.Equal(400, Assert.IsType<ViewResult>(result).StatusCode);
            Assert.NotEmpty(controller.ModelState["File"]!.Errors);
            Assert.Empty(await context.ListingImages.AsNoTracking().ToListAsync());
            Assert.Empty(container.Blobs);
        }
    }

    /// <summary>
    /// Verifies filenames rejected by existing metadata rules appear as file-field errors without any blob upload.
    /// </summary>
    [Fact]
    public async Task Upload_InvalidFilenameMapsToTheFileField()
    {
        var id = await DraftAsync();
        var controller = Owner();
        var result = await controller.UploadAsync(id, new ListingImageUploadViewModel { File = File(Png(), "image/png", new string('a', 256)) });
        Assert.Equal(400, Assert.IsType<ViewResult>(result).StatusCode);
        Assert.NotEmpty(controller.ModelState["File"]!.Errors);
        Assert.Empty(container.Blobs);
    }

    /// <summary>
    /// Verifies publication is the sole anonymous image-access status and owners can read all existing lifecycle states.
    /// </summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Unavailable)]
    [InlineData(ListingStatus.Archived)]
    public async Task Delivery_EnforcesPublicVersusOwnerAccess(ListingStatus status)
    {
        var (id, imageId) = await SeedAsync(status);
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        foreach (var user in new[] { anonymous, OwnerMvcTestContext.Principal("other"), OwnerMvcTestContext.Principal() })
        {
            var result = await Content(user).GetAsync(id, imageId);
            if (status == ListingStatus.Published || user.FindFirst(ClaimTypes.NameIdentifier)?.Value == "owner")
            {
                var file = Assert.IsType<FileStreamResult>(result);
                Assert.Equal("image/png", file.ContentType);
                await file.FileStream.DisposeAsync();
            }
            else
            {
                Assert.Equal(user.Identity!.IsAuthenticated ? 403 : 401, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
            }
        }
        Assert.Equal(status == ListingStatus.Published ? 3 : 1, container.Downloads);
    }

    /// <summary>
    /// Verifies wrong listing/image pairs and missing images never reach blob storage.
    /// </summary>
    [Fact]
    public async Task Delivery_RejectsMismatchedOrMissingIdsBeforeStorage()
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Published);
        var other = await DraftAsync();
        Assert.IsType<NotFoundResult>(await Content().GetAsync(other, imageId));
        Assert.IsType<NotFoundResult>(await Content().GetAsync(id, 999));
        Assert.IsType<BadRequestResult>(await Content().GetAsync(0, imageId));
        Assert.Equal(0, container.Downloads);
    }

    /// <summary>
    /// Verifies private access cannot be granted through an unauthenticated identity carrying an owner claim.
    /// </summary>
    [Fact]
    public async Task Delivery_DoesNotTrustUnauthenticatedOwnerClaims()
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Draft);
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") }));
        Assert.IsType<UnauthorizedResult>(await Content(user).GetAsync(id, imageId));
        Assert.Equal(0, container.Downloads);
    }

    /// <summary>
    /// Verifies a mismatched stored container cannot retrieve a same-named blob from the configured container.
    /// </summary>
    [Fact]
    public async Task Delivery_RejectsMismatchedContainerMetadata()
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Published);
        await context.ListingImages.Where(image => image.ListingImageId == imageId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(image => image.ContainerName, "other-container"));
        var result = Assert.IsType<ObjectResult>(await Content().GetAsync(id, imageId));
        Assert.Equal(503, result.StatusCode);
        Assert.Equal(0, container.Downloads);
    }

    /// <summary>
    /// Verifies missing blobs and storage authorization/outage/conflict failures map to safe delivery responses.
    /// </summary>
    [Theory]
    [InlineData(404, 404)]
    [InlineData(403, 503)]
    [InlineData(503, 503)]
    [InlineData(412, 409)]
    public async Task Delivery_HandlesStorageFailures(int storageStatus, int expected)
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Published);
        container.DownloadFailureStatus = storageStatus;
        var result = await Content().GetAsync(id, imageId);
        Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        if (result is ObjectResult problem) Assert.DoesNotContain("private-storage", JsonSerializer.Serialize(problem.Value));
    }

    /// <summary>
    /// Verifies changes to visibility or image association during storage access prevent delivery and close the opened stream.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivery_RechecksAccessAfterOpeningStorage(bool removeMetadata)
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Published);
        container.BeforeDownloadReturns = async () =>
        {
            if (removeMetadata) await context.ListingImages.Where(image => image.ListingImageId == imageId).ExecuteDeleteAsync();
            else await listings.ArchiveAsync(id, OwnerMvcTestContext.Principal());
        };

        var result = await Content(new ClaimsPrincipal(new ClaimsIdentity())).GetAsync(id, imageId);

        Assert.Equal(removeMetadata ? 404 : 401, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        Assert.False(container.LastDownload!.CanRead);
    }

    /// <summary>
    /// Verifies cancellation after storage open disposes the stream while preserving request cancellation.
    /// </summary>
    [Fact]
    public async Task Delivery_DisposesOpenedStreamsOnCancellation()
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Published);
        using var cancellation = new CancellationTokenSource();
        container.BeforeDownloadReturns = () => { cancellation.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Content().GetAsync(id, imageId, cancellation.Token));
        Assert.False(container.LastDownload!.CanRead);
    }

    /// <summary>
    /// Verifies owner endpoints compose the real upload/primary/order/delete workflows without duplicating their rules.
    /// </summary>
    [Fact]
    public async Task OwnerEndpoints_ManageImagesThroughExistingServices()
    {
        var id = await DraftAsync();
        Assert.IsType<RedirectToActionResult>(await Owner().UploadAsync(id, new ListingImageUploadViewModel { File = File(Png(), "image/png") }));
        Assert.IsType<RedirectToActionResult>(await Owner().UploadAsync(id, new ListingImageUploadViewModel { File = File(Png(), "image/png") }));
        var ids = await context.ListingImages.AsNoTracking().OrderBy(image => image.DisplayOrder).Select(image => image.ListingImageId).ToArrayAsync();
        Assert.IsType<RedirectToActionResult>(await Owner().SetPrimaryAsync(id, ids[1]));
        Assert.IsType<RedirectToActionResult>(await Owner().SetDisplayOrderAsync(id,
            new ListingImageOrderViewModel { ImageIds = new() { ids[1], ids[0] } }));
        var management = Assert.IsType<ListingImageManagementViewModel>(Assert.IsType<ViewResult>(await Owner().IndexAsync(id)).Model);
        Assert.Equal(new[] { ids[1], ids[0] }, management.ImageIds);
        Assert.True(management.Images[0].Image.IsPrimary);
        Assert.DoesNotContain("BlobName", JsonSerializer.Serialize(management));
        Assert.IsType<RedirectToActionResult>(await Owner().DeleteAsync(id, ids[1]));
        var remaining = await context.ListingImages.AsNoTracking().SingleAsync();
        Assert.True(remaining.IsPrimary);
        Assert.Equal(0, remaining.DisplayOrder);
        Assert.Single(container.Blobs);
    }

    /// <summary>
    /// Verifies ownership checks run before storage and publication cannot lose its last stored image.
    /// </summary>
    [Fact]
    public async Task OwnerEndpoints_EnforceOwnershipAndPublication()
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Published);
        var foreign = Owner(OwnerMvcTestContext.Principal("other"));
        Assert.IsType<ForbidResult>(await foreign.UploadAsync(id, new ListingImageUploadViewModel { File = File(Png(), "image/png") }));
        Assert.IsType<ForbidResult>(await foreign.DeleteAsync(id, imageId));
        Assert.IsType<ForbidResult>(await foreign.SetPrimaryAsync(id, imageId));
        Assert.IsType<ForbidResult>(await foreign.SetDisplayOrderAsync(id, new ListingImageOrderViewModel { ImageIds = new() { imageId } }));
        Assert.IsType<ForbidResult>(await foreign.IndexAsync(id));
        Assert.Equal(400, Assert.IsType<ViewResult>(await Owner().DeleteAsync(id, imageId)).StatusCode);
        Assert.Equal(0, container.Deletes);
        Assert.Single(container.Blobs);
    }

    /// <summary>
    /// Verifies persistent physical-deletion failure is reported after metadata removal using real orchestration and storage errors.
    /// </summary>
    [Fact]
    public async Task Delete_ReportsActualCleanupPending()
    {
        var (id, imageId) = await SeedAsync(ListingStatus.Draft);
        container.DeleteFailures = 10;

        var view = Assert.IsType<ViewResult>(await Owner().DeleteAsync(id, imageId));

        Assert.Equal(409, view.StatusCode);
        var model = Assert.IsType<ListingImageManagementViewModel>(view.Model);
        Assert.True(model.Outcome!.MetadataRemoved);
        Assert.False(model.Outcome.BlobRemoved);
        Assert.Empty(model.Images);
        Assert.Empty(await context.ListingImages.AsNoTracking().ToListAsync());
        Assert.Single(container.Blobs);
        Assert.Equal(2, container.Deletes);
    }

    /// <summary>
    /// Creates a complete draft in private SQL using existing scalar/date rules.
    /// </summary>
    private async Task<int> DraftAsync()
    {
        var result = await listings.CreateDraftAsync(OwnerMvcTestContext.Principal(), new ListingUpdate
        {
            Title = "Camera", Description = "Camera with lens", Category = ListingCategory.Cameras,
            Condition = ItemCondition.Good, DailyPriceCents = 1000, PickupArea = "Vancouver",
            AvailabilityWindows = new[] { new ListingAvailabilityPeriod(new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 1)) }
        });
        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        return result.Value!.ListingId;
    }

    /// <summary>
    /// Uploads through the real services and establishes a selected lifecycle status in the isolated fixture.
    /// </summary>
    private async Task<(int ListingId, int ImageId)> SeedAsync(ListingStatus status)
    {
        var id = await DraftAsync();
        Assert.IsType<RedirectToActionResult>(await Owner().UploadAsync(id, new ListingImageUploadViewModel { File = File(Png(), "image/png") }));
        var imageId = await context.ListingImages.Select(image => image.ListingImageId).SingleAsync();
        if (status == ListingStatus.Published) Assert.True((await listings.PublishAsync(id, OwnerMvcTestContext.Principal())).IsSuccess);
        else if (status == ListingStatus.Archived) await listings.ArchiveAsync(id, OwnerMvcTestContext.Principal());
        else if (status == ListingStatus.Unavailable)
            await context.Listings.Where(listing => listing.ListingId == id).ExecuteUpdateAsync(setters => setters.SetProperty(listing => listing.Status, status));
        context.ChangeTracker.Clear();
        return (id, imageId);
    }

    /// <summary>
    /// Constructs an owner request controller without web hosting or application configuration.
    /// </summary>
    private ListingImagesController Owner(ClaimsPrincipal? user = null) => mvc.ConfigureController(new ListingImagesController(images, listings, Options.Create(new BlobImageStorageOptions { MaxImageSizeBytes = 16 })), "ListingImages", user);

    /// <summary>
    /// Constructs an image-delivery request using a selected trusted or anonymous principal.
    /// </summary>
    private ListingImageContentController Content(ClaimsPrincipal? user = null) => mvc.ConfigureController(new ListingImageContentController(images), "ListingImageContent", user);

    /// <summary>
    /// Supplies a synthetic multipart file whose remaining bytes are validated by the real storage service.
    /// </summary>
    private static IFormFile File(byte[] bytes, string type, string name = "../../camera.png") =>
        new FormFile(new MemoryStream(bytes), 0, bytes.Length, "File", name) { Headers = new HeaderDictionary(), ContentType = type };

    /// <summary>
    /// Supplies only PNG signature bytes, matching the storage layer's documented signature-based validation scope.
    /// </summary>
    private static byte[] Png() => new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
}
