using RentRoad.Localization;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentRoad.Controllers;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Renders real Details MVC responses from controlled public service results; no database is opened, created, or seeded.
/// </summary>
public sealed class ListingDetailsPageTests : IAsyncLifetime
{
    private readonly PublicListingServiceStub service = new();
    public WebApplication Application { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;

    /// <summary>
    /// Starts a private loopback MVC host with ephemeral security keys and service doubles instead of application startup or Azure configuration.
    /// </summary>
    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ListingsController).Assembly.GetName().Name,
            ContentRootPath = FindProjectRoot(), EnvironmentName = "Testing"
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0").UseStaticWebAssets();
        builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite("Data Source=:memory:")
            .AddInterceptors(new RejectDatabaseAccess()));
        builder.Services.AddDefaultIdentity<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        builder.Services.AddScoped<IUserStore<ApplicationUser>, NavigationUserStore>();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddScoped<RentRoad.Services.Messaging.IMessagingService, MessagingMvcStub>();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(ListingsController).Assembly).AddRentRoadLocalization();
        builder.Services.AddRazorPages();
        builder.Services.AddSingleton<RentRoad.Services.Recommendations.IListingRecommendationService, EmptyRecommendationServiceStub>();
        builder.Services.AddSingleton<IListingService>(service);
        builder.Services.AddScoped<IListingImageService, ListingImageServiceStub>();
        Application = builder.Build();
        Application.UseStaticFiles();
        Application.UseRouting();
        Application.UseRequestLocalization();
        Application.UseAuthentication();
        Application.Use(UseTestPrincipalAsync);
        Application.UseAuthorization();
        Application.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        Application.MapRazorPages();
        service.DetailsResult = ListingServiceResult<ListingDetails>.Success(PublicDetails());
        await Application.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(Application.Urls.Single()) };
    }

    /// <summary>Renders an empty Home collection without fabricating cards or requiring authentication.</summary>
    [Fact]
    public async Task Home_EmptyPopularSelectionRendersHelpfulBrowseLinkAsync()
    {
        var html = await Client.GetStringAsync("/");
        Assert.Contains("Recommended Listings", html);
        Assert.Contains("No published listings yet", html);
        Assert.Contains("Browse all listings", html);
        Assert.DoesNotContain("data-scroller-track", html);
        Assert.DoesNotContain("listing-card listing-card-link", html);
    }

    /// <summary>
    /// Disposes only the isolated HTTP client and MVC host.
    /// </summary>
    public async Task DisposeAsync()
    {
        Client.Dispose();
        await Application.DisposeAsync();
    }

    /// <summary>
    /// Verifies anonymous published details render CAD and all public item fields without trusting description or owner HTML.
    /// </summary>
    [Fact]
    public async Task PublishedDetails_RenderPublicInformationAndEscapedDescriptionAsync()
    {
        var html = await Client.GetStringAsync("/listings/17");
        Assert.Equal(17, service.DetailsId);
        Assert.Contains("Camera &lt;kit&gt;", html);
        Assert.Contains("Casey &lt;Owner&gt;", html);
        Assert.Contains("CA$19.99", html);
        Assert.Contains("Like new", html);
        Assert.Contains("Kitsilano, Vancouver", html);
        Assert.Contains(SharedResource.Get("ListingDetails.NoReviews"), html);
        Assert.Contains("First line.\n<script>unsafe()</script>\nLast line.", WebUtility.HtmlDecode(html));
        Assert.Contains("&lt;script&gt;unsafe()&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>unsafe()", html);
        Assert.Contains("href=\"/listings\"", html);
        foreach (var value in new[] { "private-container", "private-blob", "OriginalFileName", "PasswordHash", "OwnerId", "Reason" })
        {
            Assert.DoesNotContain(value, html);
        }
    }

    /// <summary>
    /// Verifies primary-first gallery presentation and configured ordering for remaining photos use secure image IDs only.
    /// </summary>
    [Fact]
    public async Task Gallery_UsesPrimaryThenConfiguredOrderAndAccessibleControlsAsync()
    {
        var html = await Client.GetStringAsync("/listings/17");
        var gallery = Regex.Match(html, "<div[^>]*data-listing-gallery.*?</section>", RegexOptions.Singleline).Value;
        var ids = Regex.Matches(gallery, "<img[^>]+src=\"/listings/17/images/([0-9]+)\"")
            .Select(match => int.Parse(match.Groups[1].Value)).ToArray();
        Assert.Equal(new[] { 9, 2, 8 }, ids);
        Assert.Contains("data-listing-gallery", gallery);
        Assert.Contains("data-gallery-stage", gallery);
        Assert.Equal(2, Regex.Matches(gallery, "<figure[^>]*hidden").Count);
        Assert.DoesNotContain("rr-gallery-primary", gallery);
        Assert.Contains("data-image-fallback", html);
        Assert.Contains("Photo unavailable", html);
        Assert.Contains("listing-gallery.js", html);
        Assert.Contains("listing-gallery.css", html);
    }

    /// <summary>
    /// Verifies an absent image collection provides a real fallback without empty image URLs or useless controls.
    /// </summary>
    [Fact]
    public async Task Gallery_HandlesNoImagesAsync()
    {
        service.DetailsResult = ListingServiceResult<ListingDetails>.Success(PublicDetails() with { Images = Array.Empty<ListingImageInfo>() });
        var html = await Client.GetStringAsync("/listings/17");
        Assert.Contains("No photos available", html);
        Assert.DoesNotContain("data-listing-image", html);
        Assert.DoesNotContain("data-gallery-controls", html);
    }

    /// <summary>
    /// Verifies a single image works without photo-selection controls or a primary flag.
    /// </summary>
    [Fact]
    public async Task Gallery_HandlesSingleImageWithoutPrimaryAsync()
    {
        service.DetailsResult = ListingServiceResult<ListingDetails>.Success(PublicDetails() with { Images = new[] { PublicDetails().Images[0] } });
        var html = await Client.GetStringAsync("/listings/17");
        Assert.Contains("src=\"/listings/17/images/8\"", html);
        Assert.DoesNotContain("data-gallery-controls", html);
    }

    /// <summary>
    /// Verifies raw owner windows remain separate from blocked dates and exclusive boundaries never become included dates.
    /// </summary>
    [Fact]
    public async Task Availability_ShowsIncludedDatesAndBlockedPeriodsSeparatelyAsync()
    {
        var html = WebUtility.HtmlDecode(await Client.GetStringAsync("/listings/17"));
        Assert.Contains("Available Dates", html);
        Assert.Contains("Dec 1, 2026", html);
        Assert.Contains("Dec 3, 2026 – Dec 4, 2026", html);
        Assert.DoesNotContain("Blocked / unavailable dates", html);
        Assert.DoesNotContain(">Dec 2, 2026<", html);
        Assert.DoesNotContain("type=\"date\"", html);
    }

    /// <summary>
    /// Verifies missing availability produces explanatory states without inferring new bookable dates.
    /// </summary>
    [Fact]
    public async Task Availability_HandlesEmptyCollectionsAsync()
    {
        service.DetailsResult = ListingServiceResult<ListingDetails>.Success(PublicDetails() with
        {
            AvailabilityWindows = Array.Empty<ListingAvailabilityPeriod>(), AvailabilityBlocks = Array.Empty<ListingAvailabilityPeriod>()
        });
        var html = await Client.GetStringAsync("/listings/17");
        Assert.Contains("No availability windows are listed", html);
        Assert.DoesNotContain("Blocked / unavailable dates", html);
    }

    /// <summary>
    /// Verifies anonymous visitors get a working Identity login link with a local return URL to the same listing.
    /// </summary>
    [Fact]
    public async Task AnonymousRequestAction_ReturnsToListingAfterLoginAsync()
    {
        var html = WebUtility.HtmlDecode(await Client.GetStringAsync("/listings/17"));
        var links = Regex.Matches(html, "href=\"([^\"]+)\"").Select(match => match.Groups[1].Value);
        var login = Assert.Single(links, link => link.StartsWith("/Identity/Account/Login?", StringComparison.Ordinal)
            && QueryHelpers.ParseQuery(new Uri(Client.BaseAddress!, link).Query)["returnUrl"] == "/listings/17/request");
        var query = QueryHelpers.ParseQuery(new Uri(Client.BaseAddress!, login).Query);
        Assert.Equal("/listings/17/request", query["returnUrl"]);
        using var response = await Client.GetAsync(login);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(SharedResource.Get("RentalRequestUi.LoginHelp"), html);
    }

    /// <summary>
    /// Verifies the rental request remains a GET link alongside the separate protected messaging POST.
    /// </summary>
    [Fact]
    public async Task AuthenticatedRequestAction_OpensRequestFormAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/listings/17");
        request.Headers.Add("X-Test-Signed-In", "true");
        using var response = await Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("href=\"/listings/17/request\"", html);
        Assert.Contains(SharedResource.Get("RentalRequestUi.PendingHelp"), html);
        var summary = Regex.Match(html, "<section[^>]*class=\"card rental-summary\".*?</section>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(summary);
        var messagingForm = Assert.Single(Regex.Matches(summary, "<form.*?</form>", RegexOptions.Singleline).Cast<Match>()).Value;
        Assert.Contains("action=\"/messages/start\"", messagingForm);
        Assert.Contains("name=\"__RequestVerificationToken\"", messagingForm);
        Assert.DoesNotContain("action=\"/listings/17/request\"", summary);
        Assert.Contains("href=\"/listings/17/request\"", summary);
    }

    /// <summary>
    /// Verifies the existing not-found service scope still prevents missing or unpublished listings from rendering the Details view.
    /// </summary>
    [Fact]
    public async Task MissingOrUnpublishedDetails_RemainNotFoundAsync()
    {
        service.DetailsResult = ListingServiceResult<ListingDetails>.Failure(ListingServiceStatus.NotFound);
        using var response = await Client.GetAsync("/listings/17");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("listing-title", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Verifies included-date presentation across year, leap-day, and maximum-date boundaries.
    /// </summary>
    [Theory]
    [InlineData(2026, 12, 31, 2027, 1, 2, "Dec 31, 2026 – Jan 1, 2027")]
    [InlineData(2028, 2, 29, 2028, 3, 1, "Feb 29, 2028")]
    [InlineData(9999, 12, 30, 9999, 12, 31, "Dec 30, 9999")]
    public void AvailabilityFormatting_PreservesExclusiveEnd(int startYear, int startMonth, int startDay, int endYear, int endMonth, int endDay, string expected)
    {
        var period = new ListingAvailabilityViewModel(new DateOnly(startYear, startMonth, startDay), new DateOnly(endYear, endMonth, endDay));
        Assert.Equal(expected, period.DisplayRange);
        Assert.Equal(period.EndDate.DayNumber - 1, period.LastIncludedDate.DayNumber);
    }

    /// <summary>
    /// Verifies absent primary flags use configured order without mutating the existing public image projection.
    /// </summary>
    [Fact]
    public void GalleryOrdering_DoesNotMutateServiceProjection()
    {
        var details = PublicDetails();
        var model = ListingDetailsViewModel.FromResult(details);
        Assert.Equal(new[] { 9, 2, 8 }, model.GalleryImages.Select(image => image.ListingImageId));
        Assert.Equal(new[] { 8, 9, 2 }, details.Images.Select(image => image.ListingImageId));
        var noPrimary = details with { Images = details.Images.Select(image => image with { IsPrimary = false }).ToArray() };
        Assert.Equal(new[] { 2, 8, 9 }, ListingDetailsViewModel.FromResult(noPrimary).GalleryImages.Select(image => image.ListingImageId));
    }

    /// <summary>
    /// Supplies only an Identity-compatible synthetic principal inside this test host.
    /// </summary>
    private static Task UseTestPrincipalAsync(Microsoft.AspNetCore.Http.HttpContext context, Microsoft.AspNetCore.Http.RequestDelegate next)
    {
        if (context.Request.Headers["X-Test-Signed-In"] == "true")
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "test-visitor") }, IdentityConstants.ApplicationScheme));
        }
        return next(context);
    }

    /// <summary>
    /// Finds compiled-view static assets without starting Program or loading user secrets.
    /// </summary>
    private static string FindProjectRoot()
    {
        var current = Directory.GetCurrentDirectory();
        var directory = new DirectoryInfo(File.Exists(Path.Combine(current, "RentRoad.csproj")) ? current : AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RentRoad.csproj")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("RentRoad source root was not found.");
    }

    /// <summary>
    /// Supplies controlled public DTO values with no reviews, never database entities or seeded application data.
    /// </summary>
    /// <returns>The unreviewed public listing fixture.</returns>
    private static ListingDetails PublicDetails() => new(17, "Camera <kit>", "First line.\n<script>unsafe()</script>\nLast line.",
        ListingCategory.Cameras, ItemCondition.LikeNew, 1999, "Kitsilano, Vancouver", null, null,
        DateTime.UnixEpoch, DateTime.UnixEpoch, DateTime.UnixEpoch, "Casey <Owner>", new[]
        {
            new ListingImageInfo(8, "private-container", "private-blob-8", "image/png", "Back view", 4, false),
            new ListingImageInfo(9, "private-container", "private-blob-9", "image/jpeg", "Primary view", 9, true),
            new ListingImageInfo(2, "private-container", "private-blob-2", "image/webp", "Included accessories", 1, false)
        }, new[] { new ListingAvailabilityPeriod(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 5)) },
        new[] { new ListingAvailabilityPeriod(new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 3)) },
        Reviews: Array.Empty<ListingReview>());

    /// <summary>
    /// Makes any accidental database access fail the test instead of opening even a private connection.
    /// </summary>
    private sealed class RejectDatabaseAccess : DbConnectionInterceptor
    {
        /// <summary>
        /// Rejects synchronous database connection attempts.
        /// </summary>
        public override InterceptionResult ConnectionOpening(System.Data.Common.DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
            => throw new InvalidOperationException("Details page tests must not access a database.");

        /// <summary>
        /// Rejects asynchronous database connection attempts.
        /// </summary>
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(System.Data.Common.DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Details page tests must not access a database.");
    }
}
