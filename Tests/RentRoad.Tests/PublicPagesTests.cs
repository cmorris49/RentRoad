using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises actual compiled Razor, MVC query binding, service filtering, links, and safe public rendering without Azure.
/// </summary>
public sealed partial class PublicPagesTests : IClassFixture<PublicPagesHost>
{
    private readonly PublicPagesHost host;

    /// <summary>Renders anonymous Home cards with the existing design, secure image references and native row semantics.</summary>
    [Fact]
    public async Task Home_RendersPopularPublicCardRowAsync()
    {
        var html = await host.Client.GetStringAsync("/");
        Assert.Contains("Recommended Listings", html);
        Assert.Contains("Browse all listings", html);
        Assert.Contains("data-scroller-track tabindex=\"0\"", html);
        Assert.Contains("aria-controls=\"popular-listings-track\"", html);
        Assert.Equal(4, Regex.Matches(html, "class=\"listing-card listing-card-link\"").Count);
        Assert.Contains("listing-scroller.js", html);
        Assert.Contains("listing-scroller.css", html);
        Assert.Matches("src=\"/listings/[0-9]+/images/[0-9]+\"", html);
        Assert.DoesNotContain("Private draft", html);
        Assert.DoesNotContain("private-blob", html);
    }

    /// <summary>Renders same-category cards at the bottom of Details and hides an empty related row.</summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(4, 0)]
    public async Task Details_RendersOnlyMatchingRelatedCardsAsync(int listingId, int expected)
    {
        var html = await host.Client.GetStringAsync($"/listings/{listingId}");
        Assert.Equal(expected, Regex.Matches(html, "class=\"listing-card listing-card-link\"").Count);
        Assert.Equal(expected > 0, html.Contains("id=\"similar-listings-heading\""));
        Assert.DoesNotContain("Private draft", html);
        Assert.DoesNotContain("Private archived", html);
        Assert.DoesNotContain("Private unavailable", html);
        if (expected > 0)
        {
            var row = html[html.IndexOf("id=\"similar-listings-heading\"", StringComparison.Ordinal)..];
            Assert.DoesNotContain($"href=\"/listings/{listingId}\"", row);
            Assert.DoesNotContain("Drill", row);
        }
    }

    /// <summary>
    /// Receives the shared isolated loopback host.
    /// </summary>
    public PublicPagesTests(PublicPagesHost host) => this.host = host;

    /// <summary>
    /// Verifies the Home GET search and every enum category navigate to the existing browse route.
    /// </summary>
    [Fact]
    public async Task Home_RendersSearchCategoriesAndAnonymousActionsAsync()
    {
        var html = await host.Client.GetStringAsync("/");
        Assert.Contains("Big plans.", html);
        Assert.Matches("<form[^>]+method=\"get\"[^>]+action=\"/listings\"", html);
        Assert.Contains("name=\"SearchText\"", html);
        var links = Links(html);
        foreach (var category in Enum.GetValues<ListingCategory>())
        {
            Assert.Contains($"/listings?Category={category}", links);
            Assert.Contains(ListingDisplayText.Category(category), html);
        }
        Assert.DoesNotContain("/my/listings/create", html);
        Assert.Contains("/Identity/Account/Login", html);
    }

    /// <summary>
    /// Verifies authenticated Home presentation adds the existing create route and preserves the Identity POST logout token.
    /// </summary>
    [Fact]
    public async Task Home_RendersOwnerCallToActionAndProtectedLogoutAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Test-Owner", "true");
        using var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("/my/listings/create", html);
        Assert.Contains("/my/listings", html);
        Assert.Matches("<form[^>]+method=\"post\"[^>]+action=\"/Identity/Account/Logout", html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
        Assert.DoesNotContain("private-email", html);
    }

    /// <summary>
    /// Verifies real published projections use secure image delivery, explicit CAD, escaped titles, and the public details route.
    /// </summary>
    [Fact]
    public async Task Browse_RendersPublicCardsWithoutSensitiveMetadataAsync()
    {
        var html = await host.Client.GetStringAsync("/listings");
        Assert.Equal(4, Regex.Matches(html, "class=\"listing-card listing-card-link\"").Count);
        Assert.Contains("Camera &lt;b&gt;one&lt;/b&gt;", html);
        Assert.Contains("CA$14.99", html);
        Assert.Contains("Like new", html);
        Assert.Matches("src=\"/listings/[0-9]+/images/[0-9]+\"", html);
        Assert.Contains("Photo unavailable", html);
        Assert.Contains(Links(html), link => Regex.IsMatch(link, "^/listings/[0-9]+$"));
        foreach (var value in new[] { "Private draft", "Private archived", "Private unavailable", "private-container", "private-blob", "private-original", "private-email" })
        {
            Assert.DoesNotContain(value, html);
        }
    }

