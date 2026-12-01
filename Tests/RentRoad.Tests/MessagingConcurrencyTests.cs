using Microsoft.EntityFrameworkCore;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Runs competing service calls on separate disposable SQLite connections; these are not SQL Server locking tests.</summary>
public sealed partial class MessagingConcurrencyTests
{
    /// <summary>Creates one pair when simultaneous starts request the same listing and current renter.</summary>
    [Fact]
    public async Task ConcurrentStarts_ReturnOneConversation()
    {
        await using var file = await FileFixture.CreateAsync();
        await using var first = await file.OpenAsync(); await using var second = await file.OpenAsync();
        var (one, two) = await RaceAsync(() => first.Service.GetOrCreateForListingAsync(2, MessagingTestDatabase.User()),
            () => second.Service.GetOrCreateForListingAsync(2, MessagingTestDatabase.User()));
        Assert.True(one.IsSuccess && two.IsSuccess); Assert.Equal(one.Value!.ConversationId, two.Value!.ConversationId);
        Assert.NotEqual(one.AlreadyExists, two.AlreadyExists); Assert.Equal(4, await file.Seed.Context.Conversations.CountAsync());
    }

    /// <summary>Returns one saved ID for concurrent exact retries while the unique index remains the database backstop.</summary>
    [Fact]
    public async Task ConcurrentDuplicateSends_ReturnOneSavedMessage()
    {
        await using var file = await FileFixture.CreateAsync(); var token = Guid.NewGuid();
        await using var first = await file.OpenAsync(); await using var second = await file.OpenAsync();
        var (one, two) = await RaceAsync(() => first.Service.SendAsync(1, MessagingTestDatabase.User(), new("Same", token)),
            () => second.Service.SendAsync(1, MessagingTestDatabase.User(), new("Same", token)));
        Assert.True(one.IsSuccess && two.IsSuccess); Assert.Equal(one.Value, two.Value); Assert.NotEqual(one.AlreadyApplied, two.AlreadyApplied);
        Assert.Single(await file.Seed.Context.Messages.ToListAsync());
    }

    /// <summary>Never overwrites the winning content when a competing submission reuses its token for a different message.</summary>
    [Fact]
    public async Task ConcurrentDifferentTextWithSameToken_Conflicts()
    {
        await using var file = await FileFixture.CreateAsync(); var token = Guid.NewGuid();
        await using var first = await file.OpenAsync(); await using var second = await file.OpenAsync();
        var (one, two) = await RaceAsync(() => first.Service.SendAsync(1, MessagingTestDatabase.User(), new("One", token)),
            () => second.Service.SendAsync(1, MessagingTestDatabase.User(), new("Two", token)));
        Assert.NotEqual(one.IsSuccess, two.IsSuccess);
        var failure = one.IsSuccess ? two : one; Assert.Equal(MessagingServiceStatus.Conflict, failure.Status);
        Assert.Equal("Messages.DuplicateTokenConflict", Assert.Single(failure.Errors).ResourceKey);
        var stored = await file.Seed.Context.Messages.AsNoTracking().SingleAsync(); Assert.Equal((one.IsSuccess ? one : two).Value!.Content, stored.Content);
    }

    /// <summary>Preserves distinct sends from the two participants even when their independent client tokens happen to match.</summary>
    [Fact]
    public async Task ConcurrentDifferentSenders_DoNotConflictOnToken()
    {
        await using var file = await FileFixture.CreateAsync(); var token = Guid.NewGuid();
        await using var first = await file.OpenAsync(); await using var second = await file.OpenAsync();
        var (one, two) = await RaceAsync(() => first.Service.SendAsync(1, MessagingTestDatabase.User(), new("Question", token)),
            () => second.Service.SendAsync(1, MessagingTestDatabase.User("owner"), new("Reply", token)));
        Assert.True(one.IsSuccess && two.IsSuccess); Assert.NotEqual(one.Value!.MessageId, two.Value!.MessageId);
        Assert.Equal(2, await file.Seed.Context.Messages.CountAsync());
        var history = await file.Seed.Service.GetHistoryAsync(1, MessagingTestDatabase.User());
        Assert.Equal(history.Value!.Messages.Select(message => message.MessageId).Order(), history.Value.Messages.Select(message => message.MessageId));
    }

