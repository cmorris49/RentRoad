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

/// <summary>Verifies Task 12E event persistence, participant presentation, authorization and rollback.</summary>
public sealed partial class RentalRequestServiceTests
{
    /// <summary>Saves one authorless event with the verified terms and reuses its new pair on duplicate submissions.</summary>
    [Fact]
    public async Task RequestEvent_NewPairAndRetry_KeepOneTrustedMessage()
    {
        var first = await service.CreateAsync(Renter(), Input());
        var retry = await service.CreateAsync(Renter(), Input());
        var message = Assert.Single(await context.Messages.AsNoTracking().ToListAsync());
        Assert.Single(await context.Conversations.AsNoTracking().ToListAsync());
        Assert.Null(message.SenderId);
        Assert.Null(message.ClientMessageId);
        Assert.Equal(first.Value!.RentalRequestId, message.RentalRequestId);
        Assert.Equal("Test camera", message.Content);
        Assert.True(retry.AlreadyPending);
        Assert.Equal(first.Value.CreatedAtUtc, message.SentAtUtc);
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        var owner = Assert.Single((await messaging.GetHistoryAsync(message.ConversationId, Renter("owner"))).Value!.Messages);
        var renter = Assert.Single((await messaging.GetHistoryAsync(message.ConversationId, Renter())).Value!.Messages);
        Assert.False(owner.IsMine);
        Assert.False(renter.IsMine);
        Assert.Equal(string.Empty, owner.SenderDisplayName);
        Assert.Equal(6250, owner.RentalEvent!.TotalPriceCents);
        Assert.Equal(Day(10), owner.RentalEvent.StartDate);
        Assert.Equal(Day(15), owner.RentalEvent.EndDate);
        Assert.Equal(RentalStatus.Pending, owner.RentalEvent.Status);
        var ownerView = MessageViewModel.FromResult(owner).RentalEvent!;
        var renterView = MessageViewModel.FromResult(renter).RentalEvent!;
        Assert.Contains("transactions?tab=incoming&requestId=" + message.RentalRequestId, ownerView.ActionPath);
        Assert.Contains("transactions?tab=renting&requestId=" + message.RentalRequestId, renterView.ActionPath);
        Assert.Contains("Dec 14, 2026", ownerView.Details.Select(detail => detail.Value));
        Assert.Contains("5 rental days", ownerView.Details.Select(detail => detail.Value));
        Assert.Contains("awaiting", renterView.Summary);
    }

    /// <summary>Preserves existing text and its retry token while placing the event after it in the existing pair.</summary>
    [Fact]
    public async Task RequestEvent_ExistingConversation_PreservesNormalMessaging()
    {
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        var conversation = (await messaging.GetOrCreateForListingAsync(1, Renter())).Value!;
        var token = Guid.NewGuid();
        var chat = await messaging.SendAsync(conversation.ConversationId, Renter(), new("System · Rental request", token));
        await service.CreateAsync(Renter(), Input());
        var history = (await messaging.GetHistoryAsync(conversation.ConversationId, Renter())).Value!.Messages;
        Assert.Equal(2, history.Count);
        Assert.Equal(chat.Value!.MessageId, history[0].MessageId);
        Assert.Null(history[0].RentalEvent);
        Assert.NotNull(history[1].RentalEvent);
        Assert.Single(await context.Conversations.AsNoTracking().ToListAsync());
        var retry = await messaging.SendAsync(conversation.ConversationId, Renter(), new("System · Rental request", token));
        Assert.True(retry.AlreadyApplied);
        Assert.Equal(2, await context.Messages.CountAsync());
    }

    /// <summary>Counts and acknowledges the owner recipient only and refuses private history and notification routes.</summary>
    [Fact]
    public async Task RequestEvent_UnreadAndRoute_AreParticipantScoped()
    {
        await service.CreateAsync(Renter(), Input());
        var message = await context.Messages.SingleAsync();
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        Assert.Equal(1, (await messaging.GetUnreadCountAsync(Renter("owner"))).Value);
        Assert.Equal(0, (await messaging.GetUnreadCountAsync(Renter())).Value);
        Assert.Equal(1, Assert.Single((await messaging.GetInboxAsync(Renter("owner"))).Value!.Items).UnreadCount);
        Assert.Equal(0, Assert.Single((await messaging.GetInboxAsync(Renter())).Value!.Items).UnreadCount);
        Assert.False((await messaging.GetHistoryAsync(message.ConversationId, Renter("other"))).IsSuccess);
        Assert.True((await messaging.GetMessageNotificationRouteAsync(message.ConversationId, message.MessageId, Renter())).IsSuccess);
        Assert.False((await messaging.GetMessageNotificationRouteAsync(message.ConversationId, message.MessageId, Renter("other"))).IsSuccess);
        Assert.Equal(0, (await messaging.MarkReadThroughAsync(message.ConversationId, Renter(), message.MessageId)).Value!.NewlyReadCount);
        Assert.Equal(1, (await messaging.GetUnreadCountAsync(Renter("owner"))).Value);
        Assert.Equal(1, (await messaging.MarkReadThroughAsync(message.ConversationId, Renter("owner"), message.MessageId)).Value!.NewlyReadCount);
        Assert.Equal(0, (await messaging.GetUnreadCountAsync(Renter("owner"))).Value);
    }

