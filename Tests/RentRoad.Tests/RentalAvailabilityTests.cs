using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies effective public availability and unchanged booking protections using only isolated relational fixtures.
/// </summary>
public sealed class RentalAvailabilityTests : IAsyncLifetime
{
    private PublicPagesHost host = null!;
    private HttpClient renter = null!;
    private HttpClient owner = null!;

    /// <summary>
    /// Starts real MVC services with a deterministic clock and synthetic availability restrictions.
    /// </summary>
    /// <returns>Completion of private fixture initialization.</returns>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddScoped<IRentalRequestService, RentalRequestService>();
            services.AddSingleton<TimeProvider>(new RentalAvailabilityClock());
        } };
        await host.InitializeAsync();
        using var scope = host.Application.Services.CreateScope();
        await RentalAvailabilityFixture.SeedAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        renter = Client("X-Test-Renter");
        owner = Client("X-Test-Owner");
    }

    /// <summary>
    /// Releases only the private HTTP clients and in-memory fixture.
    /// </summary>
    /// <returns>Completion of isolated disposal.</returns>
    public async Task DisposeAsync()
    {
        renter.Dispose();
        owner.Dispose();
        await host.DisposeAsync();
    }

    /// <summary>
    /// Checks merged windows, clipping, legacy exceptions, reservations, and the absence of private reservation identity.
    /// </summary>
    /// <returns>Completion of rendered date-contract assertions.</returns>
    [Fact]
    public async Task EffectiveDates_RenderBeforeInputs_WithoutDuplicateOrBlockedPanels()
    {
        var html = await renter.GetStringAsync("/listings/1/request");
        using var periods = JsonDocument.Parse(Regex.Match(html, "data-rental-dates>(.*?)</script>", RegexOptions.Singleline).Groups[1].Value);
        Assert.Equal(new[] { "2026-12-03/2026-12-05", "2026-12-07/2026-12-09", "2026-12-11/2026-12-15", "2026-12-20/2026-12-22", "2026-12-24/2026-12-30" },
            periods.RootElement.EnumerateArray().Select(period => period.GetProperty("first").GetString() + "/" + period.GetProperty("end").GetString()));
        Assert.True(html.IndexOf("booking-availability", StringComparison.Ordinal) < html.IndexOf("name=\"FirstDay\"", StringComparison.Ordinal));
        Assert.DoesNotContain("rental-request-availability", html);
        Assert.DoesNotContain("Blocked / unavailable", html);
        Assert.DoesNotContain("Private maintenance", html);
        Assert.DoesNotContain("test-renter", periods.RootElement.GetRawText());
        Assert.Contains("rental-date-picker.js", html);
        var details = await renter.GetStringAsync("/listings/1");
        Assert.DoesNotContain("Blocked / unavailable", details);
        Assert.DoesNotContain("Private maintenance", details);
    }

    /// <summary>
    /// Checks owner preview availability and the removal-only controls without altering stored restrictions.
    /// </summary>
    /// <returns>Completion of private owner state assertions.</returns>
    [Fact]
    public async Task OwnerPreview_SubtractsReservations_AndLegacyUiOnlyAllowsRemoval()
    {
        using var scope = host.Application.Services.CreateScope();
        var listingService = scope.ServiceProvider.GetRequiredService<IListingService>();
        var result = await listingService.GetOwnerAvailabilityAsync(1, OwnerMvcTestContext.Principal("test-owner"));
        var model = ListingEditorStateViewModel.FromState(new("test-token", result.Value!, [], "Owner"));
        Assert.Equal(5, model.AvailableDates.Count);
        Assert.Equal(new DateOnly(2026, 12, 1), model.AvailableDates[0].StartDate);
        Assert.Equal(new DateOnly(2026, 12, 5), model.AvailableDates[0].EndDate);
        Assert.DoesNotContain(model.AvailableDates, period => period.StartDate <= new DateOnly(2026, 12, 10) && period.EndDate > new DateOnly(2026, 12, 10));
        var html = await owner.GetStringAsync("/my/listings/1/availability");
        Assert.DoesNotContain("action=\"/my/listings/1/availability/blocks\"", html);
        Assert.DoesNotContain("/edit\"", Regex.Match(html, "<section aria-labelledby=\"blocks-heading\">.*?</section>", RegexOptions.Singleline).Value);
        Assert.Contains(SharedResource.Get("ListingEditor.SavedRestrictions"), html);
        Assert.Contains("/remove\"", html);
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().AvailabilityBlocks.CountAsync());
        var editor = await owner.GetStringAsync("/my/listings/1/edit");
        Assert.DoesNotContain("data-period-add=\"blocks\"", editor);
        Assert.DoesNotContain("data-preview-blocks", editor);
        var review = await owner.GetStringAsync("/my/listings/1/review");
        Assert.Contains(SharedResource.Get("Availability.AvailableDates"), review);
        Assert.DoesNotContain("Blocked / unavailable", review);
    }

    /// <summary>
    /// Rejects unavailable, gap, reserved and past ranges while preserving submitted fields and all historical records.
    /// </summary>
    /// <param name="first">The attempted inclusive first day.</param>
    /// <param name="last">The attempted inclusive last day.</param>
    /// <returns>Completion of real MVC and relational preservation assertions.</returns>
    [Theory]
    [InlineData("2026-12-04", "2026-12-07")]
    [InlineData("2026-12-14", "2026-12-20")]
    [InlineData("2026-12-09", "2026-12-09")]
    [InlineData("2026-12-22", "2026-12-22")]
    [InlineData("2026-12-02", "2026-12-02")]
    [InlineData("2026-12-08", "2026-12-07")]
    public async Task InvalidSubmission_PreservesDatesAndHistoricalRecords(string first, string last)
    {
        var html = await renter.GetStringAsync("/listings/1/request");
        using var response = await renter.PostAsync("/listings/1/request", new FormUrlEncodedContent(Form(html, first, last)));
        Assert.Equal(first == "2026-12-02" || first == "2026-12-08" ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("value=\"" + first + "\"", html);
        Assert.Contains("value=\"" + last + "\"", html);
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(5, await database.RentalRequests.CountAsync());
        Assert.Equal(1, await database.AvailabilityBlocks.CountAsync());
        Assert.Empty(await database.Messages.ToArrayAsync());
    }

    /// <summary>
    /// Preserves inclusive one-day pricing, pending status, a single event message and retry safety through real MVC.
    /// </summary>
    /// <returns>Completion of the authorized request and idempotent retry assertions.</returns>
    [Fact]
    public async Task OneDayRequest_CreatesPendingWithPriceAndMessage_AndSafeRetry()
    {
        var html = await renter.GetStringAsync("/listings/1/request");
        var form = Form(html, "2026-12-07", "2026-12-07");
        for (var retry = 0; retry < 2; retry++)
        {
            using var response = await renter.PostAsync("/listings/1/request", new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/listings/1", response.Headers.Location!.ToString());
        }
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rental = await database.RentalRequests.SingleAsync(request => request.ClientRequestId != null);
        Assert.Equal(RentalStatus.Pending, rental.Status);
        Assert.Equal(new DateOnly(2026, 12, 8), rental.EndDate);
        Assert.Equal(1499, rental.TotalPriceCents);
        Assert.Equal(1499, rental.DailyPriceAtRequestCents);
        Assert.Single(await database.Messages.ToArrayAsync());
        Assert.Equal(6, await database.RentalRequests.CountAsync());
    }

    /// <summary>
    /// Displays a clear empty state and disables booking when all offered future dates are restricted.
    /// </summary>
    /// <returns>Completion of no-future-dates assertions.</returns>
    [Fact]
    public async Task NoFutureDates_DisablesSubmission()
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.AvailabilityBlocks.Add(new() { ListingId = 1, StartDate = new(2026, 12, 1), EndDate = new(2027, 1, 1) });
        await database.SaveChangesAsync();
        var html = await renter.GetStringAsync("/listings/1/request");
        Assert.Contains(SharedResource.Get("RentalRequestUi.NoFutureDates"), html);
        Assert.Matches("data-request-submit[^>]*disabled", html);
        Assert.Contains("data-rental-dates>[]</script>", html);
    }

    /// <summary>
    /// Covers union, subtraction and exclusive boundary edge cases through the shared public view contract.
    /// </summary>
    /// <param name="windows">Offered periods encoded as day offsets.</param>
    /// <param name="restrictions">Saved restrictions encoded as day offsets.</param>
    /// <param name="expected">Expected effective periods encoded as day offsets.</param>
    [Theory]
    [InlineData("1-10,5-12", "4-6", "1-4,6-12")]
    [InlineData("10-15,1-5,5-10", "", "1-15")]
    [InlineData("3-10", "1-5,8-12", "5-8")]
    [InlineData("3-10", "1-20", "")]
    [InlineData("3-10", "1-3,10-12", "3-10")]
    [InlineData("1-10", "3-5,4-6,3-5", "1-3,6-10")]
    [InlineData("1-5,8-10", "4-9", "1-4,9-10")]
    [InlineData("1-2", "", "1-2")]
    public void EffectiveDates_HandleOverlapsAndBoundaries(string windows, string restrictions, string expected)
    {
        var model = new PublicListingAvailabilityViewModel(Periods(windows), Periods(restrictions));
        Assert.Equal(Periods(expected), model.AvailableDates);
    }

    /// <summary>
    /// Decodes a small synthetic half-open date fixture without production dates or records.
    /// </summary>
    /// <param name="encoded">Comma-separated pairs of day offsets.</param>
    /// <returns>The synthetic periods in the supplied order.</returns>
    private static ListingAvailabilityViewModel[] Periods(string encoded) => encoded.Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split('-').Select(int.Parse).ToArray())
        .Select(pair => new ListingAvailabilityViewModel(new DateOnly(2026, 12, pair[0]), new DateOnly(2026, 12, pair[1])))
        .ToArray();

    /// <summary>
    /// Supplies the real request token and retry identity without trusting client pricing.
    /// </summary>
    /// <param name="html">The real request form.</param>
    /// <param name="first">The inclusive first day.</param>
    /// <param name="last">The inclusive last day.</param>
    /// <returns>Authorized date inputs for the current private session.</returns>
    private static Dictionary<string, string> Form(string html, string first, string last) => new()
    {
        ["FirstDay"] = first, ["LastDay"] = last,
        ["ClientRequestId"] = Regex.Match(html, "name=\"ClientRequestId\"[^>]*value=\"([^\"]+)\"").Groups[1].Value,
        ["__RequestVerificationToken"] = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value)
    };

    /// <summary>
    /// Creates a cookie-preserving synthetic participant client without production authentication.
    /// </summary>
    /// <param name="header">The private fixture authentication header.</param>
    /// <returns>A client that does not follow redirects.</returns>
    private HttpClient Client(string header)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        client.DefaultRequestHeaders.Add(header, "true");
        return client;
    }
}
