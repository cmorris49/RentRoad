using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Connects real rental/listing/image services and Razor to private SQLite, ephemeral Identity and a wholly in-memory Blob SDK.</summary>
public sealed class RentalWorkflowFixture : IAsyncLifetime
{
    private PublicPagesHost host = null!;
    private readonly ImageMvcBlobContainer blobs = new();
    private readonly bool browserControls;
    public WorkflowClock Clock { get; } = new();
    public WebApplication Application => host.Application;
    public Uri Address => host.Client.BaseAddress!;
    public static byte[] Photo => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jB1cAAAAASUVORK5CYII=");

    /// <summary>Enables optional synthetic browser role/clock controls only for the disposable visual harness.</summary>
    public RentalWorkflowFixture(bool browserControls = false) => this.browserControls = browserControls;

    /// <summary>Seeds only the private fixture with an owner, two renters, an unrelated owner and fully configured listing/image metadata.</summary>
    public async Task InitializeAsync()
    {
        var options = Options.Create(new BlobImageStorageOptions { ContainerName = "listing-images" });
        blobs.Blobs["private-blob-0"] = new(Photo, "image/png");
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddScoped<IRentalRequestService, RentalRequestService>();
            services.AddScoped<IRentalManagementReadService, RentalManagementReadService>();
            services.AddSingleton<IBlobImageStorageService>(new AzureBlobImageStorageService(blobs, options));
            services.AddSingleton(options);
            services.AddScoped<IListingImageService, ListingImageService>();
            services.AddSingleton<IStartupFilter>(new WorkflowIdentity(Clock, browserControls));
        } };
        await host.InitializeAsync();
        await WithDatabaseAsync(async database =>
        {
            database.Users.AddRange(new ApplicationUser { Id = "test-renter", DisplayName = "Renter A <public>" },
                new ApplicationUser { Id = "test-renter-b", DisplayName = "Renter B <public>" },
                new ApplicationUser { Id = "other-owner", DisplayName = "Unrelated owner" });
            var listing = await database.Listings.SingleAsync(row => row.ListingId == 1);
            listing.Title = "Workflow camera <kit>"; listing.DailyPriceCents = 2199; listing.Description = "A complete rental fixture.";
            var image = await database.ListingImages.SingleAsync(row => row.ListingId == 1);
            image.ContainerName = "listing-images"; image.ContentType = "image/png"; image.SizeBytes = Photo.Length;
            database.AvailabilityWindows.RemoveRange(database.AvailabilityWindows.Where(row => row.ListingId == 1));
            database.AvailabilityWindows.AddRange(new AvailabilityWindow { ListingId = 1, StartDate = new(2026, 12, 1), EndDate = new(2026, 12, 11) },
                new AvailabilityWindow { ListingId = 1, StartDate = new(2026, 12, 11), EndDate = new(2027, 1, 2) });
            database.AvailabilityBlocks.Add(new AvailabilityBlock { ListingId = 1, StartDate = new(2026, 12, 20), EndDate = new(2026, 12, 22), Reason = "Private fixture note" });
            await database.SaveChangesAsync();
        });
    }

    /// <summary>Runs a short sequential fixture operation with a fresh tracker and never reads deployment settings.</summary>
    public async Task WithDatabaseAsync(Func<ApplicationDbContext, Task> operation)
    {
        using var scope = Application.Services.CreateScope();
        await operation(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    /// <summary>Creates a separate cookie jar for one known fictional actor, preventing anti-forgery identity mixing.</summary>
    public HttpClient Client(string? actor = null)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = Address };
        if (actor is not null) client.DefaultRequestHeaders.Add("X-Workflow-Actor", actor);
        return client;
    }

    /// <summary>Releases the disposable host and its in-memory data.</summary>
    public Task DisposeAsync() => host.DisposeAsync();

    /// <summary>Provides a mutable deterministic UTC clock solely to isolated tests and their visual harness.</summary>
    public sealed class WorkflowClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        /// <summary>Returns the fixture's controlled instant.</summary>
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Supplies whitelisted fictional principals only in the test host, with optional browser controls isolated from production code.</summary>
    private sealed class WorkflowIdentity(WorkflowClock clock, bool browserControls) : IStartupFilter
    {
        /// <summary>Installs synthetic Identity before the host authentication middleware without altering production authentication.</summary>
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                var actor = context.Request.Headers["X-Workflow-Actor"].ToString();
                if (browserControls)
                {
                    var selected = context.Request.Query["testActor"].ToString();
                    if (!string.IsNullOrEmpty(selected)) context.Response.Cookies.Append("rr-workflow-actor", selected, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict });
                    actor = string.IsNullOrEmpty(selected) ? context.Request.Cookies["rr-workflow-actor"] ?? actor : selected;
                    if (DateOnly.TryParseExact(context.Request.Query["testDay"], "yyyy-MM-dd", out var day))
                        clock.Now = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                }
                var id = actor switch { "owner" => "test-owner", "a" => "test-renter", "b" => "test-renter-b", "other" => "other-owner", _ => null };
                if (id is not null) context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, id) }, IdentityConstants.ApplicationScheme));
                await continuation();
            });
            next(app);
        };
    }
}