    /// <summary>Focuses one authorized rental regardless of page position and hides all mismatched participant IDs.</summary>
    [Fact]
    public async Task RequestEvent_DeepLink_FocusesOnlyAuthorizedRental()
    {
        var first = (await service.CreateAsync(Renter(), Input())).Value!;
        await service.CreateAsync(Renter(), Input() with { EndDate = Day(16) });
        var reads = new RentalManagementReadService(context, clock, NullLogger<RentalManagementReadService>.Instance);
        var focus = new RentalHistoryParameters(99, 1) { RequestId = first.RentalRequestId };
        Assert.Equal(first.RentalRequestId, Assert.Single((await reads.GetIncomingAsync(Renter("owner"), focus)).Value!.Items).RentalRequestId);
        Assert.Equal(first.RentalRequestId, Assert.Single((await reads.GetMineAsync(Renter(), focus)).Value!.Items).RentalRequestId);
        Assert.Equal(RentalRequestServiceStatus.NotFound, (await reads.GetIncomingAsync(Renter("other"), focus)).Status);
        Assert.Equal(RentalRequestServiceStatus.NotFound, (await reads.GetIncomingAsync(Renter(), focus)).Status);
        Assert.Equal(RentalRequestServiceStatus.NotFound, (await reads.GetMineAsync(Renter("owner"), focus)).Status);
        Assert.Equal(RentalRequestServiceStatus.NotFound, (await reads.GetMineAsync(Renter("other"), focus)).Status);
        Assert.Equal(RentalRequestServiceStatus.NotFound, (await reads.GetMineAsync(Renter(), focus with { RequestId = 999 })).Status);
        Assert.Equal(RentalRequestServiceStatus.Unauthenticated, (await reads.GetMineAsync(null, focus)).Status);
    }

    /// <summary>Does not persist a request, pair or event when business validation rejects the submission.</summary>
    [Fact]
    public async Task RequestEvent_RejectedRequest_CreatesNothing()
    {
        Assert.False((await service.CreateAsync(Renter("owner"), Input())).IsSuccess);
        Assert.False((await service.CreateAsync(Renter(), Input() with { EndDate = Day(9) })).IsSuccess);
        Assert.Empty(await context.Messages.ToListAsync());
        Assert.Empty(await context.Conversations.ToListAsync());
        Assert.Empty(await context.RentalRequests.ToListAsync());
    }

