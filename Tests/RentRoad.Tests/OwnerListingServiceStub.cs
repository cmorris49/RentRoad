using System.Security.Claims;
using RentRoad.Models;
using RentRoad.Services.Listings;

namespace RentRoad.Tests;

/// <summary>
/// Captures owner-controller delegation while inheriting rejection of unintended availability operations.
/// </summary>
internal sealed class OwnerListingServiceStub : PublicListingServiceStub
{
    public Listing Current { get; set; } = new() { ListingId = 17, OwnerId = "server-owner", Title = "Stored title" };
    public IReadOnlyList<Listing> OwnerRows { get; set; } = Array.Empty<Listing>();
    public ListingServiceResult<Listing>? CreateResult { get; set; }
    public ListingServiceResult<Listing>? UpdateResult { get; set; }
    public ListingServiceResult<Listing>? PublishResult { get; set; }
    public ListingServiceResult<Listing>? ArchiveResult { get; set; }
    public ListingServiceResult<Listing>? ReadResult { get; set; }
    public ListingServiceResult<IReadOnlyList<Listing>>? OwnerResult { get; set; }
    public List<string> Calls { get; } = new();
    public ClaimsPrincipal? Principal { get; private set; }
    public CancellationToken OwnerCancellationToken { get; private set; }
    public ListingUpdate? SubmittedDetails { get; private set; }
    public int? SelectedId { get; private set; }

    /// <summary>
    /// Captures the authenticated principal rather than a submitted ownership identifier.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> CreateDraftAsync(ClaimsPrincipal? user, ListingUpdate? details,
        CancellationToken cancellationToken = default)
    {
        Capture("Create", user, cancellationToken);
        SubmittedDetails = details;
        return Task.FromResult(CreateResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Captures owner-scoped single-listing reads for edit display and failure hydration.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> GetOwnerListingAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Read", user, cancellationToken, listingId);
        return Task.FromResult(ReadResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Captures the route-selected listing and explicitly mapped scalar details.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> UpdateAsync(int listingId, ClaimsPrincipal? user, ListingUpdate? details,
        CancellationToken cancellationToken = default)
    {
        Capture("Update", user, cancellationToken, listingId);
        SubmittedDetails = details;
        return Task.FromResult(UpdateResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Captures a publication request for saved data without a separate controller-side validation pass.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> PublishAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Publish", user, cancellationToken, listingId);
        return Task.FromResult(PublishResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Captures archival without exposing a hard-delete operation.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> ArchiveAsync(int listingId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Archive", user, cancellationToken, listingId);
        return Task.FromResult(ArchiveResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Returns current-user listing rows in their supplied service order.
    /// </summary>
    public override Task<ListingServiceResult<IReadOnlyList<Listing>>> GetOwnerListingsAsync(ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("Index", user, cancellationToken);
        return Task.FromResult(OwnerResult ?? ListingServiceResult<IReadOnlyList<Listing>>.Success(OwnerRows));
    }

    /// <summary>
    /// Records operation inputs and preserves cancellation semantics.
    /// </summary>
    private void Capture(string operation, ClaimsPrincipal? user, CancellationToken token, int? id = null)
    {
        Calls.Add(operation);
        Principal = user;
        OwnerCancellationToken = token;
        SelectedId = id;
        token.ThrowIfCancellationRequested();
    }
}
