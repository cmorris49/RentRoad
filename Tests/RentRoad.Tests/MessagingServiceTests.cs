using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises real messaging authorization, exact-text persistence, idempotency and explicit read semantics in isolated databases.</summary>
public sealed class MessagingServiceTests
{
    /// <summary>Creates an immutable renter/listing pair once and resumes it without changing the original timestamp.</summary>
    [Fact]
    public async Task Conversation_CreatesAndReusesTrustedPair()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var created = await fixture.Service.GetOrCreateForListingAsync(2, MessagingTestDatabase.User());
        Assert.True(created.IsSuccess); Assert.False(created.AlreadyExists);
        Assert.Equal(2, created.Value!.ListingId); Assert.False(created.Value.IsOwner);
        Assert.Equal("owner display", created.Value.CounterpartyDisplayName);
        fixture.Clock.Current = fixture.Clock.Current.AddDays(1);
        var repeated = await fixture.Service.GetOrCreateForListingAsync(2, MessagingTestDatabase.User());
        Assert.True(repeated.AlreadyExists); Assert.Equal(created.Value, repeated.Value);
        var stored = await fixture.Context.Conversations.AsNoTracking().SingleAsync(conversation => conversation.ConversationId == created.Value.ConversationId);
        Assert.Equal("renter-a", stored.RenterId); Assert.Equal(created.Value.CreatedAtUtc, stored.CreatedAtUtc);
        Assert.Equal(4, await fixture.Context.Conversations.CountAsync());
    }

    /// <summary>Rejects self-start and private/missing listings without inventing a historical-rental creation exception.</summary>
    [Theory]
    [InlineData(1, "owner", MessagingServiceStatus.Forbidden)]
    [InlineData(4, "renter-a", MessagingServiceStatus.NotFound)]
    [InlineData(5, "renter-a", MessagingServiceStatus.NotFound)]
    [InlineData(6, "renter-a", MessagingServiceStatus.NotFound)]
    [InlineData(999, "renter-a", MessagingServiceStatus.NotFound)]
    [InlineData(0, "renter-a", MessagingServiceStatus.NotFound)]
    public async Task Conversation_EnforcesNewPairEligibility(int listingId, string actorId, MessagingServiceStatus expected)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        fixture.Context.RentalRequests.Add(new RentalRequest { ListingId = 6, RenterId = "renter-a", StartDate = new(2026, 12, 1), EndDate = new(2026, 12, 2) });
        await fixture.Context.SaveChangesAsync();
        var result = await fixture.Service.GetOrCreateForListingAsync(listingId, MessagingTestDatabase.User(actorId));
        Assert.Equal(expected, result.Status); Assert.Null(result.Value);
        Assert.Equal(3, await fixture.Context.Conversations.CountAsync());
    }

    /// <summary>Preserves existing private conversations and image authorization after every nonpublic listing status.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Unavailable)]
    [InlineData(ListingStatus.Archived)]
    public async Task Conversation_RetainsPrivateHistoryAndSafeImageContext(ListingStatus status)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        await fixture.Context.Listings.Where(listing => listing.ListingId == 1).ExecuteUpdateAsync(setters => setters.SetProperty(listing => listing.Status, status));
        var renter = await fixture.Service.GetOrCreateForListingAsync(1, MessagingTestDatabase.User());
        var owner = await fixture.Service.GetConversationAsync(1, MessagingTestDatabase.User("owner"));
        Assert.True(renter.IsSuccess && renter.AlreadyExists && owner.IsSuccess);
        Assert.False(renter.Value!.IsListingPublic); Assert.Null(renter.Value.Image);
        Assert.True(owner.Value!.IsOwner); Assert.Equal(1, owner.Value.Image!.ListingImageId);
        Assert.True((await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Still available in history", Guid.NewGuid()))).IsSuccess);
        Assert.Single((await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User("owner"))).Value!.Messages);
        Assert.Equal(status, (await fixture.Service.GetInboxAsync(MessagingTestDatabase.User())).Value!.Items.Single(item => item.Conversation.ConversationId == 1).Conversation.ListingStatus);
    }

    /// <summary>Requires an authenticated retained Identity account for every operation, even when identifiers are supplied as claims.</summary>
    [Theory]
    [InlineData("anonymous")]
    [InlineData("claim-only")]
    [InlineData("missing-claim")]
    [InlineData("missing-user")]
    public async Task AllOperations_RequireTrustedAuthentication(string kind)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        ClaimsPrincipal? actor = kind switch
        {
            "anonymous" => null,
            "claim-only" => MessagingTestDatabase.User(authenticated: false),
            "missing-claim" => new(new ClaimsIdentity(Array.Empty<Claim>(), "TestIdentity")),
            _ => MessagingTestDatabase.User("missing-user")
        };
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.GetOrCreateForListingAsync(2, actor)).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.GetConversationAsync(1, actor)).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.SendAsync(1, actor, new("Test", Guid.NewGuid()))).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.GetHistoryAsync(1, actor)).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.GetInboxAsync(actor)).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.GetUnreadCountAsync(actor)).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.MarkReadThroughAsync(1, actor, 1)).Status);
        Assert.False(await fixture.Context.Messages.AnyAsync());
    }

    /// <summary>Returns equivalent missing/private failures for both unrelated renters and unrelated owners, including writes and counts.</summary>
    [Theory]
    [InlineData("renter-b")]
    [InlineData("other-owner")]
    [InlineData("outsider")]
    public async Task PrivateOperations_DoNotRevealGuessedConversations(string actorId)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var stored = await fixture.AddMessageAsync(1);
        var actor = MessagingTestDatabase.User(actorId);
        foreach (var id in new[] { 1, 999 })
        {
            var context = await fixture.Service.GetConversationAsync(id, actor);
            var history = await fixture.Service.GetHistoryAsync(id, actor);
            var send = await fixture.Service.SendAsync(id, actor, new("Forged", Guid.NewGuid()));
            var read = await fixture.Service.MarkReadThroughAsync(id, actor, stored.MessageId);
            var count = await fixture.Service.GetUnreadCountAsync(actor, id);
            Assert.All(new[] { context.Status, history.Status, send.Status, read.Status, count.Status }, status => Assert.Equal(MessagingServiceStatus.NotFound, status));
            Assert.All(new[] { context.Errors, history.Errors, send.Errors, read.Errors, count.Errors }, errors =>
                Assert.Equal("Conversations.NotAvailable", Assert.Single(errors).ResourceKey));
        }
        Assert.Single(await fixture.Context.Messages.ToListAsync());
        Assert.Null((await fixture.Context.Messages.AsNoTracking().SingleAsync()).ReadAtUtc);
    }

    /// <summary>Preserves exact valid text and uses the authenticated account, server UTC time and an unread recipient state.</summary>
    [Theory]
    [InlineData("renter-a")]
    [InlineData("owner")]
    public async Task Send_PersistsExactTextAndTrustedIdentity(string sender)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var text = "  Hello <script>alert('plain')</script> & café 🌲\nKeep this spacing.  ";
        var token = Guid.NewGuid();
        var result = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(sender), new(text, token));
        Assert.True(result.IsSuccess); Assert.False(result.AlreadyApplied); Assert.True(result.Value!.IsMine);
        Assert.Equal(text, result.Value.Content); Assert.Equal(sender + " display", result.Value.SenderDisplayName);
        Assert.Equal(token, result.Value.ClientMessageId);
        var stored = await fixture.Context.Messages.AsNoTracking().SingleAsync();
        Assert.Equal(sender, stored.SenderId); Assert.Equal(1, stored.ConversationId); Assert.Equal(text, stored.Content);
        Assert.Equal(fixture.Clock.GetUtcNow().UtcDateTime, stored.SentAtUtc); Assert.Equal(DateTimeKind.Utc, stored.SentAtUtc.Kind);
        Assert.Null(stored.ReadAtUtc);
        var recipient = sender == "owner" ? "renter-a" : "owner";
        var received = Assert.Single((await fixture.Service.GetHistoryAsync(1, MessagingTestDatabase.User(recipient))).Value!.Messages);
        Assert.False(received.IsMine); Assert.Null(received.ClientMessageId); Assert.Equal(text, received.Content);
        Assert.DoesNotContain("example.invalid", JsonSerializer.Serialize(received));
        Assert.DoesNotContain("PRIVATE-STAMP", JsonSerializer.Serialize(received));
    }

    /// <summary>Rejects missing/blank/overlong content and invalid tokens without truncating or inserting data.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    [InlineData("long")]
    [InlineData("no-token")]
    [InlineData("empty-token")]
    [InlineData("no-submission")]
    public async Task Send_ValidatesRequiredContentAndStableToken(string invalid)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        MessageSend? submission = invalid == "no-submission" ? null : new(invalid switch
        {
            "null" => null, "empty" => "", "whitespace" => " \t\n", "long" => new string('x', 2001), _ => "Valid"
        }, invalid == "no-token" ? null : invalid == "empty-token" ? Guid.Empty : Guid.NewGuid());
        var result = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), submission);
        Assert.Equal(MessagingServiceStatus.ValidationFailed, result.Status); Assert.NotEmpty(result.Errors);
        Assert.False(await fixture.Context.Messages.AnyAsync());
        foreach (var error in result.Errors) Assert.NotEqual(error.ResourceKey, SharedResource.Get(error.ResourceKey, error.Arguments));
    }

    /// <summary>Accepts exactly the model's maximum content length and keeps an unchanged token/text replay stable.</summary>
    [Fact]
    public async Task Send_ReplayPreservesOriginalTextIdsAndTimestamps()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var token = Guid.NewGuid(); var text = new string('x', 2000);
        var first = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new(text, token));
        fixture.Clock.Current = fixture.Clock.Current.AddDays(1);
        var second = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new(text, token));
        Assert.True(first.IsSuccess && second.IsSuccess && second.AlreadyApplied);
        Assert.Equal(first.Value, second.Value); Assert.Single(await fixture.Context.Messages.ToListAsync());
        var changed = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new(text + " ", token));
        Assert.Equal(MessagingServiceStatus.ValidationFailed, changed.Status);
    }

    /// <summary>Uses ordinal exact text for token conflicts, including casing and trailing whitespace, rather than database collation.</summary>
    [Theory]
    [InlineData("hello")]
    [InlineData("Hello ")]
    [InlineData("Different")]
    public async Task Send_ConflictsOnDifferentTextForSameToken(string changed)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid();
        var first = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Hello", token));
        var second = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new(changed, token));
        Assert.Equal(MessagingServiceStatus.Conflict, second.Status); Assert.False(second.AlreadyApplied);
        Assert.Equal("Messages.DuplicateTokenConflict", Assert.Single(second.Errors).ResourceKey);
        Assert.Equal(first.Value!.Content, (await fixture.Context.Messages.AsNoTracking().SingleAsync()).Content);
    }

    /// <summary>Allows the same text/token in different participant or conversation scopes and new text with a new token.</summary>
    [Fact]
    public async Task Send_DistinguishesSenderConversationAndDeliberateNewSubmissions()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid();
        Assert.True((await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Hello", token))).IsSuccess);
        Assert.True((await fixture.Service.SendAsync(1, MessagingTestDatabase.User("owner"), new("Hello", token))).IsSuccess);
        Assert.True((await fixture.Service.SendAsync(3, MessagingTestDatabase.User(), new("Hello", token))).IsSuccess);
        Assert.True((await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Hello", Guid.NewGuid()))).IsSuccess);
        Assert.Equal(4, await fixture.Context.Messages.CountAsync()); Assert.Equal(3, await fixture.Context.Conversations.CountAsync());
    }

    /// <summary>Preserves the caller's pending edits and legacy message without flushing them during independent service writes.</summary>
    [Fact]
    public async Task Send_IsolatesCallerTrackerAndRejectsCallerTransactions()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var legacy = await fixture.AddMessageAsync(1);
        var tracked = await fixture.Context.Messages.SingleAsync(); tracked.Content = "Unsaved edit";
        var result = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("New", Guid.NewGuid()));
        Assert.True(result.IsSuccess); Assert.Equal(EntityState.Modified, fixture.Context.Entry(tracked).State);
        await using var read = fixture.NewContext();
        Assert.Equal(legacy.Content, (await read.Messages.AsNoTracking().SingleAsync(message => message.MessageId == legacy.MessageId)).Content);
        await using var transaction = await fixture.Context.Database.BeginTransactionAsync();
        var rejected = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Must not save", Guid.NewGuid()));
        Assert.Equal(MessagingServiceStatus.Conflict, rejected.Status);
        Assert.Equal("Messages.TransactionInProgress", Assert.Single(rejected.Errors).ResourceKey);
    }

    /// <summary>Acknowledges received messages only through the observed boundary and preserves the original read timestamp on replay.</summary>
    [Fact]
    public async Task Reads_AreBoundedRecipientOnlyAndIdempotent()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var first = await fixture.AddMessageAsync(1); var own = await fixture.AddMessageAsync(1, "renter-a");
        var newer = await fixture.AddMessageAsync(1); await fixture.AddMessageAsync(2);
        Assert.Equal(2, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User(), 1)).Value);
        Assert.Equal(2, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User())).Value);
        var read = await fixture.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), own.MessageId);
        Assert.True(read.IsSuccess); Assert.Equal(1, read.Value!.NewlyReadCount);
        var readAt = (await fixture.Context.Messages.AsNoTracking().SingleAsync(message => message.MessageId == first.MessageId)).ReadAtUtc;
        fixture.Clock.Current = fixture.Clock.Current.AddMinutes(1);
        var repeat = await fixture.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), own.MessageId);
        Assert.True(repeat.AlreadyApplied); Assert.Equal(0, repeat.Value!.NewlyReadCount);
        Assert.Equal(readAt, (await fixture.Context.Messages.AsNoTracking().SingleAsync(message => message.MessageId == first.MessageId)).ReadAtUtc);
        Assert.Null((await fixture.Context.Messages.AsNoTracking().SingleAsync(message => message.MessageId == own.MessageId)).ReadAtUtc);
        Assert.Null((await fixture.Context.Messages.AsNoTracking().SingleAsync(message => message.MessageId == newer.MessageId)).ReadAtUtc);
        Assert.Equal(1, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User(), 1)).Value);
        Assert.Equal(1, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User("owner"), 1)).Value);
        Assert.True((await fixture.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), newer.MessageId)).IsSuccess);
        Assert.Equal(0, (await fixture.Service.GetUnreadCountAsync(MessagingTestDatabase.User())).Value);
    }

    /// <summary>Rejects missing or cross-conversation boundaries without modifying any read state.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(1)]
    public async Task Reads_RejectInvalidOrOtherConversationBoundaries(int boundary)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); await fixture.AddMessageAsync(2);
        var result = await fixture.Service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), boundary);
        Assert.Equal(MessagingServiceStatus.ValidationFailed, result.Status);
        Assert.Equal("Messages.InvalidCursor", Assert.Single(result.Errors).ResourceKey);
        Assert.False(await fixture.Context.Messages.AnyAsync(message => message.ReadAtUtc != null));
    }

    /// <summary>Propagates caller cancellation instead of reporting an unconfirmed write as a validation error or success.</summary>
    [Fact]
    public async Task CancelledOperations_PropagateCancellation()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Text", Guid.NewGuid()), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.GetInboxAsync(MessagingTestDatabase.User(), cancellationToken: cancellation.Token));
        Assert.False(await fixture.Context.Messages.AnyAsync());
    }
}
