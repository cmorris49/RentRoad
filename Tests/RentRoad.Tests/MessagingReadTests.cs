using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies bounded keyset history, scoped inbox projections and read-only unread behavior.</summary>
public sealed class MessagingReadTests
{
    /// <summary>Pages latest/older/newer messages in ascending ID order even when timestamps collide or move backward.</summary>
    [Fact]
    public async Task History_UsesStableBeforeAndAfterCursorsWithoutOffsets()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var ids = new List<int>();
        for (var index = 0; index < 7; index++) ids.Add((await fixture.AddMessageAsync(1, text: "Message " + index,
            sentAt: fixture.Clock.GetUtcNow().UtcDateTime.AddMinutes(-index))).MessageId);
        await fixture.AddMessageAsync(2, text: "Private other renter");
        var recorder = new QueryRecorder(); await using var context = fixture.NewContext(recorder); var service = fixture.For(context);
        var latest = await service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(3));
        Assert.True(latest.IsSuccess); Assert.True(latest.Value!.HasMore); Assert.Equal(ids.Skip(4), latest.Value.Messages.Select(message => message.MessageId));
        Assert.Equal(ids[4], latest.Value.NextCursor);
        var older = await service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(3, BeforeMessageId: latest.Value.NextCursor));
        Assert.Equal(ids.Skip(1).Take(3), older.Value!.Messages.Select(message => message.MessageId)); Assert.Equal(ids[1], older.Value.NextCursor);
        var oldest = await service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(3, BeforeMessageId: older.Value.NextCursor));
        Assert.Equal(ids.Take(1), oldest.Value!.Messages.Select(message => message.MessageId)); Assert.False(oldest.Value.HasMore); Assert.Null(oldest.Value.NextCursor);
        var newer = await service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(3, AfterMessageId: ids[0]));
        Assert.Equal(ids.Skip(1).Take(3), newer.Value!.Messages.Select(message => message.MessageId)); Assert.Equal(ids[3], newer.Value.NextCursor);
        var rest = await service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(3, AfterMessageId: newer.Value.NextCursor));
        Assert.Equal(ids.Skip(4), rest.Value!.Messages.Select(message => message.MessageId)); Assert.False(rest.Value.HasMore);
        Assert.All(recorder.Commands, command => Assert.DoesNotContain("OFFSET", command));
        Assert.Contains(recorder.Commands, command => command.Contains("ORDER BY \"m\".\"MessageId\" DESC", StringComparison.Ordinal));
        Assert.Empty(context.ChangeTracker.Entries());
    }

    /// <summary>Rejects invalid limits and ambiguous/nonpositive cursors without retrieving unbounded history.</summary>
    [Theory]
    [InlineData(0, null, null)]
    [InlineData(101, null, null)]
    [InlineData(1, 0, null)]
    [InlineData(1, null, -1)]
    [InlineData(1, 1, 2)]
    public async Task History_ValidatesBounds(int limit, int? before, int? after)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var result = await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(limit, before, after));
        Assert.Equal(MessagingServiceStatus.ValidationFailed, result.Status);
        Assert.Equal("Messages.InvalidHistoryPagination", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Validates cursor membership instead of revealing or accepting another conversation's message boundary.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_RejectsOtherConversationCursor(bool after)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var other = await fixture.AddMessageAsync(2);
        var result = await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User(), after ? new(AfterMessageId: other.MessageId) : new(BeforeMessageId: other.MessageId));
        Assert.Equal(MessagingServiceStatus.ValidationFailed, result.Status);
        Assert.Equal("Messages.InvalidCursor", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Returns valid empty/terminal history and honors the established default and maximum page sizes.</summary>
    [Fact]
    public async Task History_HandlesEmptyDefaultMaximumAndTerminalPages()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var empty = await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User());
        Assert.True(empty.IsSuccess); Assert.Empty(empty.Value!.Messages); Assert.False(empty.Value.HasMore);
        for (var index = 0; index < 31; index++) await fixture.AddMessageAsync(1);
        Assert.Equal(30, (await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User())).Value!.Messages.Count);
        var all = await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(100));
        Assert.Equal(31, all.Value!.Messages.Count); Assert.False(all.Value.HasMore);
        var none = await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User(), new(AfterMessageId: all.Value.Messages[^1].MessageId));
        Assert.Empty(none.Value!.Messages); Assert.False(none.Value.HasMore);
    }

    /// <summary>Scopes latest-message/preview/image/unread context to each participant and never marks messages read while browsing.</summary>
    [Fact]
    public async Task Inbox_ProjectsLatestActivityEmptyConversationsAndPrivateCounterparties()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var old = fixture.Clock.GetUtcNow().UtcDateTime;
        await fixture.AddMessageAsync(1, text: "Earlier", sentAt: old.AddMinutes(2));
        await fixture.AddMessageAsync(1, text: new string('x', 200), sentAt: old.AddMinutes(3));
        await fixture.AddMessageAsync(2, "renter-b", "Secret to renter A", sentAt: old.AddMinutes(5));
        var renter = await fixture.Service.GetInboxAsync(MessagingTestDatabase.User());
        Assert.Equal(2, renter.Value!.TotalCount); Assert.Equal(new[] { 1, 3 }, renter.Value.Items.Select(item => item.Conversation.ConversationId));
        var first = renter.Value.Items[0]; Assert.Equal(160, first.LatestMessagePreview!.Length); Assert.Equal(old.AddMinutes(3), first.LastActivityAtUtc);
        Assert.Equal(2, first.UnreadCount); Assert.Equal(1, first.Conversation.Image!.ListingImageId);
        Assert.Equal("owner display", first.Conversation.CounterpartyDisplayName); Assert.False(first.Conversation.IsOwner);
        var empty = renter.Value.Items[1]; Assert.Null(empty.LatestMessagePreview); Assert.Equal(0, empty.UnreadCount); Assert.Equal(old, empty.LastActivityAtUtc);
        var owner = await fixture.Service.GetInboxAsync(MessagingTestDatabase.User("owner"));
        Assert.Equal(new[] { 2, 1 }, owner.Value!.Items.Select(item => item.Conversation.ConversationId));
        Assert.Equal("renter-b display", owner.Value.Items[0].Conversation.CounterpartyDisplayName); Assert.Equal(1, owner.Value.Items[0].UnreadCount);
        Assert.All(owner.Value.Items, item => Assert.True(item.Conversation.IsOwner));
        Assert.Equal(2, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User())).Value);
        Assert.Equal(0, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User("outsider"))).Value);
        Assert.False(await fixture.Context.Messages.AnyAsync(message => message.ReadAtUtc != null));
        Assert.Empty((await fixture.Service.GetInboxAsync(MessagingTestDatabase.User("outsider"))).Value!.Items);
    }

    /// <summary>Orders timestamp ties by descending conversation ID and preserves bounded empty out-of-range pages.</summary>
    [Fact]
    public async Task Inbox_PaginatesDeterministicallyWithFixedQueryCount()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var recorder = new QueryRecorder(); await using var context = fixture.NewContext(recorder); var service = fixture.For(context);
        var first = await service.GetInboxAsync(MessagingTestDatabase.User(), new(1, 1));
        Assert.Equal(3, recorder.Commands.Count); Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal(3, Assert.Single(first.Value!.Items).Conversation.ConversationId); Assert.Equal(2, first.Value.TotalPages);
        var second = await service.GetInboxAsync(MessagingTestDatabase.User(), new(2, 1));
        Assert.Equal(1, Assert.Single(second.Value!.Items).Conversation.ConversationId);
        var beyond = await service.GetInboxAsync(MessagingTestDatabase.User(), new(3, 1));
        Assert.Empty(beyond.Value!.Items); Assert.Equal(2, beyond.Value.TotalCount); Assert.Equal(3, beyond.Value.PageNumber);
        Assert.All(recorder.Commands, command => { Assert.DoesNotContain("Email", command); Assert.DoesNotContain("BlobName", command); Assert.DoesNotContain("SecurityStamp", command); });
    }

    /// <summary>Enforces inbox paging limits including offset overflow before executing the page query.</summary>
    [Theory]
    [InlineData(0, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    [InlineData(int.MaxValue, 100)]
    public async Task Inbox_RejectsInvalidPages(int number, int size)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var result = await fixture.Service.GetInboxAsync(MessagingTestDatabase.User(), new(number, size));
        Assert.Equal(MessagingServiceStatus.ValidationFailed, result.Status);
        Assert.Equal("Conversations.InvalidPagination", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Captures actual asynchronous reader commands to check bounded projection behavior without mocking EF queries.</summary>
    private sealed class QueryRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();

        /// <summary>Records the SQL without changing its execution against the private database.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
