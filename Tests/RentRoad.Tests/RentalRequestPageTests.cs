using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Renders production request and Details views through isolated HTTP, Identity, database and service fixtures.</summary>
public sealed class RentalRequestPageTests : IAsyncLifetime
{
    private readonly RentalCreationStub rentals = new();
    private PublicPagesHost host = null!;
    private HttpClient client = null!;

    /// <summary>Creates private listings, a fictional renter, a fixed UTC clock and an isolated rental service double.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddSingleton<IRentalRequestService>(rentals);
            services.AddSingleton<TimeProvider>(new PageClock());
        } };
        await host.InitializeAsync();
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.Users.Add(new ApplicationUser { Id = "test-renter", DisplayName = "Test renter" });
        database.AvailabilityBlocks.Add(new AvailabilityBlock { ListingId = 1, StartDate = new(2026, 12, 20), EndDate = new(2026, 12, 22), Reason = "Confidential block reason" });
        await database.SaveChangesAsync();
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
    }

    /// <summary>Disposes private loopback and relational resources.</summary>
    public async Task DisposeAsync() { client.Dispose(); await host.DisposeAsync(); }

    /// <summary>Signs in only through the fixture's synthetic principal.</summary>
    private void Renter() => client.DefaultRequestHeaders.Add("X-Test-Renter", "true");

    /// <summary>Loads the real form and extracts its genuine anti-forgery token and cookie.</summary>
    private async Task<string> TokenAsync()
    {
        var html = await client.GetStringAsync("/listings/1/request");
        var form = Regex.Match(html, "<form[^>]*data-rental-request.*?</form>", RegexOptions.Singleline).Value;
        var token = Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token); return WebUtility.HtmlDecode(token);
    }

    /// <summary>Supplies only required inclusive inputs and the actual form token.</summary>
    private static Dictionary<string, string> Form(string token) => new()
    { ["__RequestVerificationToken"] = token, ["FirstDay"] = "2026-12-10", ["LastDay"] = "2026-12-12" };

    /// <summary>Real Razor renders a safe responsive date form, exact daily price, public availability and page-scoped localization.</summary>
    [Fact]
    public async Task RequestView_RendersContractAndAccessibility()
    {
        Renter(); var html = await client.GetStringAsync("/listings/1/request");
        Assert.Contains("Camera &lt;b&gt;one&lt;/b&gt;", html); Assert.Contains("CA$14.99", html);
        Assert.Contains("action=\"/listings/1/request\"", html); Assert.Contains("method=\"post\"", html);
        foreach (var field in new[] { "FirstDay", "LastDay", "PickupTime", "ReturnTime" }) Assert.Contains("name=\"" + field + "\"", html);
        Assert.Contains("min=\"2026-11-12\"", html); Assert.Contains("max=\"9999-12-30\"", html);
        Assert.Contains("aria-live=\"polite\"", html); Assert.Contains("aria-describedby=\"first-day-error\"", html);
        Assert.Contains("data-request-submit", html); Assert.Contains("name=\"__RequestVerificationToken\"", html);
        Assert.Contains("rental-request.css", html); Assert.Contains("rental-request.js", html);
        Assert.Contains("/listings/1/images/", html); Assert.Contains("Dec", html);
        Assert.DoesNotContain("Confidential block reason", html);
        foreach (var secret in new[] { "private-container", "private-blob", "private-email", "name=\"OwnerId\"", "name=\"TotalPriceCents\"", "name=\"EndDate\"" }) Assert.DoesNotContain(secret, html);
        var payload = Regex.Match(html, "id=\"rentroad-ui-strings\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value;
        using var strings = JsonDocument.Parse(payload);
        Assert.Equal(SharedResource.Get("RentalRequestUi.ChooseDates"), strings.RootElement.GetProperty("RentalRequestUi.ChooseDates").GetString());
        Assert.False(strings.RootElement.TryGetProperty("ListingEditor.UploadSummary", out _)); Assert.Equal(0, rentals.Calls);
    }

    /// <summary>Anonymous Details links through Identity with a return URL to the request page, and the request route itself challenges.</summary>
    [Fact]
    public async Task AnonymousNavigation_ReturnsToRequestAfterLogin()
    {
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/listings/1"));
        var link = Regex.Matches(html, "href=\"([^\"]+)\"").Select(match => match.Groups[1].Value)
            .First(value => value.Contains("/Identity/Account/Login?"));
        Assert.Equal("/listings/1/request", QueryHelpers.ParseQuery(new Uri(client.BaseAddress!, link).Query)["returnUrl"]);
        using var response = await client.GetAsync("/listings/1/request"); Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Identity/Account/Login", response.Headers.Location!.ToString());
    }

    /// <summary>Owners receive a disabled self-rental action and cannot open their own form; other authenticated renters have a working link.</summary>
    [Fact]
    public async Task OwnerAndRenterNavigation_UsesServerOwnership()
    {
        client.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        var ownerHtml = await client.GetStringAsync("/listings/1");
        Assert.Contains(SharedResource.Get("RentalRequestUi.OwnListing"), ownerHtml);
        Assert.Matches("<button[^>]+disabled[^>]*>Request to Rent</button>", ownerHtml);
        Assert.DoesNotContain("href=\"/listings/1/request\"", ownerHtml);
        using var denied = await client.GetAsync("/listings/1/request"); Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Identity/Account/AccessDenied", denied.Headers.Location!.ToString());
        client.DefaultRequestHeaders.Remove("X-Test-Owner"); Renter();
        var html = await client.GetStringAsync("/listings/1"); Assert.Contains("href=\"/listings/1/request\"", html); Assert.DoesNotContain("data-request-submit", html);
        Assert.Equal(0, rentals.Calls);
    }

    /// <summary>New and duplicate Pending results use PRG and appear exactly once as safely encoded success feedback on Details.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Submit_DisplaysPendingFeedbackOnce(bool duplicate)
    {
        Renter(); var token = await TokenAsync();
        rentals.Result = new(RentalRequestServiceStatus.Success, new RentalRequest(), duplicate, Array.Empty<RentalRequestError>());
        using var response = await client.PostAsync("/listings/1/request", new FormUrlEncodedContent(Form(token)));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Equal("/listings/1", response.Headers.Location!.ToString());
        var html = await client.GetStringAsync(response.Headers.Location);
        var alert = WebUtility.HtmlDecode(Regex.Match(html, "<div[^>]*data-rental-feedback.*?</div>", RegexOptions.Singleline).Value);
        Assert.Contains(SharedResource.Get(duplicate ? "RentalRequest.AlreadyPending" : "RentalRequest.Submitted"), alert);
        Assert.Contains("not reserved until approval", alert);
        Assert.Single(Regex.Matches(html, "data-rental-feedback").Cast<Match>());
        Assert.DoesNotContain("data-rental-feedback", await client.GetStringAsync("/listings/1"));
        Assert.Equal(new DateOnly(2026, 12, 13), rentals.Input!.EndDate);
    }

    /// <summary>Invalid binding and ranges preserve raw attempted values and show field-specific errors without submitting.</summary>
    [Theory]
    [InlineData("FirstDay", "bad-date")]
    [InlineData("LastDay", "2026-12-09")]
    [InlineData("LastDay", "9999-12-31")]
    [InlineData("PickupTime", "25:61")]
    public async Task InvalidInputs_PreserveValuesAndFeedback(string field, string value)
    {
        Renter(); var token = await TokenAsync(); var form = Form(token); form[field] = value;
        using var response = await client.PostAsync("/listings/1/request", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("value=\"" + value + "\"", html); Assert.Contains("validation-summary-errors", html);
        Assert.Contains("data-valmsg-for=\"" + field + "\"", html); Assert.Equal(0, rentals.Calls);
        Assert.DoesNotContain("data-rental-feedback", html);
    }

    /// <summary>Server availability, reservation and price failures re-render entered dates with clear localized errors and no success.</summary>
    [Theory]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.OutsideAvailability", "EndDate", 409)]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.BlockedDates", "EndDate", 409)]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.ReservedDates", "EndDate", 409)]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.InvalidPrice", "DailyPriceCents", 409)]
    [InlineData(RentalRequestServiceStatus.PersistenceFailed, "RentalRequest.PersistenceUnconfirmed", "", 503)]
    public async Task ServiceFailures_RenderFormWithoutFalseSuccess(RentalRequestServiceStatus status, string key, string field, int code)
    {
        Renter(); var token = await TokenAsync(); rentals.Result = new(status, null, false, new[] { new RentalRequestError(field, key) });
        using var response = await client.PostAsync("/listings/1/request", new FormUrlEncodedContent(Form(token)));
        Assert.Equal(code, (int)response.StatusCode); var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(SharedResource.Get(key), html); Assert.Contains("value=\"2026-12-10\"", html); Assert.Contains("value=\"2026-12-12\"", html);
        Assert.DoesNotContain("data-rental-feedback", html);
    }

    /// <summary>Server-rendered estimates retain inclusive day counts across month, year and leap boundaries.</summary>
    [Theory]
    [InlineData("2026-12-10", "2026-12-10", "CA$14.99", 1)]
    [InlineData("2026-12-31", "2027-01-01", "CA$29.98", 2)]
    [InlineData("2028-02-28", "2028-03-01", "CA$44.97", 3)]
    public async Task Estimate_RendersInclusiveServerValues(string first, string last, string expected, int days)
    {
        Renter(); var token = await TokenAsync(); var form = Form(token); form["FirstDay"] = first; form["LastDay"] = last;
        rentals.Result = new(RentalRequestServiceStatus.Conflict, null, false, new[] { new RentalRequestError("EndDate", "RentalRequest.OutsideAvailability") });
        using var response = await client.PostAsync("/listings/1/request", new FormUrlEncodedContent(form));
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("data-estimate-total>" + expected, html);
        Assert.Contains("data-estimate-days>" + SharedResource.Get(days == 1 ? "RentalRequest.DurationOne" : "RentalRequest.DurationMany", days), html);
        Assert.Equal(DateOnly.Parse(last).AddDays(1), rentals.Input!.EndDate);
    }

    /// <summary>Legacy listings without photos retain a readable fallback without an empty source URL.</summary>
    [Fact]
    public async Task MissingPhoto_HasAccessibleFallback()
    {
        Renter(); var html = await client.GetStringAsync("/listings/3/request");
        Assert.Contains(SharedResource.Get("Gallery.Empty"), html); Assert.DoesNotContain("src=\"\"", html);
    }

    /// <summary>Missing or no-longer-public listings remain private 404 responses.</summary>
    [Theory]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(999)]
    public async Task UnpublishedListings_DoNotRenderRequestForm(int id)
    {
        Renter(); using var response = await client.GetAsync($"/listings/{id}/request"); Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); Assert.Equal(0, rentals.Calls);
    }

    /// <summary>Form-integrated anti-forgery validation rejects missing tokens and never invokes the service.</summary>
    [Fact]
    public async Task Submit_RequiresFormAntiForgery()
    {
        Renter(); using var response = await client.PostAsync("/listings/1/request", new FormUrlEncodedContent(Form("")));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Equal(0, rentals.Calls);
    }

    /// <summary>Uses a stable UTC date independent of the machine and browser timezone.</summary>
    private sealed class PageClock : TimeProvider
    {
        /// <summary>Returns the submission cutoff used by the rendered min attributes.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 11, 23, 59, 0, TimeSpan.Zero);
    }
}
