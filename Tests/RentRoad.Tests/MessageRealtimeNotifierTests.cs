using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RentRoad.Hubs;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies best-effort notification outcomes independently from committed message persistence.</summary>
public sealed class MessageRealtimeNotifierTests
{
    /// <summary>Attempts both destinations even when one fails and never changes a confirmed saved-message result.</summary>
    [Theory]
    [InlineData("Group")]
    [InlineData("Users")]
    [InlineData("Both")]
    public async Task DeliveryFailure_PreservesSavedMessageAndAttemptsBothDestinations(string failure)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var saved = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("PRIVATE-BODY", Guid.NewGuid()));
        var clients = new RecordingClients(failure); var logger = new SafeLogger();
        var notifier = new SignalRMessageRealtimeNotifier(fixture.Service, new RecordingContext(clients), logger);
        var result = await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), saved);
        Assert.Equal(MessageRealtimeNotificationStatus.Unavailable, result); Assert.True(saved.IsSuccess);
        Assert.Equal(1, clients.GroupAttempts); Assert.Equal(1, clients.UserAttempts);
        Assert.Equal("conversation:1", clients.GroupName); Assert.Equal(new[] { "renter-a", "owner" }, clients.UserIds);
        Assert.Single(await fixture.Context.Messages.AsNoTracking().ToListAsync());
        Assert.NotEmpty(logger.Messages); Assert.All(logger.Messages, message => Assert.DoesNotContain("PRIVATE-BODY", message));
    }

    /// <summary>Skips failed and repeated service results instead of broadcasting a new-message event for each retry.</summary>
    [Fact]
    public async Task Notifier_SkipsNullFailureAndIdempotentSubmission()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid();
        var clients = new RecordingClients(); var notifier = new SignalRMessageRealtimeNotifier(fixture.Service, new RecordingContext(clients), new SafeLogger());
        var saved = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Saved", token));
        Assert.Equal(MessageRealtimeNotificationStatus.Dispatched, await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), saved));
        var repeat = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Saved", token));
        Assert.True(repeat.AlreadyApplied);
        Assert.Equal(MessageRealtimeNotificationStatus.Skipped, await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), repeat));
        var failed = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new(" ", Guid.NewGuid()));
        Assert.Equal(MessageRealtimeNotificationStatus.Skipped, await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), failed));
        Assert.Equal(MessageRealtimeNotificationStatus.Skipped, await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), null));
        Assert.Equal(1, clients.GroupAttempts); Assert.Equal(1, clients.UserAttempts);
    }

    /// <summary>Does not trust success-shaped client-like values without matching persisted IDs and the original authenticated sender.</summary>
    [Theory]
    [InlineData("MissingMessage")]
    [InlineData("WrongConversation")]
    [InlineData("Recipient")]
    [InlineData("Anonymous")]
    public async Task Notifier_VerifiesPersistedRoutingBeforeDispatch(string forgery)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var saved = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Saved", Guid.NewGuid()));
        saved = saved with { Value = saved.Value! with { MessageId = forgery == "MissingMessage" ? 999 : saved.Value.MessageId,
            ConversationId = forgery == "WrongConversation" ? 2 : 1 } };
        var clients = new RecordingClients(); var notifier = new SignalRMessageRealtimeNotifier(fixture.Service, new RecordingContext(clients), new SafeLogger());
        var actor = forgery == "Anonymous" ? null : MessagingTestDatabase.User(forgery == "Recipient" ? "owner" : "renter-a");
        Assert.Equal(MessageRealtimeNotificationStatus.Unavailable, await notifier.NotifyMessageSavedAsync(actor, saved));
        Assert.Equal(0, clients.GroupAttempts); Assert.Equal(0, clients.UserAttempts);
    }

    /// <summary>Does not publish from a caller transaction or treat canceled delivery as a failed save.</summary>
    [Fact]
    public async Task Notifier_RefusesCallerTransactionsAndHandlesCancellationAfterCommit()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var saved = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Saved", Guid.NewGuid()));
        var clients = new RecordingClients(); var notifier = new SignalRMessageRealtimeNotifier(fixture.Service, new RecordingContext(clients), new SafeLogger());
        await using (var transaction = await fixture.Context.Database.BeginTransactionAsync())
        {
            Assert.Equal(MessageRealtimeNotificationStatus.Unavailable, await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), saved));
        }
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        Assert.Equal(MessageRealtimeNotificationStatus.Unavailable, await notifier.NotifyMessageSavedAsync(MessagingTestDatabase.User(), saved, canceled.Token));
        Assert.True(saved.IsSuccess); Assert.Single(await fixture.Context.Messages.ToListAsync());
        Assert.Equal(0, clients.GroupAttempts); Assert.Equal(0, clients.UserAttempts);
    }

    /// <summary>Supplies typed clients without introducing a connection registry or emulating persistence.</summary>
    private sealed class RecordingContext(RecordingClients clients) : IHubContext<MessagesHub, IMessagesClient>
    {
        public IHubClients<IMessagesClient> Clients => clients;
        public IGroupManager Groups => throw new NotSupportedException();
    }

    /// <summary>Records only the intended destinations and can fail either delivery path synchronously.</summary>
    private sealed class RecordingClients(string? failure = null) : IHubClients<IMessagesClient>
    {
        public int GroupAttempts { get; private set; }
        public int UserAttempts { get; private set; }
        public string? GroupName { get; private set; }
        public IReadOnlyList<string>? UserIds { get; private set; }
        public IMessagesClient All => throw new NotSupportedException();

        /// <summary>Records one internally derived conversation group selection.</summary>
        public IMessagesClient Group(string groupName) { GroupName = groupName; return new RecordingTarget(this, true, failure); }

        /// <summary>Records only the two verified database recipient IDs.</summary>
        public IMessagesClient Users(IReadOnlyList<string> userIds) { UserIds = userIds; return new RecordingTarget(this, false, failure); }

        /// <summary>Rejects unintended global delivery paths.</summary>
        public IMessagesClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        /// <summary>Rejects unintended individual connection targeting.</summary>
        public IMessagesClient Client(string connectionId) => throw new NotSupportedException();

        /// <summary>Rejects unintended raw connection-list targeting.</summary>
        public IMessagesClient Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();

        /// <summary>Rejects unintended excluded-group routing.</summary>
        public IMessagesClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        /// <summary>Rejects unintended arbitrary group-list routing.</summary>
        public IMessagesClient Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();

        /// <summary>Rejects unintended individual-user routing rather than verified participant-list routing.</summary>
        public IMessagesClient User(string userId) => throw new NotSupportedException();

        /// <summary>Records typed event dispatch, optionally throwing before a Task is returned.</summary>
        private sealed class RecordingTarget(RecordingClients parent, bool group, string? failure) : IMessagesClient
        {
            /// <summary>Records a group event and simulates transport failure without leaking its exception message into logs.</summary>
            public Task MessageAvailable(MessageAvailableNotification notification)
            {
                Assert.True(group); parent.GroupAttempts++;
                if (failure is "Group" or "Both") throw new IOException("PRIVATE-BODY transport diagnostic");
                return Task.CompletedTask;
            }

            /// <summary>Records a participant inbox event and simulates an independent transport failure.</summary>
            public Task ConversationUpdated(ConversationUpdatedNotification notification)
            {
                Assert.False(group); parent.UserAttempts++;
                if (failure is "Users" or "Both") throw new IOException("PRIVATE-BODY transport diagnostic");
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Captures safe diagnostic wording without attached private transport exceptions.</summary>
    private sealed class SafeLogger : ILogger<SignalRMessageRealtimeNotifier>
    {
        public List<string> Messages { get; } = new();

        /// <summary>Does not retain logging scopes in these isolated tests.</summary>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <summary>Enables all test diagnostics.</summary>
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <summary>Records formatted safe state and rejects raw exception attachment.</summary>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception); Messages.Add(formatter(state, exception));
        }
    }
}
