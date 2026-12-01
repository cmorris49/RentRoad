using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises real owner Razor forms, binding, cookies, anti-forgery and service writes against private SQLite only.</summary>
public sealed class OwnerListingPagesTests : IAsyncLifetime
{
    private readonly PublicPagesHost host = new();
    private HttpClient owner = null!;

    /// <summary>Starts the existing isolated MVC host and an authenticated, nonredirecting client with private cookies.</summary>
    public async Task InitializeAsync()
    {
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
    }

    /// <summary>Disposes test clients, ephemeral keys, the loopback host and its private database.</summary>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
    }

    /// <summary>Requires Identity authentication before any owner page can render.</summary>
    [Theory]
    [InlineData("/my/listings")]
    [InlineData("/my/listings/create")]
    [InlineData("/my/listings/1/edit")]
    public async Task OwnerPages_ChallengeAnonymousVisitors(string path)
    {
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = owner.BaseAddress };
        using var response = await anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Identity/Account/Login", response.Headers.Location!.ToString());
    }

    /// <summary>Renders every owned status and secure thumbnails, excluding another owner's private records and storage metadata.</summary>
    [Fact]
    public async Task Index_RendersOwnedStatesAndSafeActions()
    {
        await WithDatabaseAsync(async database =>
        {
            database.Users.Add(new ApplicationUser { Id = "other-owner", DisplayName = "Another owner" });
            database.Listings.Add(new Listing { OwnerId = "other-owner", Title = "Other owner secret draft", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow });
            await database.SaveChangesAsync();
        });
        var html = await owner.GetStringAsync("/my/listings");
        foreach (var status in Enum.GetValues<ListingStatus>()) Assert.Contains("owner-status-" + status.ToString().ToLowerInvariant(), html);
        Assert.Equal(7, Regex.Matches(html, "class=\"card owner-listing\"").Count);
        Assert.Contains("Private draft", html);
        Assert.Contains("Private archived", html);
        Assert.Contains("Private unavailable", html);
        Assert.Contains("Camera &lt;b&gt;one&lt;/b&gt;", html);
        Assert.Contains("CA$14.99", html);
        Assert.Contains("No photo yet", html);
        Assert.Contains("src=\"/listings/1/images/1\"", html);
        Assert.Contains("listing-images.js", html);
        foreach (var value in new[] { "Other owner secret draft", "private-container", "private-blob", "private-original", "private-email", "OwnerId" }) Assert.DoesNotContain(value, html);
        var actions = Forms(html).Select(form => WebUtility.HtmlDecode(form.Groups["action"].Value)).ToArray();
        Assert.Contains("/my/listings/5/publish", actions);
        Assert.Contains("/my/listings/7/publish", actions);
        Assert.DoesNotContain("/my/listings/1/publish", actions);
        Assert.DoesNotContain("/my/listings/6/archive", actions);
        foreach (var form in Forms(html).Where(form => form.Groups["action"].Value.StartsWith("/my/listings/")))
            Assert.Contains("__RequestVerificationToken", form.Groups["body"].Value);
        Assert.Matches("(?s)<details class=\"owner-archive\">.*?<summary[^>]*>Archive listing</summary>.*?Confirm archive.*?</details>", html);
    }

    /// <summary>Shows a useful empty state and nullable draft placeholders without manufacturing listing records.</summary>
    [Fact]
    public async Task Index_HandlesEmptyOwnersAndIncompleteDrafts()
    {
        await WithDatabaseAsync(async database =>
        {
            var rows = await database.Listings.ToArrayAsync();
            database.ListingImages.RemoveRange(await database.ListingImages.ToArrayAsync());
            database.AvailabilityWindows.RemoveRange(await database.AvailabilityWindows.ToArrayAsync());
            database.Listings.RemoveRange(rows);
            await database.SaveChangesAsync();
        });
        var html = await owner.GetStringAsync("/my/listings");
        Assert.Contains("Your first listing starts here.", html);
        Assert.DoesNotContain("class=\"card owner-listing\"", html);
        await CreateDraftAsync(new());
        html = await owner.GetStringAsync("/my/listings");
        Assert.Contains("Untitled listing", html);
        Assert.Contains("Price not set", html);
        Assert.Contains("Pickup area not set", html);
    }

    /// <summary>Renders an optional-field draft form with exact CAD input, anti-forgery and no protected or unfinished feature inputs.</summary>
    [Fact]
    public async Task Create_RendersOptionalDraftFieldsAndSavedDraftGuidance()
    {
        var html = await owner.GetStringAsync("/my/listings/create");
        var form = Form(html, "/my/listings/create");
        foreach (var field in new[] { "Title", "Description", "Category", "Condition", "DailyPriceCad", "PickupArea" }) Assert.Contains("name=\"" + field + "\"", form);
        Assert.Contains("__RequestVerificationToken", form);
        Assert.DoesNotMatch("\\srequired(?:=|\\s|>)", form);
        foreach (var field in new[] { "OwnerId", "Status", "CreatedAtUtc", "ListingId", "DailyPriceCents", "AvailabilityWindows", "File" }) Assert.DoesNotContain("name=\"" + field + "\"", form);
        Assert.Contains("Your listing stays private until", html);
        Assert.Contains("data-editor-upload", html);
        Assert.Contains("data-editor-period", html);
        Assert.DoesNotMatch("href=\"/my/listings/[0-9]+/(images|availability)", html);
        Assert.Contains("owner-listings.css", html);
        Assert.Contains("jquery.validate.unobtrusive", html);
    }

    /// <summary>Uses the actual dollar field, ignores overposted identity/status fields and displays a one-time PRG success message.</summary>
    [Fact]
    public async Task CreateAndEdit_KeepExactCentsAndTrustedOwnership()
    {
        var path = await CreateDraftAsync(new()
        {
            ["Title"] = "A <draft> title", ["DailyPriceCad"] = "19.99", ["OwnerId"] = "other-owner",
            ["Status"] = "Published", ["CreatedAtUtc"] = "2000-01-01", ["Latitude"] = "49.28", ["Longitude"] = "-123.12"
        });
        var firstHtml = await owner.GetStringAsync(path);
        Assert.Contains("Your draft has been saved", firstHtml);
        Assert.Contains("A &lt;draft&gt; title", firstHtml);
        Assert.Contains("value=\"19.99\"", firstHtml);
        var id = Id(path);
        await WithDatabaseAsync(async database =>
        {
            var listing = await database.Listings.AsNoTracking().SingleAsync(item => item.ListingId == id);
            Assert.Equal("test-owner", listing.OwnerId);
            Assert.Equal(ListingStatus.Draft, listing.Status);
            Assert.Equal(1999, listing.DailyPriceCents);
            Assert.NotEqual(2000, listing.CreatedAtUtc.Year);
        });
        var secondHtml = await owner.GetStringAsync(path);
        Assert.DoesNotContain("Your draft has been saved", secondHtml);
        using var response = await PostAsync(path, secondHtml, new()
        {
            ["Description"] = "Still unfinished", ["DailyPriceCad"] = "0.01", ["Latitude"] = "49.28", ["Longitude"] = "-123.12"
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var edited = await owner.GetStringAsync(response.Headers.Location!);
        Assert.Contains("Your listing changes have been saved", edited);
        Assert.Contains("Still unfinished", edited);
        await WithDatabaseAsync(async database =>
        {
            var listing = await database.Listings.AsNoTracking().SingleAsync(item => item.ListingId == id);
            Assert.Equal(1, listing.DailyPriceCents);
            Assert.Null(listing.Title);
            Assert.Equal("test-owner", listing.OwnerId);
            Assert.Equal(ListingStatus.Draft, listing.Status);
            Assert.Equal(49.28, listing.Latitude);
            Assert.Equal(-123.12, listing.Longitude);
        });
    }

    /// <summary>Preserves attempted CAD strings and other values for binding, fractional-cent, range and service validation failures.</summary>
    [Theory]
    [InlineData("not-a-price", "DailyPriceCad")]
    [InlineData("1.001", "DailyPriceCad")]
    [InlineData("92233720368547758.08", "DailyPriceCad")]
    [InlineData("-0.01", "DailyPriceCents")]
    public async Task InvalidPrice_RendersFieldErrorsWithoutCreatingADraft(string value, string errorField)
    {
        var html = await owner.GetStringAsync("/my/listings/create");
        using var response = await PostAsync("/my/listings/create", html, new() { ["Title"] = "Retain this title", ["DailyPriceCad"] = value, ["Category"] = "Cameras" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("value=\"" + value + "\"", html);
        Assert.Contains("Retain this title", html);
        Assert.Contains("data-valmsg-for=\"" + errorField + "\"", html);
        Assert.Contains("field-validation-error", html);
        Assert.Contains("aria-invalid=\"true\"", html);
        await WithDatabaseAsync(async database => Assert.Equal(7, await database.Listings.CountAsync()));
    }

    /// <summary>Preserves submitted edit fields on a real service error while retaining the stored record.</summary>
    [Fact]
    public async Task InvalidEdit_PreservesFieldsAndExistingAvailability()
    {
        var path = await CreateDraftAsync(new() { ["Title"] = "Saved draft", ["DailyPriceCad"] = "12.50" });
        var html = await owner.GetStringAsync(path);
        using var response = await PostAsync(path, html, new() { ["Title"] = "Attempted title", ["Description"] = "Retain my description", ["DailyPriceCad"] = "-1.00", ["Condition"] = "Good" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Attempted title", html);
        Assert.Contains("Retain my description", html);
        Assert.Contains("Daily price cannot be negative", html);
        await WithDatabaseAsync(async database => Assert.Equal("Saved draft", (await database.Listings.AsNoTracking().SingleAsync(item => item.ListingId == Id(path))).Title));
    }

    /// <summary>Shows publication validation for an incomplete saved draft without linking to unfinished management pages.</summary>
    [Fact]
    public async Task Publish_IncompleteDraftRendersRequirementsAndServiceErrors()
    {
        var path = await CreateDraftAsync(new() { ["Title"] = "Only a title" });
        var html = await owner.GetStringAsync(path);
        var route = "/my/listings/" + Id(path) + "/publish";
        using var response = await PostAsync(route, html, new());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        html = await owner.GetStringAsync(response.Headers.Location!);
        Assert.Contains("Only a title", html);
        Assert.Contains("Add at least one stored listing image before publishing", html);
        Assert.DoesNotContain("Add at least one availability window before publishing", html);
        Assert.Contains("Still needed before publication", html);
        Assert.DoesNotContain("Confirm &amp; publish", html);
    }

    /// <summary>Publishes a complete isolated fixture and archives it through separate protected POSTs while preserving its related rows.</summary>
    [Fact]
    public async Task PublishAndArchive_ShowFeedbackAndPreserveHistory()
    {
        await WithDatabaseAsync(async database =>
        {
            var listing = await database.Listings.SingleAsync(item => item.ListingId == 1);
            listing.Status = ListingStatus.Draft;
            await database.SaveChangesAsync();
        });
        var html = await owner.GetStringAsync("/my/listings/1/edit");
        using var published = await PostAsync("/my/listings/1/publish", html, new());
        Assert.Equal(HttpStatusCode.Redirect, published.StatusCode);
        html = await owner.GetStringAsync(published.Headers.Location!);
        var confirm = Regex.Match(html, "action=\"([^\"]+/confirm)\"").Groups[1].Value;
        var nonce = WebUtility.HtmlDecode(Regex.Match(html, "name=\"nonce\" value=\"([^\"]+)\"").Groups[1].Value);
        using var confirmed = await PostAsync(confirm, html, new() { ["nonce"] = nonce });
        Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
        html = await owner.GetStringAsync(confirmed.Headers.Location!);
        Assert.Contains("Your listing is published", html);
        Assert.Contains("Published", html);
        Assert.DoesNotContain("action=\"/my/listings/1/publish\"", html);
        using var archived = await PostAsync("/my/listings/1/archive", html, new());
        Assert.Equal(HttpStatusCode.Redirect, archived.StatusCode);
        Assert.Equal("/my/listings", archived.Headers.Location!.ToString());
        html = await owner.GetStringAsync(archived.Headers.Location);
        Assert.Contains("Your listing has been archived", html);
        html = await owner.GetStringAsync("/my/listings/1/edit");
        Assert.Contains("This listing is archived and private", html);
        Assert.DoesNotContain("<fieldset disabled=\"disabled\">", html);
        Assert.DoesNotContain("Save changes", Regex.Replace(html, "<script[^>]*>.*?</script>", string.Empty, RegexOptions.Singleline));
        Assert.DoesNotContain("action=\"/my/listings/1/archive\"", html);
        await WithDatabaseAsync(async database =>
        {
            Assert.Equal(ListingStatus.Archived, (await database.Listings.AsNoTracking().SingleAsync(item => item.ListingId == 1)).Status);
            Assert.Single(await database.ListingImages.Where(image => image.ListingId == 1).ToListAsync());
            Assert.Single(await database.AvailabilityWindows.Where(window => window.ListingId == 1).ToListAsync());
        });
    }

    /// <summary>Rejects every state-changing form without a valid anti-forgery token before a service write occurs.</summary>
    [Theory]
    [InlineData("/my/listings/create")]
    [InlineData("/my/listings/5/edit")]
    [InlineData("/my/listings/5/publish")]
    [InlineData("/my/listings/5/archive")]
    public async Task Posts_RejectMissingAntiForgeryTokens(string route)
    {
        using var response = await owner.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string, string> { ["Title"] = "Must not be saved" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await WithDatabaseAsync(async database =>
        {
            Assert.Equal(7, await database.Listings.CountAsync());
            Assert.Equal("Private draft", (await database.Listings.AsNoTracking().SingleAsync(item => item.ListingId == 5)).Title);
        });
    }

    /// <summary>Creates a draft only in this test host and returns the actual post-redirect-get edit path.</summary>
    private async Task<string> CreateDraftAsync(Dictionary<string, string> fields)
    {
        var html = await owner.GetStringAsync("/my/listings/create");
        using var response = await PostAsync("/my/listings/create", html, fields);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.ToString();
    }

    /// <summary>Posts the token rendered by the matching form, using the same authenticated client and cookie container.</summary>
    private Task<HttpResponseMessage> PostAsync(string route, string html, Dictionary<string, string> fields)
    {
        var form = Form(html, route.EndsWith("/publish", StringComparison.Ordinal) ? route[..^8] + "/edit" : route);
        var token = Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        fields.TryAdd("DateRanges[0].StartDate", "2027-01-01");
        fields.TryAdd("DateRanges[0].LastDay", "2027-01-31");
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token);
        return owner.PostAsync(route, new FormUrlEncodedContent(fields));
    }

    /// <summary>Reads the actual form body for a route without depending on tag-helper attribute order.</summary>
    private static string Form(string html, string route) => Assert.Single(Forms(html), form => WebUtility.HtmlDecode(form.Groups["action"].Value) == route).Groups["body"].Value;

    /// <summary>Finds rendered form boundaries to inspect independent mutation forms and their real anti-forgery inputs.</summary>
    private static IEnumerable<Match> Forms(string html) => Regex.Matches(html, "<form\\b[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline).Cast<Match>();

    /// <summary>Extracts the server-selected listing ID from a successful draft redirect.</summary>
    private static int Id(string path) => int.Parse(path.Split('/')[3], CultureInfo.InvariantCulture);

    /// <summary>Runs assertions against the host's explicit private test database without reading Azure configuration.</summary>
    private async Task WithDatabaseAsync(Func<ApplicationDbContext, Task> action)
    {
        using var scope = host.Application.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
}
