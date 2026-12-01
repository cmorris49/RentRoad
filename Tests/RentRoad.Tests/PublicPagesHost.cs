using RentRoad.Localization;
using RentRoad.Middleware;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentRoad.Controllers;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Email;
using RentRoad.Services.Recommendations;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Hosts compiled Razor pages on loopback with private SQLite, ephemeral keys, and a storage stub; Program and Azure configuration are never used.
/// </summary>
public sealed class PublicPagesHost : IAsyncLifetime
{
    /// <summary>Allows a test to replace isolated dependencies before startup, without loading application secrets.</summary>
    public Action<IServiceCollection>? ConfigureServices { private get; init; }

    /// <summary>Registers isolated diagnostic endpoints for UI middleware verification.</summary>
    public Action<WebApplication>? ConfigureApplication { private get; init; }

    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    public WebApplication Application { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;

    /// <summary>
    /// Starts MVC using the production controllers, views, and listing queries with exclusively isolated dependencies.
    /// </summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var root = FindProjectRoot();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(HomeController).Assembly.GetName().Name,
            ContentRootPath = root,
            EnvironmentName = "Testing"
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0").UseStaticWebAssets();
        builder.Services.AddScoped<ApplicationDbContext>(_ => new ListingTestDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options));
        builder.Services.AddDefaultIdentity<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(HomeController).Assembly).AddRentRoadLocalization();
        builder.Services.AddRazorPages();
        RentRoad.Services.Accounts.AccountUiExtensions.AddRentRoadAccountUi(builder.Services);
        builder.Services.AddRateLimiter(_ => { });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<IListingService, ListingService>();
        builder.Services.AddScoped<RentRoad.Services.Messaging.IMessagingService, RentRoad.Services.Messaging.MessagingService>();
        builder.Services.AddScoped<IListingImageService, ListingImageServiceStub>();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<ListingEditorSessions>();
        builder.Services.AddScoped<ListingEditorService>();
        builder.Services.AddRentRoadEmail(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        builder.Services.AddListingRecommendations(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        ConfigureServices?.Invoke(builder.Services);
        Application = builder.Build();
        Application.UseStaticFiles();
        Application.UseRentRoadNotFoundPages();
        Application.UseRouting();
        Application.UseRequestLocalization();
        Application.UseAuthentication();
        Application.Use(UseSyntheticOwnerAsync);
        Application.UseRateLimiter();
        Application.UseAuthorization();
        Application.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        Application.MapRazorPages();
        ConfigureApplication?.Invoke(Application);
        await SeedPrivateDatabaseAsync();
        await Application.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(Application.Urls.Single()) };
    }

    /// <summary>
    /// Releases the loopback host, HTTP client, in-memory database, and ephemeral security services.
    /// </summary>
    public async Task DisposeAsync()
    {
        Client.Dispose();
        await Application.DisposeAsync();
        await connection.DisposeAsync();
    }

    /// <summary>
    /// Provides a synthetic principal exclusively inside this test host so owner call-to-action visibility can be rendered without a login.
    /// </summary>
    private static Task UseSyntheticOwnerAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Headers["X-Test-Owner"] == "true" || context.Request.Headers["X-Test-Renter"] == "true")
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, context.Request.Headers["X-Test-Renter"] == "true" ? "test-renter" : "test-owner"), new Claim(ClaimTypes.Name, "Test User")
            }, IdentityConstants.ApplicationScheme));
        }
        return next(context);
    }

    /// <summary>
    /// Finds the source root for static assets without loading the production application entry point.
    /// </summary>
    private static string FindProjectRoot()
    {
        var currentDirectory = Directory.GetCurrentDirectory();
        var directory = new DirectoryInfo(File.Exists(Path.Combine(currentDirectory, "RentRoad.csproj"))
            ? currentDirectory : AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RentRoad.csproj")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("RentRoad source root was not found.");
    }

    /// <summary>
    /// Creates synthetic relational fixtures in this host's private database only, including a legacy missing-photo case.
    /// </summary>
    private async Task SeedPrivateDatabaseAsync()
    {
        using var scope = Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await database.Database.EnsureCreatedAsync();
        database.Users.Add(new ApplicationUser { Id = "test-owner", DisplayName = "Test Owner", Email = "private-email@example.test" });
        var titles = new[] { "Camera <b>one</b>", "Camera two", "Camera three", "Drill", "Private draft", "Private archived", "Private unavailable" };
        for (var index = 0; index < titles.Length; index++)
        {
            var listing = new Listing
            {
                OwnerId = "test-owner", Title = titles[index], Description = "camera & lens equipment",
                Category = index == 3 ? ListingCategory.Tools : ListingCategory.Cameras,
                Condition = index == 3 ? ItemCondition.LikeNew : ItemCondition.Good,
                PickupArea = "Vancouver & Kitsilano", DailyPriceCents = index == 0 ? 1499 : index == 1 ? 2599 : 3999,
                Status = index < 4 ? ListingStatus.Published : index == 4 ? ListingStatus.Draft : index == 5 ? ListingStatus.Archived : ListingStatus.Unavailable,
                CreatedAtUtc = DateTime.UnixEpoch.AddDays(index), UpdatedAtUtc = DateTime.UnixEpoch.AddDays(index),
                PublishedAtUtc = index < 4 ? DateTime.UnixEpoch.AddDays(index) : null
            };
            if (index != 2)
            {
                listing.Images.Add(new ListingImage
                {
                    ContainerName = "private-container", BlobName = $"private-blob-{index}", OriginalFileName = "private-original.jpg",
                    ContentType = "image/jpeg", SizeBytes = 20, IsPrimary = true, CreatedAtUtc = DateTime.UnixEpoch,
                    AltText = $"Photo of {titles[index]}"
                });
            }
            listing.AvailabilityWindows.Add(new AvailabilityWindow { StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2027, 1, 1) });
            database.Listings.Add(listing);
        }
        await database.SaveChangesAsync();
    }
}
