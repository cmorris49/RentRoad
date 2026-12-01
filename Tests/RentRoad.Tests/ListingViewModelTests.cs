using System.Globalization;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises CAD presentation and pagination edge cases independently of controllers and storage.
/// </summary>
public sealed class ListingViewModelTests
{
    /// <summary>
    /// Verifies CAD identity and exact cents are retained while number formatting follows the request culture.
    /// </summary>
    [Theory]
    [InlineData("fr-FR", 0L, "CA$0,00")]
    [InlineData("en-US", 1L, "CA$0.01")]
    [InlineData("fr-FR", 123456L, "CA$1\u202f234,56")]
    [InlineData("en-US", long.MaxValue, "CA$92,233,720,368,547,758.07")]
    public void Price_PreservesCentsAndFormatsExplicitCad(string culture, long cents, string formatted)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var price = new ListingPriceViewModel(cents);
            Assert.Equal(cents, price.Cents);
            Assert.Equal(cents / 100m, price.AmountCad);
            Assert.Equal(formatted, price.FormattedAmount);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>
    /// Verifies first, middle, last, empty, and maximum-numbered pages avoid invalid or overflowing links.
    /// </summary>
    [Theory]
    [InlineData(0, 1, 20, 0, null, null)]
    [InlineData(41, 1, 20, 3, null, 2)]
    [InlineData(41, 2, 20, 3, 1, 3)]
    [InlineData(41, 3, 20, 3, 2, null)]
    [InlineData(int.MaxValue, int.MaxValue, 1, int.MaxValue, int.MaxValue - 1, null)]
    public void Pagination_MapsBoundariesWithoutClamping(int count, int pageNumber, int pageSize, int totalPages, int? previous, int? next)
    {
        var model = new ListingPaginationViewModel(new ListingSearchPage(Array.Empty<ListingSummary>(), count, pageNumber, pageSize));
        Assert.Equal(totalPages, model.TotalPages);
        Assert.Equal(previous, model.PreviousPageNumber);
        Assert.Equal(next, model.NextPageNumber);
        Assert.Equal(pageNumber, model.PageNumber);
    }

    /// <summary>
    /// Verifies invalid input values never trigger pagination calculations or silently become valid browse defaults.
    /// </summary>
    [Fact]
    public void InvalidSearch_RetainsValuesWithoutConstructingPagination()
    {
        var input = new ListingSearchInputViewModel { PageSize = 0, PageNumber = -1, SearchText = "retained" };
        var model = new ListingSearchResultsViewModel(input);
        Assert.False(model.HasValidSearch);
        Assert.Null(model.Pagination);
        Assert.Equal(0, model.PageSize);
        Assert.Equal(-1, model.PageNumber);
        Assert.Equal("retained", model.SearchText);
        Assert.Empty(model.Listings);
    }

    /// <summary>
    /// Verifies absent optional filters remain absent in page links and impossible target page numbers are rejected.
    /// </summary>
    [Fact]
    public void PageRouteValues_OmitAbsentFiltersAndPreserveDefaults()
    {
        var model = new ListingSearchInputViewModel();
        var values = model.GetPageRouteValues(2);
        Assert.Equal(3, values.Count);
        Assert.Equal("2", values[nameof(model.PageNumber)]);
        Assert.Equal("20", values[nameof(model.PageSize)]);
        Assert.Equal(nameof(ListingSortOrder.NewestFirst), values[nameof(model.SortOrder)]);
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GetPageRouteValues(0));
    }
}
