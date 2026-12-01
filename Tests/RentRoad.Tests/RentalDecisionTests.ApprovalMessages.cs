using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies atomic approval messages, participant delivery, and database-backed per-action identity.
/// </summary>
public sealed partial class RentalDecisionTests
{
    /// <summary>
    /// Saves one approval message with the immutable rental terms without advancing the rental lifecycle.
    /// </summary>
    /// <returns>Completion of the approval persistence and rendering assertions.</returns>
    [Fact]
    public async Task ApprovalMessage_PersistsVerifiedTermsAndReusesItsConversation()
    {
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        var conversation = (await messaging.GetOrCreateForListingAsync(1, User("renter"))).Value!;
        await messaging.SendAsync(conversation.ConversationId, User("renter"), new("Existing chat", Guid.NewGuid()));
        Assert.True((await Act("approve")).IsSuccess);
        var message = Assert.Single(await context.Messages.AsNoTracking()
            .Where(item => item.RentalRequestId == 1).ToListAsync());
        Assert.Null(message.SenderId);
        Assert.Null(message.ClientMessageId);
        Assert.Equal(RentalMessageEventType.RequestApproved, message.RentalEventType);
        Assert.Equal(conversation.ConversationId, message.ConversationId);
        Assert.Equal((await Stored()).DecisionAtUtc, message.SentAtUtc);
        Assert.Equal(RentalStatus.Approved, (await Stored()).Status);
        Assert.Single(await context.Conversations.ToListAsync());
        var history = (await messaging.GetHistoryAsync(conversation.ConversationId, User("renter"))).Value!.Messages;
        Assert.Equal("Existing chat", history[0].Content);
        var approved = MessageViewModel.FromResult(history[1]).RentalEvent!;
        Assert.Equal("RentRoad · Automatic message", approved.Heading);
        Assert.Contains("Private test listing", approved.Body);
        Assert.Contains("has been approved!", approved.Body);
        Assert.Contains("Dec 10, 2026", approved.Body);
        Assert.Contains("Dec 14, 2026", approved.Body);
        Assert.Contains("5 rental days", approved.Body);
        Assert.Contains("CA$62.50", approved.Body);
        Assert.Contains("Approved total (CAD)", approved.Body);
        Assert.Contains("transactions?tab=renting&requestId=1#rental-1", approved.ActionPath);
    }

    /// <summary>
    /// Counts approval as incoming for the renter and lets only that participant acknowledge the persisted row.
    /// </summary>
    /// <returns>Completion of unread and authorization assertions.</returns>
    [Fact]
    public async Task ApprovalMessage_RecipientUnreadAndNotificationRoutesAreCorrect()
    {
        await Act("approve");
        var message = await context.Messages.SingleAsync();
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        Assert.Equal(1, (await messaging.GetUnreadCountAsync(User("renter"))).Value);
        Assert.Equal(0, (await messaging.GetUnreadCountAsync(User("owner"))).Value);
        Assert.Equal(1, Assert.Single((await messaging.GetInboxAsync(User("renter"))).Value!.Items).UnreadCount);
        Assert.Equal(0, Assert.Single((await messaging.GetInboxAsync(User("owner"))).Value!.Items).UnreadCount);
        Assert.Equal(0, (await messaging.MarkReadThroughAsync(message.ConversationId, User("owner"), message.MessageId)).Value!.NewlyReadCount);
        Assert.Equal(1, (await messaging.GetUnreadCountAsync(User("renter"))).Value);
        Assert.True((await messaging.GetMessageNotificationRouteAsync(message.ConversationId, message.MessageId, User("owner"))).IsSuccess);
        Assert.False((await messaging.GetMessageNotificationRouteAsync(message.ConversationId, message.MessageId, User("renter"))).IsSuccess);
        Assert.False((await messaging.GetHistoryAsync(message.ConversationId, User("other-renter"))).IsSuccess);
        Assert.Equal(1, (await messaging.MarkReadThroughAsync(message.ConversationId, User("renter"), message.MessageId)).Value!.NewlyReadCount);
        Assert.Equal(0, (await messaging.GetUnreadCountAsync(User("renter"))).Value);
    }

