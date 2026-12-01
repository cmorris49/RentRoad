using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;

namespace RentRoad.Tests;

/// <summary>Provides private relational messaging fixtures with canonical fictional Identity accounts and deterministic UTC time.</summary>
internal sealed class MessagingTestDatabase : IAsyncDisposable
{
    public SqliteConnection Connection { get; }
    public ListingTestDbContext Context { get; }
    public TestClock Clock { get; } = new();
    public MessagingService Service => new(Context, Clock, NullLogger<MessagingService>.Instance);

    /// <summary>Retains the fixture connection and context without loading production configuration.</summary>
    private MessagingTestDatabase(SqliteConnection connection)
    {
        Connection = connection;
        Context = NewContext();
    }

    /// <summary>Opens a private memory or explicitly supplied disposable file database and optionally seeds its initial records.</summary>
    public static async Task<MessagingTestDatabase> OpenAsync(string? path = null, bool seed = true)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path ?? ":memory:", DefaultTimeout = 10, Pooling = false, ForeignKeys = true
        }.ToString());
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var fixture = new MessagingTestDatabase(connection);
        if (seed) await fixture.SeedAsync();
        return fixture;
    }

    /// <summary>Creates another tracker using this connection and optional failure/query interceptors.</summary>
    public ListingTestDbContext NewContext(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlite(Connection).AddInterceptors(interceptors).Options);

    /// <summary>Creates a messaging service with the controlled clock and a specified independent context.</summary>
    public MessagingService For(ApplicationDbContext context) => new(context, Clock, NullLogger<MessagingService>.Instance);

    /// <summary>Builds an authenticated test principal without accepting authentication merely from an identifier claim.</summary>
    public static ClaimsPrincipal User(string id = "renter-a", bool authenticated = true) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, authenticated ? "TestIdentity" : null));

    /// <summary>Inserts a synthetic persisted or legacy message only into this private fixture.</summary>
    public async Task<Message> AddMessageAsync(int conversationId, string senderId = "owner", string text = "Message",
        Guid? token = null, DateTime? sentAt = null, DateTime? readAt = null)
    {
        var message = new Message { ConversationId = conversationId, SenderId = senderId, Content = text, ClientMessageId = token,
            SentAtUtc = sentAt ?? Clock.GetUtcNow().UtcDateTime, ReadAtUtc = readAt };
        Context.Messages.Add(message);
        await Context.SaveChangesAsync();
        Context.ChangeTracker.Clear();
        return message;
    }

    /// <summary>Creates only fictional users, listing contexts and three unrelated/related conversation pairs.</summary>
    private async Task SeedAsync()
    {
        await Context.Database.EnsureCreatedAsync();
        Context.Users.AddRange(new[] { "owner", "other-owner", "renter-a", "renter-b", "outsider" }
            .Select(id => new ApplicationUser { Id = id, DisplayName = id + " display", Email = id + "@example.invalid", SecurityStamp = "PRIVATE-STAMP" }));
        for (var id = 1; id <= 6; id++) Context.Listings.Add(new Listing
        {
            ListingId = id, OwnerId = id == 3 ? "other-owner" : "owner", Title = "Listing " + id,
            Status = id switch { 4 => ListingStatus.Draft, 5 => ListingStatus.Unavailable, 6 => ListingStatus.Archived, _ => ListingStatus.Published },
            DailyPriceCents = 1200, CreatedAtUtc = Clock.GetUtcNow().UtcDateTime, UpdatedAtUtc = Clock.GetUtcNow().UtcDateTime
        });
        Context.Conversations.AddRange(new Conversation { ConversationId = 1, ListingId = 1, RenterId = "renter-a", CreatedAtUtc = Clock.GetUtcNow().UtcDateTime },
            new Conversation { ConversationId = 2, ListingId = 1, RenterId = "renter-b", CreatedAtUtc = Clock.GetUtcNow().UtcDateTime },
            new Conversation { ConversationId = 3, ListingId = 3, RenterId = "renter-a", CreatedAtUtc = Clock.GetUtcNow().UtcDateTime });
        Context.ListingImages.Add(new ListingImage { ListingImageId = 1, ListingId = 1, ContainerName = "private-fixture", BlobName = "private.png",
            ContentType = "image/png", SizeBytes = 16, IsPrimary = true, CreatedAtUtc = Clock.GetUtcNow().UtcDateTime });
        await Context.SaveChangesAsync();
        Context.ChangeTracker.Clear();
    }

    /// <summary>Releases this fixture's context and connection without touching any external database.</summary>
    public async ValueTask DisposeAsync()
    {
        await Context.DisposeAsync();
        await Connection.DisposeAsync();
    }

    /// <summary>Exposes a deterministic UTC clock that tests can advance without wall-clock sleeps.</summary>
    internal sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);

        /// <summary>Returns the fixture's explicit UTC timestamp.</summary>
        public override DateTimeOffset GetUtcNow() => Current;
    }
}
