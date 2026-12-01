using System.Globalization;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies presentation-only dollar conversion and bounded pagination without databases or web hosting.
/// </summary>
public sealed class PublicPageViewModelTests
{
    /// <summary>
    /// Verifies exact dollar-to-cent conversion, including the full integer storage limit and absent bounds.
    /// </summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("0", 0L)]
    [InlineData("0.01", 1L)]
    [InlineData("14.99", 1499L)]
    [InlineData("92233720368547758.07", long.MaxValue)]
    public void CadFilters_PreserveExactCents(string? amount, long? cents)
    {
        var value = amount is null ? (decimal?)null : decimal.Parse(amount, CultureInfo.InvariantCulture);
        var input = new ListingSearchInputViewModel { MinimumDailyPriceCad = value, MaximumDailyPriceCad = value };
        Assert.Equal(cents, input.ToServiceParameters().MinimumDailyPriceCents);
        Assert.Equal(cents, input.ToServiceParameters().MaximumDailyPriceCents);
        Assert.Equal(value, input.MinimumDailyPriceCad);
        Assert.Equal(value, input.MaximumDailyPriceCad);
        var copied = new ListingSearchResultsViewModel(input);
        Assert.Equal(value, copied.MinimumDailyPriceCad);
        Assert.Equal(value, copied.MaximumDailyPriceCad);
    }

    /// <summary>
    /// Verifies rejected dollar values do not round or overwrite a prior exact cent bound.
    /// </summary>
    [Theory]
    [InlineData("0.001")]
    [InlineData("92233720368547758.08")]
    [InlineData("-92233720368547758.09")]
    public void CadFilters_RejectFractionalCentsAndOverflow(string amount)
    {
        var input = new ListingSearchInputViewModel { MinimumDailyPriceCents = 1999 };
        Assert.Throws<FormatException>(() => input.MinimumDailyPriceCad = decimal.Parse(amount, CultureInfo.InvariantCulture));
        Assert.Equal(1999, input.MinimumDailyPriceCents);
    }

    /// <summary>
    /// Verifies visible pagination stays bounded and contains the requested page whenever it exists, including integer limits.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(100, 1)]
    [InlineData(100, 50)]
    [InlineData(100, 100)]
    [InlineData(100, 101)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Pagination_BoundsVisibleLinks(int count, int requestedPage)
    {
        var pagination = new ListingPaginationViewModel(new ListingSearchPage(Array.Empty<ListingSummary>(), count, requestedPage, 1));
        var pages = pagination.VisiblePageNumbers.ToArray();
        Assert.True(pages.Length <= 5);
        Assert.All(pages, page => Assert.InRange(page, 1, count));
        if (count > 0)
        {
            Assert.Contains(Math.Min(requestedPage, count), pages);
            Assert.Equal(Enumerable.Range(pages[0], pages.Length), pages);
        }
    }
}
