using System.Data.Common;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises image orchestration using private relational databases and in-memory blob storage only.
/// </summary>
public sealed class ListingImageTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly FakeStorage storage = new();
    private readonly TestClock clock = new();
    private readonly TestLogger logger = new();
    private ListingTestDbContext context = null!;
    private ListingImageService service = null!;

    /// <summary>
    /// Creates an isolated database and synthetic accounts without loading application configuration.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        context = TestContext();
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" },
            new ApplicationUser { Id = "other", DisplayName = "Other" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        service = Service(context);
    }

    /// <summary>
    /// Releases each test's private SQLite connection.
    /// </summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
    }

    /// <summary>
    /// Rejects a ninth addition before storage and preserves all existing images and metadata.
    /// </summary>
    /// <returns>Completion of cap and subsequent permitted replacement assertions.</returns>
    [Fact]
    public async Task UploadAsync_EnforcesEightPhotosWithoutDeletingExistingImages()
    {
        var listing = await DraftAsync();
        var first = 0;

        for (var index = 0; index < ListingImageService.MAX_IMAGES; index++)
        {
            var image = await UploadAsync(listing.ListingId);
            first = index == 0 ? image.ListingImageId : first;
        }

        var before = storage.Blobs.Keys.Order().ToArray();
        await using var input = ImageStream();
        var rejected = await service.UploadAsync(listing.ListingId, Principal(), input, "image/png");
        Assert.Equal(ListingServiceStatus.ValidationFailed, rejected.Status);
        Assert.Equal(before, storage.Blobs.Keys.Order());
        Assert.Equal(8, storage.Uploads);
        Assert.Equal(8, await context.ListingImages.CountAsync());
        Assert.True((await service.DeleteAsync(listing.ListingId, first, Principal())).IsSuccess);
        Assert.NotNull(await UploadAsync(listing.ListingId));
        var saved = await context.ListingImages.AsNoTracking().OrderBy(image => image.DisplayOrder).ToArrayAsync();
        Assert.Equal(Enumerable.Range(0, 8), saved.Select(image => image.DisplayOrder));
        Assert.Single(saved, image => image.IsPrimary);
    }

    /// <summary>
    /// Rechecks the cap after storage and compensates only the losing upload when another request fills the last position.
    /// </summary>
    /// <param name="cleanupFails">Whether compensating blob deletion should report pending cleanup.</param>
    /// <returns>Completion of the race and orphan-recovery assertions.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadAsync_RechecksCapacityAfterUploadAndPreservesCleanup(bool cleanupFails)
    {
        var listing = await DraftAsync();

        for (var index = 0; index < 7; index++)
        {
            await UploadAsync(listing.ListingId);
        }

        storage.AfterUpload = async () =>
        {
            await using var concurrent = TestContext();
            concurrent.ListingImages.Add(new ListingImage
            {
                ListingId = listing.ListingId, ContainerName = "listing-images", BlobName = "images/concurrent.png",
                ContentType = "image/png", SizeBytes = 8, DisplayOrder = 7, CreatedAtUtc = DateTime.UnixEpoch
            });
            await concurrent.SaveChangesAsync();
            storage.Blobs["images/concurrent.png"] = [1];
        };
        storage.DeleteFailures = cleanupFails ? 10 : 0;
        await using var input = ImageStream();
        var result = await service.UploadAsync(listing.ListingId, Principal(), input, "image/png");
        Assert.Equal(cleanupFails ? ListingServiceStatus.CleanupPending : ListingServiceStatus.ValidationFailed, result.Status);
        Assert.Equal(8, await context.ListingImages.CountAsync());
        Assert.Equal(cleanupFails ? 9 : 8, storage.Blobs.Count);
        Assert.DoesNotContain("images/concurrent.png", storage.DeleteNames);
    }

    /// <summary>
    /// Verifies complete server-generated metadata, path stripping, default primary selection, and timestamps.
    /// </summary>
    [Fact]
    public async Task UploadAsync_PersistsMetadataWithoutChangingOwnershipOrCreationTime()
    {
        var listing = await DraftAsync();
        clock.Advance();
        await using var input = ImageStream();

        var result = await service.UploadAsync(listing.ListingId, Principal(), input, "image/png", @"C:\uploads\camera.png", "  Camera  ");

        Assert.True(result.IsSuccess);
        var image = await context.ListingImages.AsNoTracking().SingleAsync();
        Assert.Equal("listing-images", image.ContainerName);
        Assert.Equal(result.Value!.BlobName, image.BlobName);
        Assert.Equal("camera.png", image.OriginalFileName);
        Assert.Equal("Camera", image.AltText);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(8, image.SizeBytes);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, image.CreatedAtUtc);
        Assert.Equal(0, image.DisplayOrder);
        Assert.True(image.IsPrimary);
        Assert.True(input.CanRead);
        var storedListing = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal("owner", storedListing.OwnerId);
        Assert.Equal(listing.CreatedAtUtc, storedListing.CreatedAtUtc);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, storedListing.UpdatedAtUtc);
        Assert.Equal(ListingStatus.Draft, storedListing.Status);
    }

    /// <summary>
    /// Verifies subsequent uploads append without replacing the selected primary image.
    /// </summary>
    [Fact]
    public async Task UploadAsync_AppendsImagesAndPreservesPrimary()
    {
        var listing = await DraftAsync();
        var first = await UploadAsync(listing.ListingId);
        var second = await UploadAsync(listing.ListingId);
        Assert.NotEqual(first.BlobName, second.BlobName);
        var images = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!;
        Assert.Equal(new[] { 0, 1 }, images.Select(image => image.DisplayOrder));
        Assert.Equal(first.ListingImageId, Assert.Single(images, image => image.IsPrimary).ListingImageId);
    }

    /// <summary>
    /// Verifies invalid text metadata and missing input are rejected before uploading any bytes.
    /// </summary>
    [Fact]
    public async Task UploadAsync_ValidatesInputBeforeStorage()
    {
        var listing = await DraftAsync();
        await using var input = ImageStream();
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.UploadAsync(listing.ListingId, Principal(), input, "image/png", new string('a', 256))).Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.UploadAsync(listing.ListingId, Principal(), input, "image/png", altText: new string('a', 251))).Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.UploadAsync(listing.ListingId, Principal(), input, "image/png", "bad\nname.png")).Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.UploadAsync(listing.ListingId, Principal(), null, "image/png")).Status);
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.UploadAsync(listing.ListingId, Principal(), input, null)).Status);
        Assert.Equal(0, storage.Uploads);
    }

    /// <summary>
    /// Verifies storage validation and connectivity failures do not create metadata.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadAsync_ReportsStorageFailures(bool invalidInput)
    {
        var listing = await DraftAsync();
        storage.UploadFailure = invalidInput ? new ArgumentException("Invalid bytes")
            : new BlobImageStorageException(BlobImageStorageFailure.Unavailable, "secret diagnostic");
        await using var input = ImageStream();

        var result = await service.UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.Equal(invalidInput ? ListingServiceStatus.ValidationFailed : ListingServiceStatus.StorageFailed, result.Status);
        Assert.Empty(await context.ListingImages.ToListAsync());
        Assert.DoesNotContain("secret", string.Join(" ", result.Errors.Select(error => error.Message)));
        Assert.DoesNotContain("secret", string.Join(" ", logger.Messages));
    }

    /// <summary>
    /// Verifies every owner operation rejects anonymous, foreign-owner, and missing-listing requests.
    /// </summary>
    [Theory]
    [InlineData("Upload")]
    [InlineData("Delete")]
    [InlineData("Primary")]
    [InlineData("Order")]
    [InlineData("Read")]
    public async Task ImageOperations_RequireOwnedListings(string operation)
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        var uploads = storage.Uploads;
        Assert.Equal(ListingServiceStatus.Unauthenticated, await InvokeAsync(operation, listing.ListingId, image.ListingImageId, null));
        Assert.Equal(ListingServiceStatus.Unauthenticated, await InvokeAsync(operation, listing.ListingId, image.ListingImageId,
            new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") }))));
        Assert.Equal(ListingServiceStatus.Forbidden, await InvokeAsync(operation, listing.ListingId, image.ListingImageId, Principal("other")));
        Assert.Equal(ListingServiceStatus.NotFound, await InvokeAsync(operation, 999, image.ListingImageId, Principal()));
        Assert.Equal(uploads, storage.Uploads);
        Assert.Empty(storage.DeleteNames);
        Assert.Single(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies owners can manage archived images without changing listing identity or publication status.
    /// </summary>
    [Theory]
    [InlineData("Upload")]
    [InlineData("Delete")]
    [InlineData("Primary")]
    [InlineData("Order")]
    public async Task ImageOperations_AllowArchivedOwnerChanges(string operation)
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        await new ListingService(context, clock).ArchiveAsync(listing.ListingId, Principal());
        Assert.Equal(ListingServiceStatus.Success, await InvokeAsync(operation, listing.ListingId, image.ListingImageId, Principal()));
        Assert.Equal(operation == "Delete" ? 0 : operation == "Upload" ? 2 : 1,
            (await service.GetImagesAsync(listing.ListingId, Principal())).Value!.Count);
        Assert.Equal(operation == "Delete" ? 1 : 0, storage.DeleteNames.Count);
        Assert.Equal(ListingStatus.Archived, (await context.Listings.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>
    /// Verifies submitted image IDs cannot select another listing's image, even for the same owner.
    /// </summary>
    [Theory]
    [InlineData("Delete")]
    [InlineData("Primary")]
    public async Task ImageOperations_RejectForeignMissingAndInvalidIds(string operation)
    {
        var listing = await DraftAsync();
        var other = await DraftAsync();
        var foreign = await UploadAsync(other.ListingId);
        Assert.Equal(ListingServiceStatus.NotFound, await InvokeAsync(operation, listing.ListingId, foreign.ListingImageId, Principal()));
        Assert.Equal(ListingServiceStatus.NotFound, await InvokeAsync(operation, listing.ListingId, 999, Principal()));
        Assert.Equal(ListingServiceStatus.ValidationFailed, await InvokeAsync(operation, listing.ListingId, 0, Principal()));
        Assert.Empty(storage.DeleteNames);
        Assert.True(storage.Blobs.ContainsKey(foreign.BlobName));
    }

    /// <summary>
    /// Verifies primary selection preserves uniqueness under the actual relational filtered index.
    /// </summary>
    [Fact]
    public async Task SetPrimaryAsync_ChangesExactlyOneFlagAndPreservesOtherMetadata()
    {
        var listing = await DraftAsync();
        var first = await UploadAsync(listing.ListingId);
        var second = await UploadAsync(listing.ListingId);
        clock.Advance();

        Assert.True((await service.SetPrimaryAsync(listing.ListingId, second.ListingImageId, Principal())).IsSuccess);

        var images = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!;
        Assert.Equal(second.ListingImageId, Assert.Single(images, image => image.IsPrimary).ListingImageId);
        Assert.Equal(first.CreatedAtUtc, images[0].CreatedAtUtc);
        Assert.Equal(first.BlobName, images[0].BlobName);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
        context.ListingImages.Add(new ListingImage
        {
            ListingId = listing.ListingId, ContainerName = "listing-images", BlobName = "invalid-second-primary",
            ContentType = "image/png", SizeBytes = 8, IsPrimary = true, CreatedAtUtc = clock.GetUtcNow().UtcDateTime
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();
        Assert.Single((await service.GetImagesAsync(listing.ListingId, Principal())).Value!, image => image.IsPrimary);
    }

    /// <summary>
    /// Verifies failure between clearing and setting a primary rolls the entire transaction back.
    /// </summary>
    [Fact]
    public async Task SetPrimaryAsync_RollsBackIntermediateFlagsOnFailure()
    {
        var listing = await DraftAsync();
        var first = await UploadAsync(listing.ListingId);
        var second = await UploadAsync(listing.ListingId);
        await using var database = TestContext(new SaveFault(2));

        var result = await Service(database).SetPrimaryAsync(listing.ListingId, second.ListingImageId, Principal());

        Assert.Equal(ListingServiceStatus.PersistenceFailed, result.Status);
        Assert.Equal(first.ListingImageId, Assert.Single((await service.GetImagesAsync(listing.ListingId, Principal())).Value!,
            image => image.IsPrimary).ListingImageId);
    }

    /// <summary>
    /// Verifies explicit ordering is contiguous, detached, and independent of primary selection.
    /// </summary>
    [Fact]
    public async Task SetDisplayOrderAsync_PersistsTheCompleteOrder()
    {
        var listing = await DraftAsync();
        var first = await UploadAsync(listing.ListingId);
        var second = await UploadAsync(listing.ListingId);
        var third = await UploadAsync(listing.ListingId);

        var result = await service.SetDisplayOrderAsync(listing.ListingId,
            new[] { third.ListingImageId, first.ListingImageId, second.ListingImageId }, Principal());

        Assert.True(result.IsSuccess);
        var images = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!;
        Assert.Equal(new[] { third.ListingImageId, first.ListingImageId, second.ListingImageId }, images.Select(image => image.ListingImageId));
        Assert.Equal(new[] { 0, 1, 2 }, images.Select(image => image.DisplayOrder));
        Assert.Equal(first.ListingImageId, Assert.Single(images, image => image.IsPrimary).ListingImageId);
        Assert.Empty(context.ChangeTracker.Entries());
    }

    /// <summary>
    /// Verifies duplicate, incomplete, foreign, and stale order submissions cannot change any positions.
    /// </summary>
    [Fact]
    public async Task SetDisplayOrderAsync_RejectsInvalidPermutations()
    {
        var listing = await DraftAsync();
        var first = await UploadAsync(listing.ListingId);
        var other = await DraftAsync();
        var foreign = await UploadAsync(other.ListingId);
        foreach (var ids in new int[]?[] { null, Array.Empty<int>(), new[] { first.ListingImageId, first.ListingImageId }, new[] { foreign.ListingImageId }, new[] { -1 } })
        {
            Assert.Equal(ListingServiceStatus.ValidationFailed, (await service.SetDisplayOrderAsync(listing.ListingId, ids, Principal())).Status);
        }
        var second = await UploadAsync(listing.ListingId);
        Assert.Equal(ListingServiceStatus.ValidationFailed,
            (await service.SetDisplayOrderAsync(listing.ListingId, new[] { first.ListingImageId }, Principal())).Status);
        Assert.Equal(new[] { first.ListingImageId, second.ListingImageId },
            (await service.GetImagesAsync(listing.ListingId, Principal())).Value!.Select(image => image.ListingImageId));
    }

    /// <summary>
    /// Verifies deletion cleans up only trusted metadata's blob and replaces the primary deterministically.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_RemovesMetadataAndBlobAndPromotesTheFirstRemainingImage()
    {
        var listing = await DraftAsync();
        var first = await UploadAsync(listing.ListingId);
        var second = await UploadAsync(listing.ListingId);
        var third = await UploadAsync(listing.ListingId);
        clock.Advance();

        var result = await service.DeleteAsync(listing.ListingId, first.ListingImageId, Principal());

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.MetadataRemoved);
        Assert.True(result.Value.BlobRemoved);
        Assert.Equal(first.BlobName, Assert.Single(storage.DeleteNames));
        var images = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!;
        Assert.Equal(new[] { second.ListingImageId, third.ListingImageId }, images.Select(image => image.ListingImageId));
        Assert.Equal(new[] { 0, 1 }, images.Select(image => image.DisplayOrder));
        Assert.True(images[0].IsPrimary);
        Assert.True(storage.Blobs.ContainsKey(second.BlobName));
        Assert.Equal(clock.GetUtcNow().UtcDateTime, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
    }

    /// <summary>
    /// Verifies storage cleanup retries transient failures and treats an already missing blob as complete.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteAsync_RetriesCleanupAndAcceptsMissingBlobs(bool transientFailure)
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        if (transientFailure)
        {
            storage.DeleteFailures = 1;
        }
        else
        {
            storage.Blobs.Remove(image.BlobName);
        }

        Assert.True((await service.DeleteAsync(listing.ListingId, image.ListingImageId, Principal())).IsSuccess);
        Assert.Equal(transientFailure ? 2 : 1, storage.DeleteNames.Count);
        Assert.Empty(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies persistent storage failures report metadata removal and leave an explicitly logged orphan for reconciliation.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_ReportsCleanupPendingWithoutRetainingBrokenMetadata()
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        storage.DeleteFailures = 10;

        var result = await service.DeleteAsync(listing.ListingId, image.ListingImageId, Principal());

        Assert.Equal(ListingServiceStatus.CleanupPending, result.Status);
        Assert.True(result.Value!.MetadataRemoved);
        Assert.False(result.Value.BlobRemoved);
        Assert.Equal(2, storage.DeleteNames.Count);
        Assert.Empty(await context.ListingImages.ToListAsync());
        Assert.True(storage.Blobs.ContainsKey(image.BlobName));
        Assert.Contains(logger.Messages, message => message.Contains(image.BlobName, StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies a failed metadata deletion rolls back primary/order changes and never deletes physical bytes.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_DoesNotDeleteBlobWhenSqlRollsBack()
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        await UploadAsync(listing.ListingId);
        await using var database = TestContext(new SaveFault(2));

        var result = await Service(database).DeleteAsync(listing.ListingId, image.ListingImageId, Principal());

        Assert.Equal(ListingServiceStatus.PersistenceFailed, result.Status);
        Assert.Empty(storage.DeleteNames);
        var images = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!;
        Assert.Equal(2, images.Count);
        Assert.Equal(image.ListingImageId, Assert.Single(images, item => item.IsPrimary).ListingImageId);
    }

    /// <summary>
    /// Verifies failed SQL inserts compensate uploaded blobs and do not leak tracked metadata into the caller.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadAsync_CompensatesDatabaseFailures(bool cleanupFails)
    {
        var listing = await DraftAsync();
        await using var database = TestContext(new SaveFault(1));
        storage.DeleteFailures = cleanupFails ? 10 : 0;
        await using var input = ImageStream();

        var result = await Service(database).UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.Equal(cleanupFails ? ListingServiceStatus.CleanupPending : ListingServiceStatus.PersistenceFailed, result.Status);
        Assert.Empty(await context.ListingImages.ToListAsync());
        Assert.Equal(cleanupFails ? 1 : 0, storage.Blobs.Count);
        Assert.Equal(cleanupFails ? 2 : 1, storage.DeleteNames.Count);
        Assert.False(database.ChangeTracker.HasChanges());
        await database.SaveChangesAsync();
        Assert.Empty(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies a successful commit followed by a lost acknowledgement does not trigger destructive compensation.
    /// </summary>
    [Fact]
    public async Task UploadAsync_VerifiesAmbiguousCommitsBeforeDeletingBlobs()
    {
        var listing = await DraftAsync();
        await using var database = TestContext(new CommitFault());
        await using var input = ImageStream();

        var result = await Service(database).UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.True(result.IsSuccess);
        Assert.Single(await context.ListingImages.ToListAsync());
        Assert.Empty(storage.DeleteNames);
        Assert.True(storage.Blobs.ContainsKey(result.Value!.BlobName));
    }

    /// <summary>
    /// Verifies an uncertain deletion commit is reconciled before the now-unreferenced blob is cleaned up.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_VerifiesAmbiguousCommitsBeforeCleanup()
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        await using var database = TestContext(new CommitFault());

        var result = await Service(database).DeleteAsync(listing.ListingId, image.ListingImageId, Principal());

        Assert.True(result.IsSuccess);
        Assert.Empty(await context.ListingImages.ToListAsync());
        Assert.Equal(image.BlobName, Assert.Single(storage.DeleteNames));
    }

    /// <summary>
    /// Verifies SQL execution retries never replay uploads and reuse the same logical image identity.
    /// </summary>
    [Fact]
    public async Task UploadAsync_RetriesSqlWithoutReuploadingBytes()
    {
        var listing = await DraftAsync();
        var fault = new SaveFault(1, new TimeoutException("Synthetic transient failure"));
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryStrategy(dependencies)))
            .AddInterceptors(fault).Options;
        await using var database = new ListingTestDbContext(options);
        await using var input = ImageStream();

        var result = await Service(database).UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.True(result.IsSuccess);
        Assert.Equal(1, storage.Uploads);
        Assert.Single(await context.ListingImages.ToListAsync());
        Assert.Empty(storage.DeleteNames);
    }

    /// <summary>
    /// Verifies provider retries after a successful commit neither duplicate metadata nor lose blob cleanup.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageOperations_RecoverWhenCommitAcknowledgementIsRetried(bool delete)
    {
        var listing = await DraftAsync();
        var image = delete ? await UploadAsync(listing.ListingId) : null;
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryStrategy(dependencies)))
            .AddInterceptors(new CommitFault(transient: true)).Options;
        await using var database = new ListingTestDbContext(options);
        var retried = Service(database);
        if (delete)
        {
            Assert.True((await retried.DeleteAsync(listing.ListingId, image!.ListingImageId, Principal())).IsSuccess);
            Assert.Empty(await context.ListingImages.ToListAsync());
            Assert.Single(storage.DeleteNames);
        }
        else
        {
            await using var input = ImageStream();
            Assert.True((await retried.UploadAsync(listing.ListingId, Principal(), input, "image/png")).IsSuccess);
            Assert.Single(await context.ListingImages.ToListAsync());
            Assert.Empty(storage.DeleteNames);
        }
        Assert.Equal(1, storage.Uploads);
    }

    /// <summary>
    /// Verifies uploads remain untouched when database verification is unavailable after a failed write.
    /// </summary>
    [Fact]
    public async Task UploadAsync_RefusesCleanupWhenSqlOutcomeCannotBeVerified()
    {
        var listing = await DraftAsync();
        var fault = new SaveFault(1);
        await using var database = TestContext(fault, new VerificationFault(fault));
        await using var input = ImageStream();

        var result = await Service(database).UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.Equal(ListingServiceStatus.ReconciliationRequired, result.Status);
        Assert.Empty(storage.DeleteNames);
        Assert.Single(storage.Blobs);
        Assert.Contains(logger.Messages, message => message.Contains("UnverifiedDatabaseOutcome", StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies cancellation after upload still cleans up using a separate noncancelled recovery token.
    /// </summary>
    [Fact]
    public async Task UploadAsync_CompensatesCancelledMetadataWrites()
    {
        var listing = await DraftAsync();
        await using var database = TestContext(new SaveFault(1, new OperationCanceledException()));
        await using var input = ImageStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service(database).UploadAsync(listing.ListingId, Principal(), input, "image/png"));

        Assert.Empty(storage.Blobs);
        Assert.Single(storage.DeleteNames);
        Assert.Empty(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies ownership/state is rechecked after a slow upload and failed association compensates the new blob.
    /// </summary>
    [Fact]
    public async Task UploadAsync_RechecksListingStateAfterStorage()
    {
        var listing = await DraftAsync();
        storage.AfterUpload = async () => { await context.Listings.Where(item => item.ListingId == listing.ListingId).ExecuteDeleteAsync(); };
        await using var input = ImageStream();

        var result = await service.UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.Equal(ListingServiceStatus.NotFound, result.Status);
        Assert.Empty(storage.Blobs);
        Assert.Empty(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies a misbehaving storage response cannot cause cleanup of another listing's already referenced blob.
    /// </summary>
    [Fact]
    public async Task UploadAsync_NeverCompensatesAnotherListingsBlob()
    {
        var other = await DraftAsync();
        var protectedImage = await UploadAsync(other.ListingId);
        var listing = await DraftAsync();
        storage.ReuseBlobName = protectedImage.BlobName;
        await using var input = ImageStream();

        var result = await service.UploadAsync(listing.ListingId, Principal(), input, "image/png");

        Assert.Equal(ListingServiceStatus.Conflict, result.Status);
        Assert.Empty(storage.DeleteNames);
        Assert.True(storage.Blobs.ContainsKey(protectedImage.BlobName));
        Assert.Single(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies mismatched containers cannot delete a same-named blob from the currently configured container.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_RejectsMismatchedStoredContainers()
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        await context.ListingImages.Where(item => item.ListingImageId == image.ListingImageId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ContainerName, "old-container"));

        var result = await service.DeleteAsync(listing.ListingId, image.ListingImageId, Principal());

        Assert.Equal(ListingServiceStatus.InvalidState, result.Status);
        Assert.Empty(storage.DeleteNames);
        Assert.Single(await context.ListingImages.ToListAsync());
    }

    /// <summary>
    /// Verifies the last valid image cannot be removed from published or unavailable listings.
    /// </summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task DeleteAsync_PreservesPublicationRequirements(ListingStatus status)
    {
        var listing = await PublishedAsync();
        if (status == ListingStatus.Unavailable)
        {
            await context.Listings.Where(item => item.ListingId == listing.ListingId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, status));
        }
        var image = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!.Single();
        var before = (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc;

        var rejected = await service.DeleteAsync(listing.ListingId, image.ListingImageId, Principal());

        Assert.Equal(ListingServiceStatus.ValidationFailed, rejected.Status);
        Assert.Empty(storage.DeleteNames);
        Assert.Equal(before, (await context.Listings.AsNoTracking().SingleAsync()).UpdatedAtUtc);
        var second = await UploadAsync(listing.ListingId);
        Assert.True((await service.DeleteAsync(listing.ListingId, image.ListingImageId, Principal())).IsSuccess);
        Assert.Equal(second.ListingImageId, (await service.GetImagesAsync(listing.ListingId, Principal())).Value!.Single().ListingImageId);
        var stored = await context.Listings.AsNoTracking().SingleAsync();
        Assert.Equal(status, stored.Status);
        Assert.Equal(listing.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(listing.PublishedAtUtc, stored.PublishedAtUtc);
    }

    /// <summary>
    /// Verifies an invalid leftover metadata row cannot be used to bypass the publication requirement.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_RequiresRemainingValidMetadata()
    {
        var listing = await PublishedAsync();
        var image = (await service.GetImagesAsync(listing.ListingId, Principal())).Value!.Single();
        context.ListingImages.Add(new ListingImage
        {
            ListingId = listing.ListingId, ContainerName = "listing-images", BlobName = "empty-invalid",
            ContentType = "image/png", SizeBytes = 0, CreatedAtUtc = clock.GetUtcNow().UtcDateTime
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        Assert.Equal(ListingServiceStatus.ValidationFailed, (await service.DeleteAsync(listing.ListingId, image.ListingImageId, Principal())).Status);
        Assert.Empty(storage.DeleteNames);
    }

    /// <summary>
    /// Verifies pending image changes cannot be silently discarded or bypass publication checks.
    /// </summary>
    [Fact]
    public async Task ImageOperations_ProtectPendingCallerState()
    {
        var listing = await DraftAsync();
        var image = await UploadAsync(listing.ListingId);
        var tracked = await context.ListingImages.SingleAsync();
        tracked.AltText = "Unsaved";
        var uploads = storage.Uploads;
        Assert.Equal(ListingServiceStatus.Conflict, await InvokeAsync("Upload", listing.ListingId, image.ListingImageId, Principal()));
        Assert.Equal(ListingServiceStatus.Conflict, await InvokeAsync("Primary", listing.ListingId, image.ListingImageId, Principal()));
        Assert.Equal(ListingServiceStatus.ValidationFailed, (await new ListingService(context, clock).PublishAsync(listing.ListingId, Principal())).Status);
        Assert.Equal(uploads, storage.Uploads);
        Assert.Equal(EntityState.Modified, context.Entry(tracked).State);
        Assert.Null((await context.ListingImages.AsNoTracking().SingleAsync()).AltText);
    }

    /// <summary>
    /// Creates an owned draft through the existing listing service without leaking tracked fixture state.
    /// </summary>
    private async Task<Listing> DraftAsync()
    {
        var result = await new ListingService(context, clock).CreateDraftAsync(Principal());
        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Uploads a synthetic image through the new service and returns its detached metadata.
    /// </summary>
    private async Task<ListingImage> UploadAsync(int listingId)
    {
        await using var input = ImageStream();
        var result = await service.UploadAsync(listingId, Principal(), input, "image/png", "camera.png");
        Assert.True(result.IsSuccess, string.Join("; ", result.Errors.Select(error => error.Message)));
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Publishes a complete fixture using image and listing service APIs against private test storage.
    /// </summary>
    private async Task<Listing> PublishedAsync()
    {
        var listing = await DraftAsync();
        var listings = new ListingService(context, clock);
        Assert.True((await listings.UpdateAsync(listing.ListingId, Principal(), new ListingUpdate
        {
            Title = "Camera", Description = "Camera and lens", Category = ListingCategory.Electronics,
            Condition = ItemCondition.Good, DailyPriceCents = 1200, PickupArea = "Vancouver",
            AvailabilityWindows = new[] { new ListingAvailabilityPeriod(new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 1)) }
        })).IsSuccess);
        await UploadAsync(listing.ListingId);
        var result = await listings.PublishAsync(listing.ListingId, Principal());
        Assert.True(result.IsSuccess);
        context.ChangeTracker.Clear();
        return result.Value!;
    }

    /// <summary>
    /// Constructs an isolated relational context with optional failure injection.
    /// </summary>
    private ListingTestDbContext TestContext(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).AddInterceptors(interceptors).Options);

    /// <summary>
    /// Reuses the fake storage and clock with a selected context.
    /// </summary>
    private ListingImageService Service(ApplicationDbContext database) => new(database, storage, clock,
        Options.Create(new BlobImageStorageOptions()), logger);

    /// <summary>
    /// Invokes a selected operation for shared authorization tests.
    /// </summary>
    private async Task<ListingServiceStatus> InvokeAsync(string operation, int listingId, int imageId, ClaimsPrincipal? user)
    {
        await using var input = ImageStream();
        return operation switch
        {
            "Upload" => (await service.UploadAsync(listingId, user, input, "image/png")).Status,
            "Delete" => (await service.DeleteAsync(listingId, imageId, user)).Status,
            "Primary" => (await service.SetPrimaryAsync(listingId, imageId, user)).Status,
            "Order" => (await service.SetDisplayOrderAsync(listingId, new[] { imageId }, user)).Status,
            _ => (await service.GetImagesAsync(listingId, user)).Status
        };
    }

    /// <summary>
    /// Produces a trusted synthetic Identity principal.
    /// </summary>
    private static ClaimsPrincipal Principal(string ownerId = "owner") =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, ownerId) }, "TestIdentity"));

    /// <summary>
    /// Produces synthetic PNG signature bytes without accessing disk or Azure.
    /// </summary>
    private static MemoryStream ImageStream() => new(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a });

    /// <summary>
    /// Stores image bytes in memory and exposes controllable upload/delete failures.
    /// </summary>
    private sealed class FakeStorage : IBlobImageStorageService
    {
        public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);
        public List<string> DeleteNames { get; } = new();
        public int Uploads { get; private set; }
        public int DeleteFailures { get; set; }
        public Exception? UploadFailure { get; set; }
        public Func<Task>? AfterUpload { get; set; }
        public string? ReuseBlobName { get; set; }

        /// <summary>
        /// Copies bytes into private test state, optionally failing or invoking a concurrent listing change.
        /// </summary>
        public async Task<StoredBlobImage> UploadAsync(Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uploads++;
            if (UploadFailure is not null)
            {
                throw UploadFailure;
            }
            await using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            var name = ReuseBlobName ?? $"images/{Guid.NewGuid():N}.png";
            Blobs.TryAdd(name, copy.ToArray());
            if (AfterUpload is not null)
            {
                await AfterUpload();
            }
            return new StoredBlobImage("listing-images", name, "image/png", copy.Length);
        }

        /// <summary>
        /// Opens an in-memory download if needed by a future orchestration test.
        /// </summary>
        public Task<BlobImageDownload> DownloadAsync(string blobName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BlobImageDownload(new MemoryStream(Blobs[blobName]), "image/png", Blobs[blobName].Length));

        /// <summary>
        /// Checks in-memory blob existence without any network dependency.
        /// </summary>
        public Task<bool> ExistsAsync(string blobName, CancellationToken cancellationToken = default) => Task.FromResult(Blobs.ContainsKey(blobName));

        /// <summary>
        /// Deletes only the selected in-memory blob with cancellation and injected transient failures.
        /// </summary>
        public Task<bool> DeleteAsync(string blobName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteNames.Add(blobName);
            if (DeleteFailures-- > 0)
            {
                throw new BlobImageStorageException(BlobImageStorageFailure.Unavailable, "Synthetic cleanup failure");
            }
            return Task.FromResult(Blobs.Remove(blobName));
        }
    }

    /// <summary>
    /// Fails once after the selected save has executed but before its transaction commits.
    /// </summary>
    private sealed class SaveFault : SaveChangesInterceptor
    {
        private readonly int failAt;
        private readonly Exception failure;
        private int saves;
        public bool Failed { get; private set; }

        /// <summary>
        /// Selects a save number and optional transient/cancellation failure.
        /// </summary>
        public SaveFault(int failAt, Exception? failure = null)
        {
            this.failAt = failAt;
            this.failure = failure ?? new InvalidOperationException("Synthetic SQL failure containing secret diagnostics");
        }

        /// <summary>
        /// Injects one failure after SQL has run to test transaction rollback and clean retry state.
        /// </summary>
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (++saves == failAt)
            {
                Failed = true;
                throw failure;
            }
            return new ValueTask<int>(result);
        }
    }

    /// <summary>
    /// Simulates a lost acknowledgement after the database has committed successfully.
    /// </summary>
    private sealed class CommitFault : DbTransactionInterceptor
    {
        private bool failed;
        private readonly bool transient;

        /// <summary>
        /// Chooses whether the synthetic acknowledgement failure should trigger the provider retry strategy.
        /// </summary>
        public CommitFault(bool transient = false) => this.transient = transient;

        /// <summary>
        /// Throws only after the first actual commit, leaving verification transactions available.
        /// </summary>
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!failed)
            {
                failed = true;
                throw transient ? new TimeoutException("Synthetic lost commit acknowledgement")
                    : new InvalidOperationException("Synthetic lost commit acknowledgement");
            }
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Prevents reference verification only after a save failure to test conservative compensation.
    /// </summary>
    private sealed class VerificationFault : DbCommandInterceptor
    {
        private readonly SaveFault fault;

        /// <summary>
        /// Observes the write fault without changing the initial metadata queries.
        /// </summary>
        public VerificationFault(SaveFault fault) => this.fault = fault;

        /// <summary>
        /// Rejects later image reads so cleanup cannot assume that no metadata exists.
        /// </summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (fault.Failed && command.CommandText.Contains("ListingImages", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Synthetic verification outage");
            }
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }

    /// <summary>
    /// Retries a single synthetic transient SQL failure with no delay.
    /// </summary>
    private sealed class RetryStrategy : ExecutionStrategy
    {
        /// <summary>
        /// Configures one retry for this isolated relational provider.
        /// </summary>
        public RetryStrategy(ExecutionStrategyDependencies dependencies) : base(dependencies, 1, TimeSpan.Zero)
        {
        }

        /// <summary>
        /// Retries only deliberately injected timeout exceptions.
        /// </summary>
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    /// <summary>
    /// Captures safe operational messages for compensation and reconciliation assertions.
    /// </summary>
    private sealed class TestLogger : ILogger<ListingImageService>
    {
        public List<string> Messages { get; } = new();

        /// <summary>
        /// Leaves scopes unused in these isolated tests.
        /// </summary>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <summary>
        /// Enables all test log messages.
        /// </summary>
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <summary>
        /// Captures formatted text without printing credentials or exception objects.
        /// </summary>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    /// <summary>
    /// Supplies deterministic UTC timestamps without depending on wall-clock execution time.
    /// </summary>
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

        /// <summary>
        /// Retrieves the controlled UTC instant.
        /// </summary>
        public override DateTimeOffset GetUtcNow() => now;

        /// <summary>
        /// Advances time for timestamp preservation assertions.
        /// </summary>
        public void Advance() => now = now.AddMinutes(1);
    }
}
