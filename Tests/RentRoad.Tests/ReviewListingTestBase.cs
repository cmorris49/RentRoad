using System.Globalization;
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
using RentRoad.Services.Reviews;
using RentRoad.ViewModels.Reviews;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Preserves private completed/active rentals and participant clients for review and listing-history checks.
/// </summary>
public abstract class ReviewListingTestBase : IAsyncLifetime
{
    protected readonly PublicPagesHost host = new()
    {
        ConfigureServices = services =>
        {
            services.AddScoped<IReviewService, ReviewService>();
            services.AddReviewSummaries(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            services.AddScoped<IRentalManagementReadService, RentalManagementReadService>();
            services.AddScoped<IRentalRequestService, RentalRequestService>();
        }
    };
    protected HttpClient renter = null!;
    protected HttpClient owner = null!;
    protected int rentalId;

    /// <summary>Starts an isolated host and inserts Completed and Active rentals solely in its private database.</summary>
    public async Task InitializeAsync()
    {
        await host.InitializeAsync();
        renter = Client("X-Test-Renter");
        owner = Client("X-Test-Owner");
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.Users.Add(new ApplicationUser { Id = "test-renter", DisplayName = "Test Renter" });
        var rental = Rental(1, RentalStatus.Completed);
        database.RentalRequests.AddRange(rental, Rental(1, RentalStatus.Completed), Rental(1, RentalStatus.Active));
        await database.SaveChangesAsync();
        rentalId = rental.RentalRequestId;
    }

    /// <summary>Releases only isolated HTTP and database resources.</summary>
    public async Task DisposeAsync()
    {
        renter.Dispose();
        owner.Dispose();
        await host.DisposeAsync();
    }

    /// <summary>Creates an HTTP client whose synthetic Identity and cookies remain local to this host.</summary>
    /// <param name="header">The synthetic participant header.</param>
    /// <returns>The isolated client.</returns>
    protected HttpClient Client(string header)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        client.DefaultRequestHeaders.Add(header, "true");
        return client;
    }

    /// <summary>Creates a valid rental fixture without changing the public dataset or time conventions.</summary>
    /// <param name="listingId">The fixture listing.</param>
    /// <param name="status">The requested historical status.</param>
    /// <returns>The synthetic rental.</returns>
    protected static RentalRequest Rental(int listingId, RentalStatus status) => new()
    {
        ListingId = listingId, RenterId = "test-renter", Status = status,
        StartDate = new DateOnly(2026, 12, 2), EndDate = new DateOnly(2026, 12, 4),
        DailyPriceAtRequestCents = 1499, TotalPriceCents = 2998, CreatedAtUtc = DateTime.UnixEpoch,
        CompletedAtUtc = status == RentalStatus.Completed ? DateTime.UnixEpoch : null
    };

    /// <summary>Posts an actual antiforgery token through the real MVC pipeline.</summary>
    /// <param name="client">The matching synthetic participant.</param>
    /// <param name="url">The local POST route.</param>
    /// <param name="html">The preceding form response.</param>
    /// <param name="values">Only editable form values.</param>
    /// <returns>The response, without following redirects.</returns>
    protected static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string html, Dictionary<string, string> values)
    {
        values["__RequestVerificationToken"] = WebUtility.HtmlDecode(Regex.Match(html,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        return client.PostAsync(url, new FormUrlEncodedContent(values));
    }

}
