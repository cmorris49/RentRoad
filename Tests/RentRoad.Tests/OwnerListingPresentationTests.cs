using System.Globalization;
using System.Text.Json;
using RentRoad.Models;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Checks exact CAD input conversion and narrow owner image projections independently of Azure or web hosting.</summary>
public sealed class OwnerListingPresentationTests
{
    /// <summary>Round-trips blank, zero, fractional-dollar and maximum integer-cent values without floating point.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("0", 0L)]
    [InlineData("0.01", 1L)]
    [InlineData("19.99", 1999L)]
    [InlineData("92233720368547758.07", long.MaxValue)]
    public void CadInput_PreservesExactCents(string? amount, long? cents)
    {
        var value = amount is null ? (decimal?)null : decimal.Parse(amount, CultureInfo.InvariantCulture);
        var input = new ListingCreateViewModel { DailyPriceCad = value };
        Assert.Equal(cents, input.ToServiceUpdate().DailyPriceCents);
        Assert.Equal(value, input.DailyPriceCad);
        var edit = new ListingEditViewModel(new Listing { DailyPriceCents = cents });
        Assert.Equal(value, edit.DailyPriceCad);
    }

    /// <summary>Rejects fractional cents and overflow without rounding or losing the previous valid value.</summary>
    [Theory]
    [InlineData("1.001")]
    [InlineData("92233720368547758.08")]
    [InlineData("-92233720368547758.09")]
    public void CadInput_RejectsUnrepresentableAmounts(string amount)
    {
        var input = new ListingFormViewModel { DailyPriceCents = 1999 };
        Assert.Throws<FormatException>(() => input.DailyPriceCad = decimal.Parse(amount, CultureInfo.InvariantCulture));
        Assert.Equal(1999, input.DailyPriceCents);
    }

    /// <summary>Chooses the primary thumbnail first and never includes ownership or private storage identifiers in the response contract.</summary>
    [Fact]
    public void OwnerThumbnail_UsesSafeImageMetadataAndDeterministicOrdering()
    {
        var listing = new Listing { OwnerId = "private-owner", Images = new[]
        {
            new ListingImage { ListingImageId = 3, DisplayOrder = 0, BlobName = "private-blob", ContainerName = "private-container" },
            new ListingImage { ListingImageId = 8, DisplayOrder = 9, IsPrimary = true, ContentType = "image/jpeg", AltText = "Primary photo" }
        } };
        var summary = OwnerListingSummaryViewModel.FromListing(listing);
        Assert.Equal(8, summary.CoverImage!.ListingImageId);
        var json = JsonSerializer.Serialize(summary);
        Assert.DoesNotContain("private-owner", json);
        Assert.DoesNotContain("BlobName", json);
        Assert.DoesNotContain("ContainerName", json);
        listing.Images.Single(image => image.ListingImageId == 8).IsPrimary = false;
        Assert.Equal(3, OwnerListingSummaryViewModel.FromListing(listing).CoverImage!.ListingImageId);
        Assert.Null(OwnerListingSummaryViewModel.FromListing(new Listing()).CoverImage);
    }
}
