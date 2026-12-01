using System.Security.Claims;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;

namespace RentRoad.Tests;

/// <summary>Supplies explicit service outcomes for controller boundary tests without reproducing messaging rules or database work.</summary>
internal sealed class MessagingMvcStub : IMessagingService
{
    public MessagingServiceStatus Status { get; set; } = MessagingServiceStatus.Success;
    public MessagingServiceStatus? HistoryStatus { get; set; }
    public bool AlreadyApplied { get; set; }
    public bool AlreadyExists { get; set; }
    public List<string> Calls { get; } = new();
    public ClaimsPrincipal? LastUser { get; private set; }
    public CancellationToken LastCancellation { get; private set; }
    public int LastConversationId { get; private set; }
    public int LastListingId { get; private set; }
    public MessageSend? LastSubmission { get; private set; }
    public MessagingResult<MessageItem>? LastSendResult { get; private set; }
    public ConversationInboxParameters? InboxParameters { get; private set; }
    public MessageHistoryParameters? HistoryParameters { get; private set; }
    public bool ThrowCancellation { get; set; }

    /// <summary>Records a start without inferring a renter or owner from test inputs.</summary>
    public Task<MessagingResult<ConversationDetails>> GetOrCreateForListingAsync(int listingId, ClaimsPrincipal? user, CancellationToken cancellationToken = default)
    {
        Capture("Start", user, cancellationToken); LastListingId = listingId;
        return Task.FromResult(Result(Context()));
    }

    /// <summary>Supplies authorized context or an explicit failure for page-boundary tests.</summary>
    public Task<MessagingResult<ConversationDetails>> GetConversationAsync(int conversationId, ClaimsPrincipal? user, CancellationToken cancellationToken = default)
    {
        Capture("Context", user, cancellationToken); LastConversationId = conversationId;
        return Task.FromResult(Result(Context()));
    }

    /// <summary>Rejects accidental direct MVC access to infrastructure-only participant routing.</summary>
    public Task<MessagingResult<MessageNotificationRoute>> GetMessageNotificationRouteAsync(int conversationId, int messageId, ClaimsPrincipal? user,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>Records the exact submitted token/text and a configured persistence result before any notifier call.</summary>
    public Task<MessagingResult<MessageItem>> SendAsync(int conversationId, ClaimsPrincipal? user, MessageSend? submission, CancellationToken cancellationToken = default)
    {
        Capture("Saved", user, cancellationToken); LastConversationId = conversationId; LastSubmission = submission;
        LastSendResult = Result(new MessageItem(7, 1, submission?.Content ?? "Saved", "Renter display", true,
            DateTime.UnixEpoch, null, submission?.ClientMessageId));
        return Task.FromResult(LastSendResult);
    }

    /// <summary>Returns one explicit history outcome and records cursor forwarding.</summary>
    public Task<MessagingResult<MessageHistoryPage>> GetHistoryAsync(int conversationId, ClaimsPrincipal? user, MessageHistoryParameters? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Capture("History", user, cancellationToken); LastConversationId = conversationId; HistoryParameters = parameters;
        return Task.FromResult(Result(new MessageHistoryPage(Array.Empty<MessageItem>(), false, null), HistoryStatus));
    }

    /// <summary>Returns an empty safe page and records unaltered pagination parameters.</summary>
    public Task<MessagingResult<ConversationInboxPage>> GetInboxAsync(ClaimsPrincipal? user, ConversationInboxParameters? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Capture("Inbox", user, cancellationToken); InboxParameters = parameters;
        return Task.FromResult(Result(new ConversationInboxPage(Array.Empty<ConversationInboxItem>(), 0, parameters?.PageNumber ?? 1, parameters?.PageSize ?? 20)));
    }

    /// <summary>Returns a configured aggregate count without reading any database.</summary>
    public Task<MessagingResult<int>> GetUnreadCountAsync(ClaimsPrincipal? user, int? conversationId = null, CancellationToken cancellationToken = default)
    {
        Capture("Count", user, cancellationToken);
        return Task.FromResult(Result(0));
    }

    /// <summary>Records an explicit read operation separately from page and history reads.</summary>
    public Task<MessagingResult<MessageReadAcknowledgment>> MarkReadThroughAsync(int conversationId, ClaimsPrincipal? user, int throughMessageId,
        CancellationToken cancellationToken = default)
    {
        Capture("Read", user, cancellationToken);
        return Task.FromResult(Result(new MessageReadAcknowledgment(conversationId, throughMessageId, 1)));
    }

    /// <summary>Captures only test arguments and optionally injects a canceled dependency.</summary>
    private void Capture(string operation, ClaimsPrincipal? user, CancellationToken cancellationToken)
    {
        Calls.Add(operation); LastUser = user; LastCancellation = cancellationToken;
        if (ThrowCancellation) throw new OperationCanceledException(cancellationToken);
    }

    /// <summary>Builds a safe deterministic context without loading Identity or storage entities.</summary>
    private static ConversationDetails Context() => new(1, 2, null, ListingStatus.Published, false, "Owner display", null, DateTime.UnixEpoch);

    /// <summary>Creates structured resource-backed outcomes without pretending to validate or persist data.</summary>
    private MessagingResult<T> Result<T>(T value, MessagingServiceStatus? statusOverride = null)
    {
        var status = statusOverride ?? Status;
        var key = status switch
        {
            MessagingServiceStatus.Unauthenticated => "Messages.SignInRequired", MessagingServiceStatus.Forbidden => "Conversations.SelfConversationForbidden",
            MessagingServiceStatus.NotFound => "Conversations.NotAvailable", MessagingServiceStatus.ValidationFailed => "Messages.InvalidContent",
            MessagingServiceStatus.Conflict => "Messages.DuplicateTokenConflict", MessagingServiceStatus.ConcurrencyFailed => "Messages.ConcurrentChange",
            _ => "Messages.PersistenceUnconfirmed"
        };
        return new(status, status == MessagingServiceStatus.Success ? value : default,
            status == MessagingServiceStatus.Success ? Array.Empty<MessagingError>() : new[] { new MessagingError(string.Empty, key) })
            { AlreadyApplied = AlreadyApplied, AlreadyExists = AlreadyExists };
    }
}

/// <summary>Captures only the trusted post-save boundary and supplies the existing notifier's documented delivery outcome.</summary>
internal sealed class MessagingNotifierSpy(List<string>? calls = null) : IMessageRealtimeNotifier
{
    public MessageRealtimeNotificationStatus Outcome { get; set; } = MessageRealtimeNotificationStatus.Dispatched;
    public int Count { get; private set; }
    public MessagingResult<MessageItem>? Result { get; private set; }
    public ClaimsPrincipal? User { get; private set; }
    public CancellationToken Cancellation { get; private set; }

    /// <summary>Records notification after the test's explicit save outcome without simulating SignalR persistence or authorization.</summary>
    public Task<MessageRealtimeNotificationStatus> NotifyMessageSavedAsync(ClaimsPrincipal? user, MessagingResult<MessageItem>? submission,
        CancellationToken cancellationToken = default)
    {
        calls?.Add("Notified"); Count++; Result = submission; User = user; Cancellation = cancellationToken;
        return Task.FromResult(Outcome);
    }
}
