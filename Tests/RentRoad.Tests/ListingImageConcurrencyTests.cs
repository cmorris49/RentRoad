using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises competing service requests on separate private SQLite connections, without claiming SQL Server lock parity.
/// </summary>
public sealed class ListingImageConcurrencyTests
{
    /// <summary>
    /// Prevents two simultaneous last-slot uploads from committing more than eight image records.
    /// </summary>
    /// <returns>Completion of the separate-connection capacity assertions.</returns>
    [Fact]
    public async Task ConcurrentUploads_CannotExceedEightImages()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rentroad-image-cap-{Guid.NewGuid():N}.db");
        try
        {
            await using var seed = await PrivateDatabase.OpenAsync(path);
            var listingId = await SeedAsync(seed.Context, 7);
            await using var first = await PrivateDatabase.OpenAsync(path);
            await using var second = await PrivateDatabase.OpenAsync(path);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var one = Task.Run(async () =>
            {
                await gate.Task;
                await using var input = new MemoryStream([1]);
                return await Service(first.Context).UploadAsync(listingId, Principal(), input, "image/png");
            });
            var two = Task.Run(async () =>
            {
                await gate.Task;
                await using var input = new MemoryStream([1]);
                return await Service(second.Context).UploadAsync(listingId, Principal(), input, "image/png");
            });
            gate.SetResult(true);
            var outcomes = await Task.WhenAll(one, two);
            Assert.Single(outcomes, result => result.IsSuccess);
            Assert.Equal(8, await seed.Context.ListingImages.AsNoTracking().CountAsync());
        }
        finally
        {
            RemoveDatabase(path);
        }
    }

    /// <summary>
    /// Verifies competing primary selections preserve the filtered unique constraint and leave one selected image.
    /// </summary>
    [Fact]
    public async Task ConcurrentPrimaryChanges_KeepExactlyOnePrimary()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rentroad-image-primary-{Guid.NewGuid():N}.db");
        try
        {
            await using var seed = await PrivateDatabase.OpenAsync(path);
            var listingId = await SeedAsync(seed.Context, 3);
            var ids = await seed.Context.ListingImages.OrderBy(image => image.ListingImageId).Select(image => image.ListingImageId).ToArrayAsync();
            await using var first = await PrivateDatabase.OpenAsync(path);
            await using var second = await PrivateDatabase.OpenAsync(path);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var one = Task.Run(async () =>
            {
                await gate.Task;
                return await Service(first.Context).SetPrimaryAsync(listingId, ids[1], Principal());
            });
            var two = Task.Run(async () =>
            {
                await gate.Task;
                return await Service(second.Context).SetPrimaryAsync(listingId, ids[2], Principal());
            });
            gate.SetResult(true);

            var outcomes = await Task.WhenAll(one, two);

            Assert.Contains(outcomes, result => result.IsSuccess);
            Assert.All(outcomes, result => Assert.True(result.IsSuccess || result.Status == ListingServiceStatus.PersistenceFailed));
            var images = await seed.Context.ListingImages.AsNoTracking().ToListAsync();
            var primary = Assert.Single(images, image => image.IsPrimary);
            Assert.Contains(primary.ListingImageId, ids.Skip(1));
            Assert.Equal(3, images.Count);
        }
        finally
        {
            RemoveDatabase(path);
        }
    }

    /// <summary>
    /// Verifies publication and last-image deletion cannot jointly commit a published listing without images.
    /// </summary>
    [Fact]
    public async Task ConcurrentPublicationAndDeletion_PreservePublicationInvariant()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rentroad-image-publication-{Guid.NewGuid():N}.db");
        try
        {
            await using var seed = await PrivateDatabase.OpenAsync(path);
            var listingId = await SeedAsync(seed.Context, 1);
            var imageId = await seed.Context.ListingImages.Select(image => image.ListingImageId).SingleAsync();
            await using var publication = await PrivateDatabase.OpenAsync(path);
            await using var deletion = await PrivateDatabase.OpenAsync(path);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publish = Task.Run(async () =>
            {
                await gate.Task;
                return await new ListingService(publication.Context, TimeProvider.System).PublishAsync(listingId, Principal());
            });
            var remove = Task.Run(async () =>
            {
                await gate.Task;
                return await Service(deletion.Context).DeleteAsync(listingId, imageId, Principal());
            });
            gate.SetResult(true);

            await Task.WhenAll(publish, remove);

            var published = await publish;
            var removed = await remove;
            var listing = await seed.Context.Listings.AsNoTracking().SingleAsync();
            var images = await seed.Context.ListingImages.AsNoTracking().ToListAsync();
            Assert.True(published.IsSuccess || removed.IsSuccess);
            Assert.False(published.IsSuccess && removed.IsSuccess);
            Assert.True(listing.Status != ListingStatus.Published || images.Any());
        }
        finally
        {
            RemoveDatabase(path);
        }
    }

    /// <summary>
    /// Creates complete synthetic listing metadata in a disposable test database only.
    /// </summary>
    private static async Task<int> SeedAsync(ListingTestDbContext database, int imageCount)
    {
        await database.Database.EnsureCreatedAsync();
        var now = DateTime.UtcNow;
        var listing = new Listing
        {
            Owner = new ApplicationUser { Id = "owner", DisplayName = "Owner" }, OwnerId = "owner",
            Title = "Camera", Description = "Camera with lens", Category = ListingCategory.Cameras,
            Condition = ItemCondition.Good, DailyPriceCents = 1200, PickupArea = "Vancouver", CreatedAtUtc = now, UpdatedAtUtc = now,
            AvailabilityWindows = new[] { new AvailabilityWindow { StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2027, 1, 1) } }
        };
        for (var index = 0; index < imageCount; index++)
        {
            listing.Images.Add(new ListingImage
            {
                ContainerName = "listing-images", BlobName = $"image-{index}.png", ContentType = "image/png",
                SizeBytes = 8, CreatedAtUtc = now, DisplayOrder = index, IsPrimary = index == 0
            });
        }
        database.Listings.Add(listing);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        return listing.ListingId;
    }

    /// <summary>
    /// Constructs image management with a storage substitute that cannot send network requests.
    /// </summary>
    private static ListingImageService Service(ApplicationDbContext database) => new(database, new NoNetworkStorage(), TimeProvider.System,
        Options.Create(new BlobImageStorageOptions()), NullLogger<ListingImageService>.Instance);

    /// <summary>
    /// Produces a trusted synthetic listing-owner principal.
    /// </summary>
    private static ClaimsPrincipal Principal() => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "owner") }, "TestIdentity"));

    /// <summary>
    /// Removes only the unique temporary database and its SQLite sidecar files after all connections close.
    /// </summary>
    private static void RemoveDatabase(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            File.Delete(path + suffix);
        }
    }

    /// <summary>
    /// Owns a separate SQLite connection with the application collation and no connection pooling.
    /// </summary>
    private sealed class PrivateDatabase : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        public ListingTestDbContext Context { get; }

        /// <summary>
        /// Associates the test-only context with its private disposable connection.
        /// </summary>
        private PrivateDatabase(SqliteConnection connection)
        {
            this.connection = connection;
            Context = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        }

        /// <summary>
        /// Opens a uniquely named test database without reading environment variables or secrets.
        /// </summary>
        public static async Task<PrivateDatabase> OpenAsync(string path)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, ForeignKeys = true, Pooling = false, DefaultTimeout = 5 }.ToString());
            await connection.OpenAsync();
            connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
            return new PrivateDatabase(connection);
        }

        /// <summary>
        /// Closes all resources before the unique test database is deleted.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// Allows idempotent simulated deletion and prohibits unused storage operations during concurrency tests.
    /// </summary>
    private sealed class NoNetworkStorage : IBlobImageStorageService
    {
        /// <summary>
        /// Returns unique synthetic storage metadata without a network request.
        /// </summary>
        public Task<StoredBlobImage> UploadAsync(Stream content, string contentType, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StoredBlobImage("listing-images", $"images/{Guid.NewGuid():N}.png", "image/png", 1));

        /// <summary>
        /// Prohibits downloads because these tests never retrieve image bytes.
        /// </summary>
        public Task<BlobImageDownload> DownloadAsync(string blobName, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        /// <summary>
        /// Reports synthetic bytes absent without invoking an Azure SDK client.
        /// </summary>
        public Task<bool> ExistsAsync(string blobName, CancellationToken cancellationToken = default) => Task.FromResult(false);

        /// <summary>
        /// Completes idempotent cleanup without contacting storage.
        /// </summary>
        public Task<bool> DeleteAsync(string blobName, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