    /// <summary>
    /// Retains the original submission event while permitting exactly one later approval event for the same rental.
    /// </summary>
    /// <returns>Completion of per-action identity assertions.</returns>
    [Fact]
    public async Task ApprovalMessage_SubmissionAndApprovalEachPersistOnce()
    {
        var created = await service.CreateAsync(User("renter"), new(1, Day(10), Day(15), ClientRequestId: Guid.NewGuid()));
        Assert.True(created.IsSuccess);
        var id = created.Value!.RentalRequestId;
        Assert.True((await service.ApproveAsync(id, User("owner"))).IsSuccess);
        Assert.True((await service.ApproveAsync(id, User("owner"))).AlreadyApplied);
        var messages = await context.Messages.AsNoTracking().Where(item => item.RentalRequestId == id)
            .OrderBy(item => item.MessageId).ToListAsync();
        Assert.Equal(new[] { RentalMessageEventType.RequestSubmitted, RentalMessageEventType.RequestApproved }, messages.Select(item => item.RentalEventType));
        Assert.Equal(messages[0].ConversationId, messages[1].ConversationId);
        context.Messages.Add(new Message { ConversationId = messages[1].ConversationId, RentalRequestId = id,
            RentalEventType = RentalMessageEventType.RequestApproved, Content = "Duplicate", SentAtUtc = DateTime.UnixEpoch });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    /// <summary>
    /// Rolls back the status update and new conversation if approval-message persistence fails.
    /// </summary>
    /// <returns>Completion of atomic rollback assertions.</returns>
    [Fact]
    public async Task ApprovalMessage_SaveFailureRollsBackApproval()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .AddInterceptors(new ApprovalMessageSaveFailure()).Options;
        await using var failing = new ListingTestDbContext(options);
        var result = await Service(failing).ApproveAsync(1, User("owner"));
        Assert.Equal(RentalRequestServiceStatus.PersistenceFailed, result.Status);
        Assert.Equal(RentalStatus.Pending, (await Stored()).Status);
        Assert.Null((await Stored()).DecisionAtUtc);
        Assert.Empty(await context.Messages.ToListAsync());
        Assert.Empty(await context.Conversations.ToListAsync());
    }

    /// <summary>
    /// Creates no message for unauthorized approval, blocked availability, decline or cancellation.
    /// </summary>
    /// <param name="scenario">The failure or nonapproval operation to exercise.</param>
    /// <returns>Completion of the no-message assertions.</returns>
    [Theory]
    [InlineData("unauthorized")]
    [InlineData("blocked")]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task ApprovalMessage_FailedOrOtherDecisionsCreateNoEvent(string scenario)
    {
        if (scenario == "blocked")
        {
            context.AvailabilityBlocks.Add(new AvailabilityBlock { ListingId = 1, StartDate = Day(10), EndDate = Day(11) });
            await context.SaveChangesAsync();
        }

        var result = scenario switch
        {
            "unauthorized" => await service.ApproveAsync(1, User("renter")),
            "blocked" => await Act("approve"),
            _ => await Act(scenario)
        };
        Assert.Equal(scenario is "decline" or "cancel", result.IsSuccess);
        Assert.Empty(await context.Messages.ToListAsync());
        Assert.Empty(await context.Conversations.ToListAsync());
    }

    /// <summary>
    /// Preserves exactly one approval event when commit confirmation is lost with or without provider retry.
    /// </summary>
    /// <param name="retry">Whether to retry the complete operation through the provider strategy.</param>
    /// <returns>Completion of commit-recovery assertions.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovalMessage_CommitRecoveryDoesNotDuplicate(bool retry)
    {
        commitFailure.Enabled = true;
        if (retry)
        {
            commitFailure.Failure = new TimeoutException("Synthetic lost commit acknowledgment");
        }

        await using var database = new ListingTestDbContext(Options(retry));
        var result = await Service(database).ApproveAsync(1, User("owner"));
        Assert.True(result.IsSuccess);
        Assert.True(result.AlreadyApplied);
        Assert.True((await Act("approve")).AlreadyApplied);
        var saved = Assert.Single(await context.Messages.ToListAsync());
        Assert.Equal(RentalMessageEventType.RequestApproved, saved.RentalEventType);
        Assert.Equal(RentalStatus.Approved, (await Stored()).Status);
    }

    /// <summary>
    /// Rejects ordinary user messages carrying approval identity and undefined trusted event types.
    /// </summary>
    /// <param name="eventType">The invalid event marker to submit directly to the isolated database.</param>
    /// <returns>Completion of the database constraint assertion.</returns>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task ApprovalMessage_DatabaseRejectsSpoofedEventType(int eventType)
    {
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        var conversation = (await messaging.GetOrCreateForListingAsync(1, User("renter"))).Value!;
        context.Messages.Add(new Message
        {
            ConversationId = conversation.ConversationId,
            SenderId = "renter",
            Content = "Forged approval",
            RentalEventType = (RentalMessageEventType)eventType,
            SentAtUtc = DateTime.UnixEpoch
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    /// <summary>
    /// Fails only the approval-message save after the service's conditional status update.
    /// </summary>
    private sealed class ApprovalMessageSaveFailure : SaveChangesInterceptor
    {
        /// <summary>
        /// Injects a private fixture failure before message persistence.
        /// </summary>
        /// <param name="eventData">The private context save event.</param>
        /// <param name="result">The existing interception result.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The unchanged interception result when no approval message is being saved.</returns>
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Message>().Any(entry =>
                entry.State == EntityState.Added && entry.Entity.RentalEventType == RentalMessageEventType.RequestApproved))
            {
                throw new DbUpdateException("Synthetic approval message failure");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
