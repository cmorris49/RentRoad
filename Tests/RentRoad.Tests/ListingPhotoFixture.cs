using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Shares private visual fixtures without production startup, configuration, or external connections.
/// </summary>
public static class ListingPhotoFixture
{
    /// <summary>
    /// Registers real listing/image services using an entirely in-memory blob implementation.
    /// </summary>
    /// <param name="storage">The private storage adapter with controlled failures.</param>
    /// <returns>The isolated MVC host.</returns>
    public static PublicPagesHost Host(InMemoryListingImageStorage storage) => new()
    {
        ConfigureServices = services =>
        {
            services.AddScoped<ApplicationDbContext>(_ =>
            {
                var connection = new SqliteConnection(storage.ConnectionString);
                connection.Open();
                connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
                return new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseSqlite(connection, contextOwnsConnection: true).Options);
            });
            services.AddMessagingRealtime();
            services.AddSingleton<IOptions<BlobImageStorageOptions>>(Options.Create(new BlobImageStorageOptions()));
            services.AddSingleton<IBlobImageStorageService>(storage);
            services.AddScoped<IListingImageService, ListingImageService>();
            services.AddScoped<IRentalRequestService, RentalRequestService>();
            services.AddSingleton<TimeProvider>(new RentalAvailabilityClock());
        },
        ConfigureApplication = app =>
        {
            app.MapGet("/__task13d/fault", (int? failures, int? delay) =>
            {
                storage.Failures = failures ?? 0;
                storage.DelayMilliseconds = delay ?? 0;
                return "private fixture only";
            });
            app.MapGet("/__task13d/state", async (ApplicationDbContext database) => new
            {
                uploads = storage.Uploads,
                listings = await database.Listings.AsNoTracking().Select(listing => new {listing.ListingId, listing.Title, listing.Status}).ToArrayAsync(),
                images = await database.ListingImages.AsNoTracking().OrderBy(image => image.DisplayOrder)
                    .Select(image => new {image.ListingId, image.ListingImageId, image.DisplayOrder, image.IsPrimary, image.OriginalFileName, image.AltText}).ToArrayAsync()
            });
        }
    };

    /// <summary>
    /// Seeds one-, three- and eight-photo examples and availability spanning different calendar month lengths.
    /// </summary>
    /// <param name="host">The private test host.</param>
    /// <param name="storage">The in-memory storage adapter.</param>
    /// <returns>Completion of synthetic metadata insertion.</returns>
    public static async Task SeedAsync(PublicPagesHost host, InMemoryListingImageStorage storage)
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.Users.Add(new ApplicationUser {Id = "test-renter", DisplayName = "Synthetic renter"});
        var images = await database.ListingImages.ToArrayAsync();
        foreach (var image in images)
        {
            image.ContainerName = "listing-images";
            image.ContentType = "image/png";
            image.SizeBytes = InMemoryListingImageStorage.Png.Length;
            storage.Seed(image.BlobName);
        }
        foreach (var (listing, count) in new[] {(1, 2), (3, 8)})
        {
            for (var index = 0; index < count; index++)
            {
                var name = $"synthetic-{listing}-{index}.png";
                storage.Seed(name);
                database.ListingImages.Add(new() { ListingId = listing, ContainerName = "listing-images", BlobName = name,
                    ContentType = "image/png", SizeBytes = InMemoryListingImageStorage.Png.Length, DisplayOrder = listing == 1 ? index + 1 : index,
                    IsPrimary = listing == 3 && index == 0, CreatedAtUtc = DateTime.UnixEpoch, AltText = "Preserved historical photo description" });
            }
        }
        database.AvailabilityWindows.Add(new() {ListingId = 1, StartDate = new(2027,1,1), EndDate = new(2027,7,1)});
        await database.SaveChangesAsync();
    }
}
