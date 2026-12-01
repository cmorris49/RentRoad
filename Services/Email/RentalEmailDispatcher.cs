using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;

namespace RentRoad.Services.Email;

/// <summary>
/// Claims durable post-commit intents and sends bounded event-only mail with a stable SMTP message identity.
/// </summary>
public sealed class RentalEmailDispatcher(
    ApplicationDbContext database,
    IOutboundEmailSender sender,
    PublicAppLinks links,
    IOptions<OutboundEmailOptions> options,
    TimeProvider clock,
    ILogger<RentalEmailDispatcher> logger,
    LinkGenerator routes)
{
    public const int MAX_ATTEMPTS = 5;

    /// <summary>
    /// Atomically leases one eligible delivery, validates all trusted relationships and records its safe outcome.
    /// </summary>
    /// <param name="cancellationToken">The worker shutdown token.</param>
    /// <returns>Whether an eligible intent was processed.</returns>
    public async Task<bool> ProcessOneAsync(CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled || !options.Value.RentalNotificationsEnabled)
        {
            return false;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        await database.RentalEmailNotifications.Where(item => item.State == RentalEmailState.Pending
            && item.Attempts >= MAX_ATTEMPTS
            && (item.LeaseExpiresAtUtc == null
            || item.LeaseExpiresAtUtc <= now))
            .ExecuteUpdateAsync(
            set => set.SetProperty(
                item => item.State,
                RentalEmailState.Exhausted),
            cancellationToken);
        var eligible = database.RentalEmailNotifications.Where(item => item.State == RentalEmailState.Pending
            && item.Attempts < MAX_ATTEMPTS
            && item.NextAttemptAtUtc <= now
            && (item.LeaseExpiresAtUtc == null
            || item.LeaseExpiresAtUtc <= now));
        var id = await eligible.OrderBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.MessageId)
            .Select(item => (int?)item.MessageId)
            .FirstOrDefaultAsync(cancellationToken);
        if (id is null)
        {
            return false;
        }

        var lease = Guid.NewGuid();
        var claimed = await eligible.Where(item => item.MessageId == id.Value)
            .ExecuteUpdateAsync(
            set => set.SetProperty(
                item => item.LeaseId,
                lease)
            .SetProperty(
                item => item.LeaseExpiresAtUtc,
                now.AddMinutes(2))
            .SetProperty(
                item => item.Attempts,
                item => item.Attempts + 1),
            cancellationToken);
        if (claimed == 0)
        {
            return true;
        }

        var intent = await database.RentalEmailNotifications.AsNoTracking()
            .Include(item => item.Recipient)
            .Include(item => item.Message)
            .ThenInclude(message => message.RentalRequest)
            .Include(item => item.Message)
            .ThenInclude(message => message.Conversation)
            .ThenInclude(conversation => conversation.Listing)
            .SingleAsync(
            item => item.MessageId == id.Value
            && item.LeaseId == lease,
            cancellationToken);
        var message = intent.Message;
        var request = message.RentalRequest;
        var submitted = message.RentalEventType == RentalMessageEventType.RequestSubmitted;
        var intendedRecipient = submitted ? message.Conversation.Listing.OwnerId : request?.RenterId;
        var valid = message.SenderId is null
            && request is not null
            && message.RentalEventType is RentalMessageEventType.RequestSubmitted or RentalMessageEventType.RequestApproved
            && message.Conversation.ListingId == request.ListingId
            && message.Conversation.RenterId == request.RenterId
            && intendedRecipient == intent.RecipientId
            && intent.Recipient.EmailConfirmed
            && !string.IsNullOrEmpty(intent.Recipient.Email);
        var state = RentalEmailState.Suppressed;
        var delivered = false;
        if (!valid)
        {
            logger.LogWarning("Rental email {MessageId} was suppressed: Reason={Reason}.", id.Value,
                !intent.Recipient.EmailConfirmed ? "RecipientEmailUnconfirmed"
                : string.IsNullOrEmpty(intent.Recipient.Email) ? "RecipientEmailMissing" : "InvalidEventRelationships");
        }
        if (valid)
        {
            try
            {
                var eventData = new RentalRequestMessage(
                    request!.RentalRequestId,
                    message.Content,
                    request.StartDate,
                    request.EndDate,
                    request.TotalPriceCents,
                    submitted
                    ? RentalStatus.Pending
                    : RentalStatus.Approved,
                    submitted,
                    message.RentalEventType);
                var path = routes.GetPathByAction("Transactions", "Rentals",
                    new { tab = submitted ? "incoming" : "renting", requestId = request.RentalRequestId });
                var link = path is null ? null : links.Build(path + "#rental-" + request.RentalRequestId);
                var result = link is null
                    ? EmailSendResult.NotConfigured
                    : await sender.SendAsync(
                    new OutboundEmail
                    {
                        Recipient = intent.Recipient.Email!,
                        Subject = SharedResource.Get(submitted
                            ? "Email.RequestSubject"
                            : "Email.ApprovedSubject"),
                        Text = SharedResource.Get("Common.BrandName") + "\n\n" + RentalEventText.Summary(eventData) + "\n" + SharedResource.Get(
                            "Availability.DateRange",
                            request.StartDate,
                            request.EndDate.AddDays(-1)) + "\n\n" + SharedResource.Get("Email.RecipientSignInHint")
                            + "\n" + SharedResource.Get("Email.ViewRental") + "\n" + link,
                        MessageId = $"rentroad-rental-{message.MessageId}@{links.Origin()!.DnsSafeHost}"
                    },
                    cancellationToken);
                delivered = result == EmailSendResult.Delivered;
                if (delivered)
                {
                    logger.LogInformation("Rental email {MessageId} was accepted by SMTP; recipient mailbox delivery is not verified.", id.Value);
                }
                else
                {
                    logger.LogWarning("Rental email {MessageId} was not accepted by SMTP: Result={Result}; LinkConfigured={LinkConfigured}.",
                        id.Value, result, link is not null);
                }
                state = delivered
                    ? RentalEmailState.Sent
                    : intent.Attempts >= MAX_ATTEMPTS
                    ? RentalEmailState.Exhausted
                    : RentalEmailState.Pending;
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Rental email {MessageId} was unavailable ({FailureType}).",
                    id.Value,
                    exception.GetType().Name);
                state = intent.Attempts >= MAX_ATTEMPTS ? RentalEmailState.Exhausted : RentalEmailState.Pending;
            }
        }

        await database.RentalEmailNotifications.Where(item => item.MessageId == id.Value
            && item.LeaseId == lease)
            .ExecuteUpdateAsync(
            set => set.SetProperty(
                item => item.State,
                state)
            .SetProperty(
                item => item.LeaseId,
                (Guid?)null)
            .SetProperty(
                item => item.LeaseExpiresAtUtc,
                (DateTime?)null)
            .SetProperty(
                item => item.SentAtUtc,
                delivered
                ? clock.GetUtcNow().UtcDateTime
                : (DateTime?)null)
            .SetProperty(
                item => item.NextAttemptAtUtc,
                now.AddSeconds(Math.Min(
                        3600,
                        30 * Math.Pow(
                            2,
                            intent.Attempts)))),
            cancellationToken);
        logger.LogInformation("Rental email {MessageId} completed with delivery state {State}.", id.Value, state);
        return true;
    }
}
