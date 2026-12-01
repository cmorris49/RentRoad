using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies the narrow sender-only committed routing read without exposing recipient identifiers through serialization.</summary>
public sealed class MessageNotificationRouteTests
{
    /// <summary>Resolves an actual saved message for its sender while serializing only approved persisted identifiers.</summary>
    [Theory]
    [InlineData("renter-a")]
    [InlineData("owner")]
    public async Task Route_RequiresSavedSenderAndHidesRecipientKeys(string actor)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var saved = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(actor), new("PRIVATE-BODY", Guid.NewGuid()));
        var route = await fixture.Service.GetMessageNotificationRouteAsync(1, saved.Value!.MessageId, MessagingTestDatabase.User(actor));
        Assert.True(route.IsSuccess); Assert.Equal(1, route.Value!.ConversationId); Assert.Equal(saved.Value.MessageId, route.Value.MessageId);
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(route.Value));
        Assert.Equal(new[] { "ConversationId", "MessageId" }, serialized.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain("PRIVATE", serialized.RootElement.GetRawText());
        Assert.DoesNotContain("renter-a", serialized.RootElement.GetRawText());
    }

    /// <summary>Rejects both recipients and unrelated users as publishers of another account's message using the same opaque missing result.</summary>
    [Theory]
    [InlineData("owner")]
    [InlineData("renter-b")]
    [InlineData("other-owner")]
    [InlineData("outsider")]
    public async Task Route_DoesNotAuthorizeRecipientOrUnrelatedPublisher(string actor)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var saved = await fixture.AddMessageAsync(1, "renter-a");
        var result = await fixture.Service.GetMessageNotificationRouteAsync(1, saved.MessageId, MessagingTestDatabase.User(actor));
        Assert.Equal(MessagingServiceStatus.NotFound, result.Status); Assert.Null(result.Value);
        Assert.Equal("Conversations.NotAvailable", Assert.Single(result.Errors).ResourceKey);
    }

    /// <summary>Rejects nonexistent IDs, wrong-conversation IDs and unauthenticated routing requests.</summary>
    [Fact]
    public async Task Route_RequiresMatchingPersistedIdsAndIdentity()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var saved = await fixture.AddMessageAsync(1, "renter-a");
        Assert.Equal(MessagingServiceStatus.NotFound, (await fixture.Service.GetMessageNotificationRouteAsync(2, saved.MessageId, MessagingTestDatabase.User())).Status);
        Assert.Equal(MessagingServiceStatus.NotFound, (await fixture.Service.GetMessageNotificationRouteAsync(1, 999, MessagingTestDatabase.User())).Status);
        Assert.Equal(MessagingServiceStatus.Unauthenticated, (await fixture.Service.GetMessageNotificationRouteAsync(1, saved.MessageId, null)).Status);
    }

    /// <summary>Refuses routing inside a caller transaction rather than broadcasting uncommitted records visible to that transaction.</summary>
    [Fact]
    public async Task Route_RejectsCallerTransactionAndUnpersistedTrackedMessage()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var saved = await fixture.AddMessageAsync(1, "renter-a");
        await using var transaction = await fixture.Context.Database.BeginTransactionAsync();
        var result = await fixture.Service.GetMessageNotificationRouteAsync(1, saved.MessageId, MessagingTestDatabase.User());
        Assert.Equal(MessagingServiceStatus.Conflict, result.Status); Assert.Null(result.Value);
        Assert.Equal("Messages.TransactionInProgress", Assert.Single(result.Errors).ResourceKey);
    }
}
