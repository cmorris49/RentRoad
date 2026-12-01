using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using RentRoad.Data;
using RentRoad.Data.Migrations;
using RentRoad.Models;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises message constraints in private SQLite databases without claiming SQL Server execution coverage.</summary>
public sealed class MessagingDatabaseTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private ListingTestDbContext context = null!;
    private int firstConversationId;
    private int secondConversationId;

    /// <summary>Creates only isolated fictional accounts, draft listing contexts and two conversations.</summary>
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        context = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = "owner", DisplayName = "Owner" },
            new ApplicationUser { Id = "renter", DisplayName = "Renter" });
        var first = new Conversation { Listing = new Listing { OwnerId = "owner" }, RenterId = "renter" };
        var second = new Conversation { Listing = new Listing { OwnerId = "owner" }, RenterId = "renter" };
        context.Conversations.AddRange(first, second);
        await context.SaveChangesAsync();
        firstConversationId = first.ConversationId;
        secondConversationId = second.ConversationId;
        context.ChangeTracker.Clear();
    }

    /// <summary>Disposes both the context and its private in-memory database.</summary>
    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await connection.DisposeAsync();
    }

    /// <summary>Allows several legacy messages in the same scope and preserves all original content and timestamps.</summary>
    [Fact]
    public async Task LegacyMessages_AllowRepeatedNullTokensAndPreserveStoredFields()
    {
        var first = MessageFor(firstConversationId, null);
        first.ReadAtUtc = first.SentAtUtc.AddMinutes(1);
        var second = MessageFor(firstConversationId, null);
        context.Messages.AddRange(first, second);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var stored = await context.Messages.OrderBy(message => message.MessageId).ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, message => Assert.Null(message.ClientMessageId));
        Assert.Equal(first.Content, stored[0].Content);
        Assert.Equal(first.SenderId, stored[0].SenderId);
        Assert.Equal(first.SentAtUtc, stored[0].SentAtUtc);
        Assert.Equal(first.ReadAtUtc, stored[0].ReadAtUtc);
        Assert.Equal(DateTimeKind.Utc, stored[0].SentAtUtc.Kind);
    }

    /// <summary>Rejects a repeated non-null token for the same conversation and sender at the database boundary.</summary>
    [Fact]
    public async Task RetryIndex_RejectsDuplicateWithinSenderAndConversation()
    {
        var token = Guid.NewGuid();
        context.Messages.Add(MessageFor(firstConversationId, token));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        context.Messages.Add(MessageFor(firstConversationId, token));

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(2067, Assert.IsType<SqliteException>(failure.InnerException).SqliteExtendedErrorCode);
        context.ChangeTracker.Clear();
        Assert.Single(await context.Messages.ToListAsync());
    }

    /// <summary>Allows the same token in another sender or conversation scope and allows another deliberate send.</summary>
    [Theory]
    [InlineData("Sender")]
    [InlineData("Conversation")]
    [InlineData("Token")]
    public async Task RetryIndex_AllowsDifferentScopesOrIdentifiers(string difference)
    {
        var token = Guid.NewGuid();
        var second = MessageFor(difference == "Conversation" ? secondConversationId : firstConversationId,
            difference == "Token" ? Guid.NewGuid() : token, difference == "Sender" ? "owner" : "renter");
        context.Messages.AddRange(MessageFor(firstConversationId, token), second);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var stored = await context.Messages.ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.Contains(stored, message => message.ClientMessageId == token);
        Assert.Equal(second.ClientMessageId, stored.Single(message => message.MessageId == second.MessageId).ClientMessageId);
    }

    /// <summary>Confirms the original listing/renter conversation pair still rejects duplicate rows.</summary>
    [Fact]
    public async Task ConversationIndex_StillRejectsDuplicateListingRenterPair()
    {
        var listingId = await context.Conversations.Where(conversation => conversation.ConversationId == firstConversationId)
            .Select(conversation => conversation.ListingId).SingleAsync();
        context.Conversations.Add(new Conversation { ListingId = listingId, RenterId = "renter" });

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(2067, Assert.IsType<SqliteException>(failure.InnerException).SqliteExtendedErrorCode);
    }

    /// <summary>Confirms the message's sender and conversation remain required foreign-key references.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MessageForeignKeys_RejectMissingParents(bool missingConversation)
    {
        context.Messages.Add(MessageFor(missingConversation ? int.MaxValue : firstConversationId, Guid.NewGuid(),
            missingConversation ? "renter" : "missing-user"));

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(787, Assert.IsType<SqliteException>(failure.InnerException).SqliteExtendedErrorCode);
    }

    /// <summary>Attempts direct deletes to prove database restrictions preserve message and participant history.</summary>
    [Theory]
    [InlineData("Conversation")]
    [InlineData("Listing")]
    [InlineData("Renter")]
    [InlineData("Owner")]
    public async Task HistoricalForeignKeys_RejectParentDeletion(string parent)
    {
        context.Messages.Add(MessageFor(firstConversationId, Guid.NewGuid(), "owner"));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var listingId = await context.Conversations.Where(conversation => conversation.ConversationId == firstConversationId)
            .Select(conversation => conversation.ListingId).SingleAsync();

        var failure = await Assert.ThrowsAsync<SqliteException>(() => parent switch
        {
            "Conversation" => context.Conversations.Where(conversation => conversation.ConversationId == firstConversationId).ExecuteDeleteAsync(),
            "Listing" => context.Listings.Where(listing => listing.ListingId == listingId).ExecuteDeleteAsync(),
            "Renter" => context.Users.Where(user => user.Id == "renter").ExecuteDeleteAsync(),
            _ => context.Users.Where(user => user.Id == "owner").ExecuteDeleteAsync()
        });
        Assert.Equal(19, failure.SqliteErrorCode);
        Assert.Contains("FOREIGN KEY constraint failed", failure.Message);
        Assert.Single(await context.Messages.ToListAsync());
        Assert.Equal(2, await context.Conversations.CountAsync());
        Assert.Equal(2, await context.Users.CountAsync());
    }

    /// <summary>Applies the actual additive migration operations to an isolated legacy message table using SQLite SQL generation.</summary>
    [Fact]
    public async Task MigrationOperations_PreserveLegacyRowsWhenAddingOptionalColumn()
    {
        await context.Database.ExecuteSqlRawAsync("DROP TABLE [Messages];");
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE [Messages] (
                [MessageId] INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                [ConversationId] INTEGER NOT NULL REFERENCES [Conversations] ([ConversationId]) ON DELETE RESTRICT,
                [SenderId] TEXT NOT NULL REFERENCES [AspNetUsers] ([Id]) ON DELETE RESTRICT,
                [Content] TEXT NOT NULL,
                [SentAtUtc] TEXT NOT NULL,
                [ReadAtUtc] TEXT NULL);
            CREATE INDEX [IX_Messages_ConversationId_SentAtUtc] ON [Messages] ([ConversationId], [SentAtUtc]);
            CREATE INDEX [IX_Messages_SenderId] ON [Messages] ([SenderId]);
            """);
        var sent = new DateTime(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Messages] ([MessageId], [ConversationId], [SenderId], [Content], [SentAtUtc], [ReadAtUtc])
            VALUES (42, {firstConversationId}, {"renter"}, {"Legacy <message>"}, {sent}, {sent.AddMinutes(1)});
            """);

        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(new AddMessagingRetryAndHistoryIndexes().UpOperations,
            context.GetService<IDesignTimeModel>().Model);
        foreach (var command in commands)
        {
            await context.Database.ExecuteSqlRawAsync(command.CommandText);
        }

        var stored = await context.Messages.Select(message => new { message.MessageId, message.ClientMessageId,
            message.ConversationId, message.SenderId, message.Content, message.SentAtUtc, message.ReadAtUtc }).SingleAsync();
        Assert.Equal(42, stored.MessageId);
        Assert.Null(stored.ClientMessageId);
        Assert.Equal(firstConversationId, stored.ConversationId);
        Assert.Equal("renter", stored.SenderId);
        Assert.Equal("Legacy <message>", stored.Content);
        Assert.Equal(sent, stored.SentAtUtc);
        Assert.Equal(sent.AddMinutes(1), stored.ReadAtUtc);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Messages] ([ConversationId], [SenderId], [Content], [SentAtUtc], [ClientMessageId])
            VALUES ({firstConversationId}, {"renter"}, {"Legacy retry"}, {sent}, NULL),
                   ({firstConversationId}, {"renter"}, {"Legacy retry"}, {sent}, NULL);
            """);
        Assert.Equal(3, await context.Messages.CountAsync());
    }

    /// <summary>Creates a minimal message with explicit stable input and deterministic server-style timestamps.</summary>
    private static Message MessageFor(int conversationId, Guid? clientMessageId, string senderId = "renter") => new()
    {
        ConversationId = conversationId,
        SenderId = senderId,
        ClientMessageId = clientMessageId,
        Content = "Pickup details",
        SentAtUtc = new DateTime(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc)
    };
}
