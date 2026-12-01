using System.Security.Claims;
using RentRoad.Models;
using RentRoad.Services.Listings;

namespace RentRoad.Tests;

/// <summary>
/// Supplies public projections to controller tests and fails any unintended management operation.
/// </summary>
internal class PublicListingServiceStub : IListingService
{
    /// <summary>
    /// Rejects deletion unless a focused test supplies a management implementation.
    /// </summary>
    /// <param name="listingId">The selected listing.</param>
    /// <param name="user">The authenticated test principal.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No result because deletion is outside this read stub.</returns>
    public virtual Task<ListingServiceResult<bool>> DeleteAsync(int listingId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public bool IsOwner { get; set; }
    /// <summary>Returns configured ownership without loading an entity or querying a database.</summary>
    public Task<bool> IsOwnedByAsync(int listingId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => Task.FromResult(IsOwner);

    /// <summary>Allows focused editor stubs to replace non-mutating publication validation.</summary>
    public virtual Task<ListingServiceResult<bool>> ValidateProposedForPublicationAsync(int listingId, System.Security.Claims.ClaimsPrincipal? user,
        ListingUpdate details, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects loading private availability from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> GetOwnerAvailabilityAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended whole-window replacement from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> ReplaceAvailabilityWindowsAsync(int listingId, ClaimsPrincipal? user,
        IReadOnlyList<ListingAvailabilityPeriod>? windows, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Returns the configured public selection and records how often Home requests it.
    /// </summary>
    /// <param name="cancellationToken">The request's cancellation token.</param>
    /// <returns>The configured public listing summaries.</returns>
    public Task<IReadOnlyList<ListingSummary>> GetPopularListingsAsync(CancellationToken cancellationToken = default)
    {
        PopularCalls++;

        return Task.FromResult(PopularListings);
    }

    public int PopularCalls { get; private set; }

    /// <summary>Returns controlled same-category cards without accessing storage or a database.</summary>
    public Task<IReadOnlyList<ListingSummary>> GetSimilarListingsAsync(int listingId, CancellationToken cancellationToken = default) => Task.FromResult(SimilarListings);

    public IReadOnlyList<ListingSummary> PopularListings { get; set; } = Array.Empty<ListingSummary>();
    public IReadOnlyList<ListingSummary> SimilarListings { get; set; } = Array.Empty<ListingSummary>();

    public ListingSearchParameters? SearchParameters { get; private set; }
    public int? DetailsId { get; private set; }
    public CancellationToken LastCancellationToken { get; private set; }
    public int SearchCalls { get; private set; }
    public int DetailsCalls { get; private set; }
    public Exception? SearchException { get; set; }
    public ListingServiceResult<ListingSearchPage> SearchResult { get; set; } = ListingServiceResult<ListingSearchPage>.Success(
        new ListingSearchPage(Array.Empty<ListingSummary>(), 0, 1, ListingSearchParameters.DEFAULT_PAGE_SIZE));
    public ListingServiceResult<ListingDetails> DetailsResult { get; set; } = ListingServiceResult<ListingDetails>.Failure(ListingServiceStatus.NotFound);

    /// <summary>
    /// Captures search inputs and cancellation without querying a database.
    /// </summary>
    public Task<ListingServiceResult<ListingSearchPage>> SearchPublishedAsync(ListingSearchParameters? parameters = null,
        CancellationToken cancellationToken = default)
    {
        SearchCalls++;
        SearchParameters = parameters;
        LastCancellationToken = cancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        if (SearchException is not null)
        {
            throw SearchException;
        }
        return Task.FromResult(SearchResult);
    }

    /// <summary>
    /// Captures the requested listing ID and returns only a configured public result.
    /// </summary>
    public Task<ListingServiceResult<ListingDetails>> GetPublishedDetailsAsync(int listingId, CancellationToken cancellationToken = default)
    {
        DetailsCalls++;
        DetailsId = listingId;
        LastCancellationToken = cancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(DetailsResult);
    }

    /// <summary>
    /// Rejects unintended draft creation from public listing actions.
    /// </summary>
    public Task<ListingServiceResult<Listing>> CreateDraftAsync(ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended draft-with-details creation from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> CreateDraftAsync(ClaimsPrincipal? user, ListingUpdate? details,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects loading a private owner listing from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> GetOwnerListingAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended listing modification from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> UpdateAsync(int listingId, ClaimsPrincipal? user, ListingUpdate? details,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended publication validation from public listing actions.
    /// </summary>
    public Task<ListingServiceResult<Listing>> ValidateForPublicationAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended publication from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> PublishAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended archival from public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<Listing>> ArchiveAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects loading private owner listings for public listing actions.
    /// </summary>
    public virtual Task<ListingServiceResult<IReadOnlyList<Listing>>> GetOwnerListingsAsync(ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended availability-window creation.
    /// </summary>
    public virtual Task<ListingServiceResult<AvailabilityWindow>> CreateAvailabilityWindowAsync(int listingId, ClaimsPrincipal? user,
        ListingAvailabilityPeriod? period, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended availability-window updates.
    /// </summary>
    public virtual Task<ListingServiceResult<AvailabilityWindow>> UpdateAvailabilityWindowAsync(int listingId, int windowId, ClaimsPrincipal? user,
        ListingAvailabilityPeriod? period, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended availability-window deletion.
    /// </summary>
    public virtual Task<ListingServiceResult<AvailabilityWindow>> RemoveAvailabilityWindowAsync(int listingId, int windowId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended availability-block creation.
    /// </summary>
    public virtual Task<ListingServiceResult<AvailabilityBlock>> CreateAvailabilityBlockAsync(int listingId, ClaimsPrincipal? user,
        ListingAvailabilityBlockUpdate? details, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended availability-block updates.
    /// </summary>
    public virtual Task<ListingServiceResult<AvailabilityBlock>> UpdateAvailabilityBlockAsync(int listingId, int blockId, ClaimsPrincipal? user,
        ListingAvailabilityBlockUpdate? details, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>
    /// Rejects unintended availability-block deletion.
    /// </summary>
    public virtual Task<ListingServiceResult<AvailabilityBlock>> RemoveAvailabilityBlockAsync(int listingId, int blockId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
