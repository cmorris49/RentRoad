using System.Security.Claims;
using RentRoad.Models;
using RentRoad.Services.Listings;

namespace RentRoad.Tests;

/// <summary>
/// Captures only availability service operations while rejecting unrelated listing mutations through the base stub.
/// </summary>
internal sealed class AvailabilityServiceStub : PublicListingServiceStub
{
    public Listing Current { get; } = new()
    {
        ListingId = 17, OwnerId = "private-owner", Title = "private-title",
        AvailabilityWindows = new List<AvailabilityWindow>
        {
            new() { AvailabilityWindowId = 23, ListingId = 17, StartDate = new(2026, 12, 1), EndDate = new(2027, 1, 1) }
        },
        AvailabilityBlocks = new List<AvailabilityBlock>
        {
            new() { AvailabilityBlockId = 29, ListingId = 17, StartDate = new(2026, 12, 10), EndDate = new(2026, 12, 12), Reason = "Private maintenance" }
        }
    };
    public ListingServiceResult<Listing>? ReadResult { get; set; }
    public ListingServiceResult<Listing>? ReplacementResult { get; set; }
    public ListingServiceResult<AvailabilityWindow>? WindowResult { get; set; }
    public ListingServiceResult<AvailabilityBlock>? BlockResult { get; set; }
    public List<string> Calls { get; } = new();
    public ClaimsPrincipal? Principal { get; private set; }
    public CancellationToken Token { get; private set; }
    public int ListingId { get; private set; }
    public int? RecordId { get; private set; }
    public ListingAvailabilityPeriod? Period { get; private set; }
    public ListingAvailabilityBlockUpdate? Block { get; private set; }
    public IReadOnlyList<ListingAvailabilityPeriod>? Replacement { get; private set; }

    /// <summary>
    /// Supplies the owner-only availability snapshot without querying any external service.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> GetOwnerAvailabilityAsync(int listingId, ClaimsPrincipal? user, CancellationToken cancellationToken = default)
    {
        Capture("Read", listingId, user, cancellationToken);
        return Task.FromResult(ReadResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Captures only proposed replacement periods, never listing scalar details.
    /// </summary>
    public override Task<ListingServiceResult<Listing>> ReplaceAvailabilityWindowsAsync(int listingId, ClaimsPrincipal? user,
        IReadOnlyList<ListingAvailabilityPeriod>? windows, CancellationToken cancellationToken = default)
    {
        Capture("ReplaceWindows", listingId, user, cancellationToken);
        Replacement = windows?.ToArray();
        return Task.FromResult(ReplacementResult ?? ListingServiceResult<Listing>.Success(Current));
    }

    /// <summary>
    /// Captures window creation dates and trusted ownership context.
    /// </summary>
    public override Task<ListingServiceResult<AvailabilityWindow>> CreateAvailabilityWindowAsync(int listingId, ClaimsPrincipal? user,
        ListingAvailabilityPeriod? period, CancellationToken cancellationToken = default)
    {
        Capture("CreateWindow", listingId, user, cancellationToken);
        Period = period;
        return Task.FromResult(WindowResult ?? ListingServiceResult<AvailabilityWindow>.Success(Current.AvailabilityWindows.First()));
    }

    /// <summary>
    /// Captures route-selected window updates without accepting child IDs in form data.
    /// </summary>
    public override Task<ListingServiceResult<AvailabilityWindow>> UpdateAvailabilityWindowAsync(int listingId, int windowId, ClaimsPrincipal? user,
        ListingAvailabilityPeriod? period, CancellationToken cancellationToken = default)
    {
        Capture("UpdateWindow", listingId, user, cancellationToken, windowId);
        Period = period;
        return Task.FromResult(WindowResult ?? ListingServiceResult<AvailabilityWindow>.Success(Current.AvailabilityWindows.First()));
    }

    /// <summary>
    /// Captures removal of one route-selected window.
    /// </summary>
    public override Task<ListingServiceResult<AvailabilityWindow>> RemoveAvailabilityWindowAsync(int listingId, int windowId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("RemoveWindow", listingId, user, cancellationToken, windowId);
        return Task.FromResult(WindowResult ?? ListingServiceResult<AvailabilityWindow>.Success(Current.AvailabilityWindows.First()));
    }

    /// <summary>
    /// Captures private block creation data without storage or user IDs.
    /// </summary>
    public override Task<ListingServiceResult<AvailabilityBlock>> CreateAvailabilityBlockAsync(int listingId, ClaimsPrincipal? user,
        ListingAvailabilityBlockUpdate? details, CancellationToken cancellationToken = default)
    {
        Capture("CreateBlock", listingId, user, cancellationToken);
        Block = details;
        return Task.FromResult(BlockResult ?? ListingServiceResult<AvailabilityBlock>.Success(Current.AvailabilityBlocks.First()));
    }

    /// <summary>
    /// Captures route-selected block edits and their optional private reason.
    /// </summary>
    public override Task<ListingServiceResult<AvailabilityBlock>> UpdateAvailabilityBlockAsync(int listingId, int blockId, ClaimsPrincipal? user,
        ListingAvailabilityBlockUpdate? details, CancellationToken cancellationToken = default)
    {
        Capture("UpdateBlock", listingId, user, cancellationToken, blockId);
        Block = details;
        return Task.FromResult(BlockResult ?? ListingServiceResult<AvailabilityBlock>.Success(Current.AvailabilityBlocks.First()));
    }

    /// <summary>
    /// Captures removal of one route-selected private block.
    /// </summary>
    public override Task<ListingServiceResult<AvailabilityBlock>> RemoveAvailabilityBlockAsync(int listingId, int blockId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        Capture("RemoveBlock", listingId, user, cancellationToken, blockId);
        return Task.FromResult(BlockResult ?? ListingServiceResult<AvailabilityBlock>.Success(Current.AvailabilityBlocks.First()));
    }

    /// <summary>
    /// Records service arguments and preserves request cancellation.
    /// </summary>
    private void Capture(string operation, int listingId, ClaimsPrincipal? user, CancellationToken token, int? recordId = null)
    {
        Calls.Add(operation);
        ListingId = listingId;
        Principal = user;
        Token = token;
        if (recordId.HasValue) RecordId = recordId;
        token.ThrowIfCancellationRequested();
    }
}