    /// <summary>
    /// Verifies every filter, dollar conversion, sort, page size, and page link survives a real GET round-trip.
    /// </summary>
    [Theory]
    [InlineData("PriceLowToHigh", "CA$14.99", "CA$25.99")]
    [InlineData("PriceHighToLow", "CA$39.99", "CA$25.99")]
    [InlineData("NewestFirst", "CA$39.99", "CA$25.99")]
    public async Task Browse_FiltersSortsAndPreservesPageLinksAsync(string sort, string firstPrice, string nextPrice)
    {
        var url = "/listings?SearchText=camera%20%26%20lens&Category=Cameras&Condition=Good&PickupArea=Vancouver%20%26%20Kitsilano&MinimumDailyPriceCad=14.99&MaximumDailyPriceCad=39.99&PageSize=1&SortOrder=" + sort;
        var html = await host.Client.GetStringAsync(url);
        Assert.Contains(firstPrice, html);
        Assert.Single(Regex.Matches(html, "class=\"listing-card listing-card-link\""));
        var next = Assert.Single(Links(html).Where(link => link.Contains("PageNumber=2") && link.Contains("SortOrder=" + sort)).Distinct());
        var query = QueryHelpers.ParseQuery(new Uri(host.Client.BaseAddress!, next).Query);
        Assert.Equal("camera & lens", query["SearchText"]);
        Assert.Equal("Cameras", query["Category"]);
        Assert.Equal("Good", query["Condition"]);
        Assert.Equal("Vancouver & Kitsilano", query["PickupArea"]);
        Assert.Equal("1499", query["MinimumDailyPriceCents"]);
        Assert.Equal("3999", query["MaximumDailyPriceCents"]);
        Assert.Equal("1", query["PageSize"]);
        var nextHtml = await host.Client.GetStringAsync(next);
        Assert.Contains(nextPrice, nextHtml);
        Assert.Matches("value=\"14.99\"", nextHtml);
        Assert.DoesNotContain("Drill</h3>", nextHtml);
    }

    /// <summary>
    /// Verifies CAD input errors, invalid enum values, bad price ranges, and pagination errors render as invalid searches rather than empty matches.
    /// </summary>
    [Theory]
    [InlineData("MinimumDailyPriceCad=1.001", "MinimumDailyPriceCad")]
    [InlineData("MinimumDailyPriceCad=999999999999999999", "MinimumDailyPriceCad")]
    [InlineData("MinimumDailyPriceCad=-0.01", "MinimumDailyPriceCents")]
    [InlineData("MinimumDailyPriceCad=50&MaximumDailyPriceCad=10", "MaximumDailyPriceCents")]
    [InlineData("Category=invalid", "Category")]
    [InlineData("Condition=55", "Condition")]
    [InlineData("SortOrder=invalid", "SortOrder")]
    [InlineData("PageSize=101", "PageSize")]
    [InlineData("PageNumber=0", "PageNumber")]
    public async Task Browse_RendersInvalidFiltersWithFieldFeedbackAsync(string query, string field)
    {
        using var response = await host.Client.GetAsync("/listings?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("We couldn", html);
        if (field == "PageNumber")
        {
            Assert.Contains("Page number must be at least 1.", html);
        }
        else
        {
            Assert.Contains("data-valmsg-for=\"" + field + "\"", html);
        }
        Assert.DoesNotContain("No rentals to show", html);
        Assert.DoesNotContain("class=\"listing-card listing-card-link\"", html);
        Assert.DoesNotContain("results-pagination", html);
    }

    /// <summary>
    /// Verifies zero matches and nonexistent result pages provide different recovery paths without losing filters.
    /// </summary>
    [Fact]
    public async Task Browse_SeparatesEmptySearchAndBeyondLastPageAsync()
    {
        var empty = await host.Client.GetStringAsync("/listings?SearchText=no-match");
        Assert.Contains("No rentals to show", empty);
        Assert.DoesNotContain("results-pagination", empty);
        var beyond = await host.Client.GetStringAsync("/listings?Category=Cameras&PageSize=1&PageNumber=99");
        Assert.Contains("That page has no rentals", beyond);
        var first = Assert.Single(Links(beyond), link => link.Contains("PageNumber=1"));
        Assert.Contains("Category=Cameras", first);
        var recovered = await host.Client.GetStringAsync(first);
        Assert.Contains("listing-card listing-card-link", recovered);
    }

    /// <summary>
    /// Extracts browser-decoded link targets so tests exercise encoded query parameters rather than raw HTML spelling.
    /// </summary>
    private static string[] Links(string html) => Regex.Matches(html, "<a[^>]*href=\"([^\"]+)\"")
        .Select(match => WebUtility.HtmlDecode(match.Groups[1].Value)).ToArray();
}
