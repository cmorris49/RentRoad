using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Recommendations;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Shares private test and browser fixtures without production startup, secrets or Azure services.</summary>
public static class RecommendationWorkflowFixture
{
    /// <summary>Enables only the recommendation feature against file-isolated SQLite and disables maintenance races.</summary>
    public static PublicPagesHost Host(InMemoryListingImageStorage storage)
    {
        return new PublicPagesHost
        {
            ConfigureServices = services =>
            {
                services.AddScoped<ApplicationDbContext>(_ =>
                {
                    var connection = new Microsoft.Data.Sqlite.SqliteConnection(storage.ConnectionString);
                    connection.Open();
                    connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
                    return new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection,
                        contextOwnsConnection: true).Options);
                });
                services.AddSingleton<Microsoft.Extensions.Options.IOptions<RentRoad.Services.Storage.BlobImageStorageOptions>>(
                    Options.Create(new RentRoad.Services.Storage.BlobImageStorageOptions()));
                services.AddSingleton<RentRoad.Services.Storage.IBlobImageStorageService>(storage);
                services.AddScoped<RentRoad.Services.Listings.IListingImageService, RentRoad.Services.Listings.ListingImageService>();
                services.AddMessagingRealtime();
                services.Configure<RecommendationOptions>(options => options.Enabled = true);
                var worker = services.Single(item => item.ImplementationType?.Name == "RecommendationRetentionWorker");
                services.Remove(worker);
            },
            ConfigureApplication = app =>
            {
                app.MapGet("/__task14/count", async (ApplicationDbContext db) => await db.UserActivities.CountAsync());
                app.MapGet("/__task14/sign-in/{persona}", async (string persona, UserManager<ApplicationUser> users,
                    SignInManager<ApplicationUser> signIn) =>
                {
                    if (persona is not ("owner" or "renter"))
                    {
                        return Results.NotFound();
                    }

                    var user = await users.FindByIdAsync(persona == "owner" ? "test-owner" : "test-renter");
                    await signIn.SignInAsync(user!, isPersistent: false);
                    return Results.LocalRedirect("/");
                });
                app.MapGet("/__task14/sign-out", async (SignInManager<ApplicationUser> signIn) =>
                {
                    await signIn.SignOutAsync();
                    return Results.LocalRedirect("/");
                });
            }
        };
    }

    /// <summary>Creates eligible public categories owned by another synthetic account with stable latest-first fallback.</summary>
    public static async Task SeedAsync(PublicPagesHost host, InMemoryListingImageStorage storage)
    {
        using var scope = host.Application.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        foreach (var image in await db.ListingImages.ToArrayAsync())
        {
            image.ContainerName = "listing-images";
            image.ContentType = "image/png";
            image.SizeBytes = InMemoryListingImageStorage.Png.Length;
            storage.Seed(image.BlobName);
        }

        var owner = await db.Users.SingleAsync(item => item.Id == "test-owner");
        owner.UserName = "task14-owner";
        owner.SecurityStamp = Guid.NewGuid().ToString();
        db.Users.Add(new() {Id = "test-renter", UserName = "task14-renter", SecurityStamp = Guid.NewGuid().ToString(),
            DisplayName = "Synthetic renter"});
        var now = DateTime.UtcNow;
        foreach (var category in Enum.GetValues<ListingCategory>())
        {
            for (var index = 0; index < 4; index++)
            {
                var listing = new Listing() {OwnerId = "test-renter", Title = $"{category} synthetic {index}", Category = category,
                    Condition = ItemCondition.Good, DailyPriceCents = 1000, PickupArea = "Vancouver", Description = "Synthetic item",
                    Status = ListingStatus.Published, CreatedAtUtc = now.AddMinutes((int)category * -10 - index),
                    PublishedAtUtc = now.AddMinutes((int)category * -10 - index)};
                var blob = $"task14-{category}-{index}.png";
                storage.Seed(blob);
                listing.Images.Add(new() {ContainerName = "listing-images", BlobName = blob, ContentType = "image/png",
                    SizeBytes = InMemoryListingImageStorage.Png.Length, IsPrimary = true, CreatedAtUtc = now});
                db.Listings.Add(listing);
            }
        }
        await db.SaveChangesAsync();
    }
}
