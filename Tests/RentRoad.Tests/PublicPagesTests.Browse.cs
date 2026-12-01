using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies compiled public-page browse contracts with the existing private host.
/// </summary>
public sealed partial class PublicPagesTests
{
    /// <summary>
    /// Places search before the filter panel and groups both currency inputs inside one fieldset.
    /// </summary>
    /// <returns>A task representing browse markup and source style checks.</returns>
    [Fact]
    public async Task Browse_UsesResponsiveSearchAndDedicatedPriceGroup()
    {
        var html = await host.Client.GetStringAsync("/listings");
        Assert.Contains("browse-desktop-heading\">Find your next rental.", html);
        Assert.Contains("browse-mobile-heading\">Search Rentals", html);
        Assert.DoesNotContain("Something for your plans, without the commitment of owning it.", html);
        Assert.True(html.IndexOf("class=\"browse-search\"", StringComparison.Ordinal)
            < html.IndexOf("class=\"btn btn-outline-primary filter-toggle\"", StringComparison.Ordinal));
        var prices = Regex.Match(html, "<fieldset[^>]*class=\"price-filter-row\"[^>]*>.*?</fieldset>", RegexOptions.Singleline).Value;
        Assert.Contains("name=\"MinimumDailyPriceCad\"", prices);
        Assert.Contains("name=\"MaximumDailyPriceCad\"", prices);
        Assert.DoesNotContain("name=\"Category\"", prices);
        Assert.DoesNotContain("name=\"PickupArea\"", prices);
        Assert.Contains("form=\"listing-filters\"", html);
        Assert.Contains("Price: high to low", html);
    }

    /// <summary>
    /// Preserves native sorting and the existing form contract while grouping full-width price fields.
    /// </summary>
    /// <returns>A task representing Browse markup checks.</returns>
    [Fact]
    public async Task Browse_RetainsNativeSortAndEnteredPriceValues()
    {
        var html = await host.Client.GetStringAsync(
            "/listings?MinimumDailyPriceCad=10.50&MaximumDailyPriceCad=40.25&SortOrder=PriceHighToLow");
        var prices = Regex.Match(html, "<fieldset[^>]*class=\"price-filter-row\".*?</fieldset>", RegexOptions.Singleline).Value;
        Assert.Contains("value=\"10.50\"", prices);
        Assert.Contains("value=\"40.25\"", prices);
        Assert.True(prices.IndexOf("name=\"MinimumDailyPriceCad\"", StringComparison.Ordinal)
            < prices.IndexOf("name=\"MaximumDailyPriceCad\"", StringComparison.Ordinal));
        Assert.Matches("<select[^>]*name=\"SortOrder\"", html);
        Assert.Contains("value=\"PriceHighToLow\" selected=\"selected\"", html);
        Assert.DoesNotContain("role=\"listbox\"", html);
    }

}
