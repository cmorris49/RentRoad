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
/// Verifies review eligibility, CRUD authorization, visibility and localized rating summaries.
/// </summary>
[Collection("Review and listing history workflows")]
public sealed class ReviewHttpTests : ReviewListingTestBase
{
    /// <summary>Verifies authenticated eligibility, multiple rental choices, one five-star group and anchored return navigation.</summary>
    [Fact]
    public async Task DetailsAndHistory_ExposeOnlyEligibleReviewPanels()
    {
        var html = await renter.GetStringAsync("/listings/1");
        Assert.Contains("data-review-toggle", html);
        Assert.Contains("<select", html);
        Assert.Equal(5, Regex.Matches(html, "type=\"radio\" name=\"Rating\"").Count);
        Assert.Contains("#reviews-heading", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.DoesNotContain("data-review-toggle", await owner.GetStringAsync("/listings/1"));
        Assert.DoesNotContain("data-review-toggle", await host.Client.GetStringAsync("/listings/1"));
        html = await renter.GetStringAsync("/rentals/mine");
        Assert.Equal(10, Regex.Matches(html, "type=\"radio\" name=\"Rating\"").Count);
        Assert.Equal(2, Regex.Matches(html, "data-review-panel").Count);
        Assert.Contains("data-review-cancel", html);
        Assert.DoesNotContain("data-review-panel", await owner.GetStringAsync("/rentals/incoming"));
    }

    /// <summary>Persists, edits and deletes through real forms while retaining safe JSON scalars and one review per rental.</summary>
    [Fact]
    public async Task ReviewLifecycle_PreservesAuthorizationAndAvoidsEntityCycles()
    {
        var html = await renter.GetStringAsync("/listings/1");
        renter.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var created = await PostAsync(renter, "/reviews/create", html, new()
        {
            ["RentalRequestId"] = rentalId.ToString(), ["ListingId"] = "1", ["Rating"] = "3", ["Comment"] = "Clear instructions",
            ["returnUrl"] = "/listings/1#reviews-heading", ["ReviewId"] = "999", ["RenterId"] = "test-owner"
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var json = await created.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        Assert.Equal("/listings/1#reviews-heading", document.RootElement.GetProperty("redirectUrl").GetString());
        Assert.Equal(3, document.RootElement.GetProperty("review").GetProperty("rating").GetInt32());
        Assert.DoesNotContain("rentalRequest\"", json);
        Assert.DoesNotContain("ownerId", json);
        var refreshed = await renter.GetStringAsync("/listings/1");
        Assert.Contains("3 out of 5 from 1 review", refreshed);
        Assert.Matches("<section[^>]*id=\"review-details\"[^>]*hidden", refreshed);
        using var duplicate = await PostAsync(renter, "/reviews/create", html, new() { ["RentalRequestId"] = rentalId.ToString(), ["Rating"] = "5" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var edited = await PostAsync(renter, "/reviews/update", html, new() { ["RentalRequestId"] = rentalId.ToString(), ["Rating"] = "5", ["Comment"] = "Updated" });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        owner.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var owned = await owner.GetStringAsync("/my/listings");
        using var forbidden = await PostAsync(owner, "/reviews/delete", owned, new() { ["rentalRequestId"] = rentalId.ToString() });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        renter.DefaultRequestHeaders.Accept.Clear();
        using var deleted = await PostAsync(renter, "/reviews/delete", html, new() { ["rentalRequestId"] = rentalId.ToString(), ["returnUrl"] = "/rentals/mine" });
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await database.Reviews.ToListAsync());
        Assert.Equal(3, await database.RentalRequests.CountAsync());
    }

    /// <summary>Rejects tampered listing context, non-renters, invalid ratings and missing antiforgery tokens without writes.</summary>
    [Theory]
    [InlineData("context", HttpStatusCode.Forbidden)]
    [InlineData("rating", HttpStatusCode.BadRequest)]
    [InlineData("active", HttpStatusCode.Conflict)]
    [InlineData("token", HttpStatusCode.BadRequest)]
    public async Task ReviewSubmission_RejectsInvalidRequests(string scenario, HttpStatusCode status)
    {
        var html = await renter.GetStringAsync("/listings/1");
        if (scenario == "context")
        {
            renter.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }

        using var response = scenario == "token"
            ? await renter.PostAsync("/reviews/create", new FormUrlEncodedContent(new Dictionary<string, string>()))
            : await PostAsync(renter, "/reviews/create", html, new()
            {
                ["RentalRequestId"] = (scenario == "active" ? rentalId + 2 : rentalId).ToString(),
                ["ListingId"] = scenario == "context" ? "2" : "1", ["Rating"] = scenario == "rating" ? "0" : "5",
                ["Comment"] = "<retained comment>", ["returnUrl"] = "/listings/1#reviews-heading"
            });
        Assert.Equal(status, response.StatusCode);
        if (scenario == "rating")
        {
            html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.Contains("<retained comment>", html);
            Assert.DoesNotContain(">Review.InvalidRating<", html);
            Assert.Contains("review-form", html);
        }
        using var scope = host.Application.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reviews.ToListAsync());
    }

    /// <summary>Protects unpublished review summaries and exposes only public aggregate data.</summary>
    [Theory]
    [InlineData(1, HttpStatusCode.OK)]
    [InlineData(5, HttpStatusCode.NotFound)]
    [InlineData(6, HttpStatusCode.NotFound)]
    [InlineData(999, HttpStatusCode.NotFound)]
    public async Task Summary_RespectsPublicVisibility(int id, HttpStatusCode expected)
    {
        using var response = await host.Client.GetAsync("/reviews/summary?listingId=" + id);
        Assert.Equal(expected, response.StatusCode);
    }

    /// <summary>Checks owner/stranger/anonymous service authorization and readable review errors independently of MVC.</summary>
    [Theory]
    [InlineData("test-owner", ReviewServiceStatus.Forbidden)]
    [InlineData("stranger", ReviewServiceStatus.Forbidden)]
    [InlineData("", ReviewServiceStatus.Unauthenticated)]
    public async Task Reviews_EnforceRenterAuthorization(string id, ReviewServiceStatus expected)
    {
        using var scope = host.Application.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IReviewService>();
        var principal = id.Length == 0 ? null : OwnerMvcTestContext.Principal(id);
        Assert.Empty(await service.GetEligibleRentalsAsync(1, principal));
        Assert.Null(await service.GetEditorAsync(rentalId, principal));
        var result = await service.CreateAsync(principal, new ReviewSubmission(rentalId, 5, null));
        Assert.Equal(expected, result.Status);
        Assert.All(result.Errors, error => Assert.NotEqual(error.ResourceKey, error.Message));
        Assert.Equal(expected, (await service.UpdateAsync(principal, new ReviewSubmission(rentalId, 4, null))).Status);
        Assert.Equal(expected, (await service.DeleteAsync(principal, rentalId)).Status);
    }

    /// <summary>Formats whole and fractional arithmetic averages with correct grammar and current-culture decimals.</summary>
    [Theory]
    [InlineData(5, 1, "en-CA", "5 out of 5 from 1 review")]
    [InlineData(4.5, 2, "en-CA", "4.5 out of 5 from 2 reviews")]
    [InlineData(4, 3, "en-CA", "4 out of 5 from 3 reviews")]
    [InlineData(4.5, 2, "fr-CA", "4,5 out of 5 from 2 reviews")]
    public void RatingSummary_UsesLocalizedNumbers(double average, int count, string culture, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, ReviewDisplayText.Summary(average, count));
            Assert.Equal(SharedResource.Get("ListingDetails.NoReviews"), ReviewDisplayText.Summary(null, 0));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

}