    /// <summary>Rolls back all coordinated records when event persistence fails and dispatches no live hint.</summary>
    [Fact]
    public async Task RequestEvent_EventSaveFailure_RollsBackEntireUnit()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .AddInterceptors(new EventSaveFailure()).Options;
        await using var failing = new ListingTestDbContext(options);
        var notifier = new RecordingNotifier();
        var rentals = new RentalRequestService(failing, clock, NullLogger<RentalRequestService>.Instance, notifier);
        var result = await rentals.CreateAsync(Renter(), Input());
        Assert.Equal(RentalRequestServiceStatus.PersistenceFailed, result.Status);
        Assert.Empty(await context.Messages.ToListAsync());
        Assert.Empty(await context.Conversations.ToListAsync());
        Assert.Empty(await context.RentalRequests.ToListAsync());
        Assert.Equal(0, notifier.Calls);
    }

    /// <summary>Dispatches only after persisted records become visible and skips retries without changing success on delivery failure.</summary>
    [Fact]
    public async Task RequestEvent_PostCommitDispatch_IsBestEffortAndNotRepeated()
    {
        var notifier = new RecordingNotifier();
        var rentals = new RentalRequestService(context, clock, NullLogger<RentalRequestService>.Instance, notifier);
        Assert.True((await rentals.CreateAsync(Renter(), Input())).IsSuccess);
        Assert.True((await rentals.CreateAsync(Renter(), Input())).AlreadyPending);
        Assert.Equal(1, notifier.Calls);
        Assert.Single(await context.Messages.ToListAsync());
    }

    /// <summary>Enforces unique events, authorless trusted records and historical foreign-key protection.</summary>
    [Fact]
    public async Task RequestEvent_DatabaseConstraints_RejectSpoofAndDuplicate()
    {
        var request = (await service.CreateAsync(Renter(), Input())).Value!;
        var message = await context.Messages.SingleAsync();
        context.Messages.Add(new Message { ConversationId = message.ConversationId, RentalRequestId = request.RentalRequestId,
            SenderId = "renter", Content = "Forged", SentAtUtc = DateTime.UnixEpoch });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();
        context.Messages.Add(new Message { ConversationId = message.ConversationId, RentalRequestId = request.RentalRequestId,
            Content = "Duplicate", SentAtUtc = DateTime.UnixEpoch });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => context.RentalRequests.ExecuteDeleteAsync());
    }

    /// <summary>Reads current lifecycle status while retaining the submission title and immutable requested terms.</summary>
    [Fact]
    public async Task RequestEvent_LaterStatus_DoesNotClaimStillAwaitingResponse()
    {
        var request = (await service.CreateAsync(Renter(), Input())).Value!;
        await service.DeclineAsync(request.RentalRequestId, Renter("owner"));
        await context.Listings.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Title, "Changed title"));
        var messaging = new MessagingService(context, clock, NullLogger<MessagingService>.Instance);
        var message = Assert.Single((await messaging.GetHistoryAsync((await context.Conversations.SingleAsync()).ConversationId, Renter())).Value!.Messages);
        var view = MessageViewModel.FromResult(message).RentalEvent!;
        Assert.Equal("Declined", view.StatusText);
        Assert.DoesNotContain("awaiting", view.Summary);
        Assert.Equal("Test camera", view.ListingTitle);
    }

    /// <summary>Returns the original declined request on a delayed form retry without creating a new pending request or event.</summary>
    [Fact]
    public async Task RequestEvent_StableFormToken_SurvivesOwnerDecision()
    {
        var input = Input() with { ClientRequestId = Guid.NewGuid() };
        var first = (await service.CreateAsync(Renter(), input)).Value!;
        Assert.True((await service.DeclineAsync(first.RentalRequestId, Renter("owner"))).IsSuccess);
        var retry = await service.CreateAsync(Renter(), input);
        Assert.True(retry.IsSuccess);
        Assert.True(retry.AlreadyApplied);
        Assert.False(retry.AlreadyPending);
        Assert.Equal(first.RentalRequestId, retry.Value!.RentalRequestId);
        Assert.Equal(RentalStatus.Declined, retry.Value.Status);
        Assert.Single(await context.RentalRequests.ToListAsync());
        Assert.Single(await context.Messages.ToListAsync());
        var changed = await service.CreateAsync(Renter(), input with { EndDate = Day(16) });
        Assert.Equal(RentalRequestServiceStatus.Conflict, changed.Status);
        Assert.Equal("RentalEvent.RetryMismatch", Assert.Single(changed.Errors).ResourceKey);
        Assert.Single(await context.Messages.ToListAsync());
    }

    /// <summary>Scopes retry tokens to the authenticated renter rather than accepting possession as authorization.</summary>
    [Fact]
    public async Task RequestEvent_StableFormToken_IsScopedToRenter()
    {
        var input = Input() with { ClientRequestId = Guid.NewGuid() };
        var first = (await service.CreateAsync(Renter(), input)).Value!;
        var other = await service.CreateAsync(Renter("other"), input);
        Assert.True(other.IsSuccess);
        Assert.False(other.AlreadyApplied);
        Assert.NotEqual(first.RentalRequestId, other.Value!.RentalRequestId);
        Assert.Equal("other", other.Value.RenterId);
        Assert.Equal(2, await context.Messages.CountAsync());
    }

    /// <summary>Rejects event inserts in the private fixture without reaching any external database.</summary>
    private sealed class EventSaveFailure : SaveChangesInterceptor
    {
        /// <summary>Fails only the new trusted message save.</summary>
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) => eventData.Context!.ChangeTracker.Entries<Message>().Any(entry => entry.State == EntityState.Added)
                ? throw new DbUpdateException("Synthetic event failure") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>Counts attempts and simulates an unavailable transport independently of persistence.</summary>
    private sealed class RecordingNotifier : IMessageRealtimeNotifier
    {
        public int Calls { get; private set; }

        /// <summary>Ensures dispatch occurs outside the transaction and simulates a transport failure.</summary>
        public Task<MessageRealtimeNotificationStatus> NotifyMessageSavedAsync(System.Security.Claims.ClaimsPrincipal? user,
            MessagingResult<MessageItem>? submission, CancellationToken cancellationToken = default)
        {
            Calls++;
            Assert.True(submission!.IsSuccess);
            Assert.NotNull(submission.Value!.RentalEvent);
            throw new InvalidOperationException("Synthetic delivery failure");
        }
    }
}
