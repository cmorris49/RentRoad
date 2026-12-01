using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Checks ordering and state presentation without duplicating persistence or storage rules.</summary>
public sealed class ListingImagePresentationTests
{
    /// <summary>Moves adjacent cards using current server order rather than a failed or tampered submitted permutation.</summary>
    [Fact]
    public void Movement_BuildsCompletePermutationsFromCurrentMetadata()
    {
        var images = new[] { new ListingImage { ListingImageId = 3, DisplayOrder = 2 }, new ListingImage { ListingImageId = 1 }, new ListingImage { ListingImageId = 2, DisplayOrder = 1 } };
        var model = new ListingImageManagementViewModel(7, images, order: new ListingImageOrderViewModel { ImageIds = new() { 999, 999 } });
        Assert.Equal(new[] { 2, 1, 3 }, model.GetOrderAfterMove(0, 1));
        Assert.Equal(new[] { 1, 3, 2 }, model.GetOrderAfterMove(2, -1));
        Assert.Equal(new[] { 1, 2, 3 }, model.Images.Select(image => image.Image.ListingImageId));
        Assert.Equal(new[] { 999, 999 }, model.ImageIds);
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GetOrderAfterMove(0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GetOrderAfterMove(2, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GetOrderAfterMove(1, 0));
    }

    /// <summary>Displays actual configurable limits and makes archived/final-image restrictions visible without replacing service authorization.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft, true, true)]
    [InlineData(ListingStatus.Published, true, false)]
    [InlineData(ListingStatus.Unavailable, true, false)]
    [InlineData(ListingStatus.Archived, true, true)]
    public void StatePresentation_MatchesExistingReadOnlyAndLastImageRules(ListingStatus status, bool canEdit, bool canDelete)
    {
        var model = new ListingImageManagementViewModel(7, new[] { new ListingImage { ListingImageId = 1 } }) { Status = status, MaxImageSizeBytes = 5 * 1024 * 1024 };
        Assert.Equal(canEdit, model.CanEdit);
        Assert.Equal(canDelete, model.CanDeleteImages);
        Assert.Equal("5 MiB", model.MaxImageSizeLabel);
        var small = new ListingImageManagementViewModel(7, Array.Empty<ListingImage>()) { MaxImageSizeBytes = 16 };
        Assert.Equal("16 bytes", small.MaxImageSizeLabel);
    }
}
