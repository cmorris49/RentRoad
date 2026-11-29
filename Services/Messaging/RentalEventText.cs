using RentRoad.Models.Enums;

namespace RentRoad.Services.Messaging;

/// <summary>
/// Shares trusted rental-event wording and exact participant routes between in-app cards and email.
/// </summary>
public static class RentalEventText
{
    /// <summary>
    /// Describes the existing trusted event from the intended participant's perspective.
    /// </summary>
    /// <param name="message">The authorized event and immutable rental terms.</param>
    /// <returns>The localized event summary.</returns>
    public static string Summary(RentalRequestMessage message)
    {
        var title = string.IsNullOrWhiteSpace(message.ListingTitle)
            ? SharedResource.Get("MyListings.Untitled")
            : message.ListingTitle;
        var approved = message.EventType == RentalMessageEventType.RequestApproved;
        var key = approved
            ? message.IsOwner
            ? "RentalEvent.OwnerApproved"
            : "RentalEvent.RenterApproved"
            : message.IsOwner
            ? "RentalEvent.OwnerSummary"
            : message.Status == RentalStatus.Pending
            ? "RentalEvent.RenterPending"
            : "RentalEvent.RenterReceived";
        return SharedResource.Get(key, title);
    }

    /// <summary>
    /// Resolves an exact rental deep link without accepting any client-supplied return destination.
    /// </summary>
    /// <param name="requestId">The trusted rental identity.</param>
    /// <param name="owner">Whether the recipient owns the listing.</param>
    /// <returns>The existing participant-specific local route.</returns>
    public static string ActionPath(
        int requestId,
        bool owner) => $"/rentals/transactions?tab={(owner
    ? "incoming"
    : "renting")}&requestId={requestId}#rental-{requestId}";
}