    /// <summary>Never acknowledges a newer concurrent arrival beyond the supplied observed message boundary.</summary>
    [Fact]
    public async Task ConcurrentReadAndArrival_KeepNewMessageUnread()
    {
        await using var file = await FileFixture.CreateAsync(); var observed = await file.Seed.AddMessageAsync(1);
        await using var first = await file.OpenAsync(); await using var second = await file.OpenAsync();
        var (read, send) = await RaceAsync(() => first.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), observed.MessageId),
            () => second.Service.SendAsync(1, MessagingTestDatabase.User("owner"), new("New arrival", Guid.NewGuid())));
        Assert.True(read.IsSuccess && send.IsSuccess); Assert.Equal(1, read.Value!.NewlyReadCount);
        var rows = await file.Seed.Context.Messages.AsNoTracking().OrderBy(message => message.MessageId).ToListAsync();
        Assert.NotNull(rows[0].ReadAtUtc); Assert.Null(rows[1].ReadAtUtc);
        Assert.Equal(1, (await file.Seed.Service.GetUnreadCountAsync(MessagingTestDatabase.User(), 1)).Value);
    }

    /// <summary>Concurrent acknowledgments update each receipt once and return an idempotent result for the later operation.</summary>
    [Fact]
    public async Task ConcurrentReads_PreserveFirstAcknowledgment()
    {
        await using var file = await FileFixture.CreateAsync(); var observed = await file.Seed.AddMessageAsync(1);
        await using var first = await file.OpenAsync(); await using var second = await file.OpenAsync();
        var (one, two) = await RaceAsync(() => first.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), observed.MessageId),
            () => second.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), observed.MessageId));
        Assert.True(one.IsSuccess && two.IsSuccess); Assert.NotEqual(one.AlreadyApplied, two.AlreadyApplied);
        Assert.Equal(1, one.Value!.NewlyReadCount + two.Value!.NewlyReadCount);
        Assert.NotNull((await file.Seed.Context.Messages.AsNoTracking().SingleAsync()).ReadAtUtc);
    }

    /// <summary>Releases two independently connected operations together without sharing DbContexts or process-local persistence locks.</summary>
    private static async Task<(T, U)> RaceAsync<T, U>(Func<Task<T>> first, Func<Task<U>> second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = Task.Run(async () => { await start.Task; return await first(); });
        var two = Task.Run(async () => { await start.Task; return await second(); });
        start.SetResult(); await Task.WhenAll(one, two);
        return (await one, await two);
    }

    /// <summary>Owns one uniquely named temporary database file and removes only that fixture's files after all connections close.</summary>
    private sealed class FileFixture : IAsyncDisposable
    {
        private readonly string path;
        public MessagingTestDatabase Seed { get; }

        /// <summary>Retains the exact fixture path and initial connection.</summary>
        private FileFixture(string path, MessagingTestDatabase seed) { this.path = path; Seed = seed; }

        /// <summary>Creates a disposable file database, never using application secrets or an Azure endpoint.</summary>
        public static async Task<FileFixture> CreateAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), "rentroad-messaging-" + Guid.NewGuid().ToString("N") + ".db");
            return new(path, await MessagingTestDatabase.OpenAsync(path));
        }

        /// <summary>Creates an independent connection and tracker to this fixture only.</summary>
        public Task<MessagingTestDatabase> OpenAsync() => MessagingTestDatabase.OpenAsync(path, seed: false);

        /// <summary>Closes the seed connection and deletes the fixture database and its own journals.</summary>
        public async ValueTask DisposeAsync()
        {
            await Seed.DisposeAsync();
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }
}
