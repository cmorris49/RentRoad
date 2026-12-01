using System.Security.Claims;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;

namespace RentRoad.Tests;

/// <summary>
/// Captures image MVC delegation without database, storage, or configuration access.
/// </summary>
internal sealed class ListingImageServiceStub : IListingImageService
{
    public ListingImage Image { get; } = new()
    {
        ListingImageId = 23, ListingId = 17, ContainerName = "private-container", BlobName = "private-blob",
        ContentType = "image/png", OriginalFileName = "camera.png", SizeBytes = 8, DisplayOrder = 0, IsPrimary = true
    };
    public ListingServiceResult<ListingImage>? MutationResult { get; set; }
    public ListingServiceResult<ListingImageDeletion>? DeleteResult { get; set; }
    public ListingServiceResult<IReadOnlyList<ListingImage>>? MetadataResult { get; set; }
    public ListingServiceResult<IReadOnlyList<ListingImage>>? OrderResult { get; set; }
    public ListingServiceResult<BlobImageDownload>? DownloadResult { get; set; }
    public List<string> Calls { get; } = new();
    public ClaimsPrincipal? Principal { get; private set; }
    public int ListingId { get; private set; }
    public int? ImageId { get; private set; }
    public CancellationToken Token { get; private set; }
    public Stream? UploadedStream { get; private set; }
    public string? ContentType { get; private set; }
    public string? FileName { get; private set; }
    public string? AltText { get; private set; }
    public IReadOnlyList<int>? ImageIds { get; private set; }

    /// <summary>
    /// Captures file input while the stream is open and returns a configured orchestration outcome.
    /// </summary>
    public Task<ListingServiceResult<ListingImage>> UploadAsync(int listingId, ClaimsPrincipal? user, Stream? content, string? contentType,
        string? originalFileName = null, string? altText = null, CancellationToken cancellationToken = default)
    {
        Capture("Upload", listingId, user, cancellationToken);
        UploadedStream = content;
        ContentType = contentType;
        FileName = originalFileName;
        AltText = altText;
        return Task.FromResult(MutationResult ?? ListingServiceResult<ListingImage>.Success(Image));
    }

    /// <summary>
    /// Captures selected IDs and preserves partial-deletion values in the configured result.
    /// </summary>
    public Task<ListingServiceResult<ListingImageDeletion>> DeleteAsync(int listingId, int imageId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Delete", listingId, user, cancellationToken, imageId);
        return Task.FromResult(DeleteResult ?? ListingServiceResult<ListingImageDeletion>.Success(new(imageId, true, true)));
    }

    /// <summary>
    /// Captures primary selection without accepting a primary flag from a form.
    /// </summary>
    public Task<ListingServiceResult<ListingImage>> SetPrimaryAsync(int listingId, int imageId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Primary", listingId, user, cancellationToken, imageId);
        return Task.FromResult(MutationResult ?? ListingServiceResult<ListingImage>.Success(Image));
    }

    /// <summary>
    /// Captures a complete requested order without binding stored display positions.
    /// </summary>
    public Task<ListingServiceResult<IReadOnlyList<ListingImage>>> SetDisplayOrderAsync(int listingId, IReadOnlyList<int>? imageIds,
        ClaimsPrincipal? user, CancellationToken cancellationToken = default)
    {
        Capture("Order", listingId, user, cancellationToken);
        ImageIds = imageIds?.ToArray();
        return Task.FromResult(OrderResult ?? ListingServiceResult<IReadOnlyList<ListingImage>>.Success(new[] { Image }));
    }

    /// <summary>
    /// Supplies only owner-authorized metadata or a configured read failure.
    /// </summary>
    public Task<ListingServiceResult<IReadOnlyList<ListingImage>>> GetImagesAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Read", listingId, user, cancellationToken);
        return Task.FromResult(MetadataResult ?? ListingServiceResult<IReadOnlyList<ListingImage>>.Success(new[] { Image }));
    }

    /// <summary>
    /// Supplies a configured stream or failure without exposing blob lookup parameters to the controller.
    /// </summary>
    public Task<ListingServiceResult<BlobImageDownload>> DownloadAsync(int listingId, int imageId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Download", listingId, user, cancellationToken, imageId);
        return Task.FromResult(DownloadResult ?? ListingServiceResult<BlobImageDownload>.Failure(ListingServiceStatus.NotFound));
    }

    /// <summary>
    /// Records the trusted principal, IDs, and cancellation token used by each action.
    /// </summary>
    private void Capture(string operation, int listingId, ClaimsPrincipal? user, CancellationToken token, int? imageId = null)
    {
        Calls.Add(operation);
        ListingId = listingId;
        if (imageId.HasValue) ImageId = imageId;
        Principal = user;
        Token = token;
        token.ThrowIfCancellationRequested();
    }
}
