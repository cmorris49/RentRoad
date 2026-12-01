using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Hubs;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises the actual cookie-authenticated SignalR HTTP/WebSocket server, scoped service and post-commit notifications.</summary>
public sealed class MessagingRealtimeTests
{
    /// <summary>Closes an authenticated live connection when its actual Identity cookie ticket expires.</summary>
    [Fact]
    public async Task Hub_ClosesConnectionOnAuthenticationExpiration()
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); using var account = await host.AccountAsync("renter-a", lifetimeSeconds: 2);
        await using var connection = await account.ConnectAsync();
        Assert.True(Result(await connection.InvokeAsync("JoinConversation", 1)).GetProperty("isSuccess").GetBoolean());
        await connection.WaitForDisconnectAsync();
    }

    /// <summary>Closes an oversized hub invocation rather than allowing unbounded client payloads.</summary>
    [Fact]
    public async Task Hub_RejectsOversizedInput()
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); using var account = await host.AccountAsync("renter-a");
        await using var connection = await account.ConnectAsync();
        await Assert.ThrowsAsync<IOException>(() => connection.InvokeAsync("JoinConversation", new string('x', (int)MessagesHub.MAX_RECEIVE_BYTES + 1)));
        Assert.Empty((await host.HistoryAsync("renter-a")).Value!.Messages);
    }

    /// <summary>Rejects signed-out negotiate and direct WebSocket requests while preserving actual Identity-cookie access.</summary>
    [Fact]
    public async Task Hub_RequiresRealIdentityCookie()
    {
        await using var host = await MessagingRealtimeHost.StartAsync();
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Address };
        using var rejected = await anonymous.PostAsync("/hubs/messages/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new UriBuilder(host.Address) { Scheme = "ws", Path = "/hubs/messages" }.Uri, CancellationToken.None));
        using var owner = await host.AccountAsync("owner"); await using var connected = await owner.ConnectAsync();
        Assert.True(Result(await connected.InvokeAsync("JoinConversation", 1)).GetProperty("isSuccess").GetBoolean());
    }

    /// <summary>Uses identical structured results for another participant's private ID and a missing conversation.</summary>
    [Theory]
    [InlineData("renter-b")]
    [InlineData("other-owner")]
    [InlineData("outsider")]
    public async Task Join_RejectsOtherUsersWithoutExistenceDisclosure(string actor)
    {
        await using var host = await MessagingRealtimeHost.StartAsync();
        using var account = await host.AccountAsync(actor); await using var connection = await account.ConnectAsync();
        var denied = Result(await connection.InvokeAsync("JoinConversation", 1));
        var missing = Result(await connection.InvokeAsync("JoinConversation", 999));
        Assert.Equal(denied.GetRawText(), missing.GetRawText());
        Assert.False(denied.GetProperty("isSuccess").GetBoolean());
        Assert.Equal("Conversations.NotAvailable", denied.GetProperty("errors")[0].GetProperty("resourceKey").GetString());
        Assert.False(await connection.HasEventAsync());
    }

    /// <summary>Retains private listing subscriptions for existing owner/renter participants, with safe repeated join/leave behavior.</summary>
    [Theory]
    [InlineData("renter-a")]
    [InlineData("owner")]
    public async Task JoinAndLeave_AreParticipantScopedAndIdempotentAfterArchival(string actor)
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); await host.ArchiveListingAsync();
        using var account = await host.AccountAsync(actor); await using var connection = await account.ConnectAsync();
        Assert.True(Result(await connection.InvokeAsync("JoinConversation", 1)).GetProperty("isSuccess").GetBoolean());
        Assert.True(Result(await connection.InvokeAsync("JoinConversation", 1)).GetProperty("alreadyApplied").GetBoolean());
        Assert.True(Result(await connection.InvokeAsync("LeaveConversation", 1)).GetProperty("isSuccess").GetBoolean());
        Assert.True(Result(await connection.InvokeAsync("LeaveConversation", 1)).GetProperty("alreadyApplied").GetBoolean());
        Assert.True(Result(await connection.InvokeAsync("LeaveConversation", 999)).GetProperty("alreadyApplied").GetBoolean());
    }

    /// <summary>Rejects arbitrary group strings, participant arguments and persistence targets rather than exposing messaging services as RPC methods.</summary>
    [Theory]
    [InlineData("JoinConversation", "arbitrary-group")]
    [InlineData("JoinGroup", "conversation:1")]
    [InlineData("SendAsync", "forged")]
    [InlineData("MarkReadThroughAsync", "forged")]
    public async Task Hub_DoesNotExposeArbitraryGroupsOrMutations(string method, string argument)
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); using var account = await host.AccountAsync("renter-a");
        await using var connection = await account.ConnectAsync();
        var response = await connection.InvokeAsync(method, argument);
        Assert.True(response.TryGetProperty("error", out _));
        Assert.Empty((await host.HistoryAsync("renter-a")).Value!.Messages);
    }

    /// <summary>Delivers only post-commit ID hints to subscribers and both participants' tabs, including tabs with no conversation subscription.</summary>
    [Fact]
    public async Task Notifications_TargetGroupsAndAllParticipantDevicesWithoutPrivatePayloads()
    {
        await using var host = await MessagingRealtimeHost.StartAsync();
        using var renter = await host.AccountAsync("renter-a"); using var owner = await host.AccountAsync("owner");
        using var rival = await host.AccountAsync("renter-b"); using var outsider = await host.AccountAsync("outsider");
        await using var renterThread = await renter.ConnectAsync(); await using var renterOtherTab = await renter.ConnectAsync();
        await using var ownerThread = await owner.ConnectAsync(); await using var ownerOtherTab = await owner.ConnectAsync();
        await using var rivalThread = await rival.ConnectAsync(); await using var unrelated = await outsider.ConnectAsync();
        await renterThread.InvokeAsync("JoinConversation", 1); await ownerThread.InvokeAsync("JoinConversation", 1); await rivalThread.InvokeAsync("JoinConversation", 2);
        var token = Guid.NewGuid(); var saved = await host.SaveAsync("renter-a", new("PRIVATE-BODY <script>not an event</script>", token));
        Assert.True(saved.IsSuccess); Assert.Single((await host.HistoryAsync("owner")).Value!.Messages);
        Assert.False(await renterThread.HasEventAsync()); Assert.False(await ownerThread.HasEventAsync());
        Assert.Equal(MessageRealtimeNotificationStatus.Dispatched, await host.NotifyAsync("renter-a", saved));
        foreach (var thread in new[] { renterThread, ownerThread })
        {
            var messages = new[] { await thread.NextEventAsync(), await thread.NextEventAsync() };
            Assert.Equal(new[] { "ConversationUpdated", "MessageAvailable" }, messages.Select(message => message.GetProperty("target").GetString()).Order());
            foreach (var message in messages) VerifyPayload(message, saved.Value!.MessageId, token);
        }
        foreach (var tab in new[] { renterOtherTab, ownerOtherTab })
        {
            var message = await tab.NextEventAsync(); Assert.Equal("ConversationUpdated", message.GetProperty("target").GetString());
            VerifyPayload(message, saved.Value!.MessageId, token);
        }
        Assert.False(await rivalThread.HasEventAsync()); Assert.False(await unrelated.HasEventAsync());
        using var scope = host.Application.Services.CreateScope();
        Assert.Equal(1, (await scope.ServiceProvider.GetRequiredService<IMessagingService>().GetUnreadCountAsync(MessagingTestDatabase.User("owner"))).Value);
        var duplicate = await host.SaveAsync("renter-a", new(saved.Value!.Content, token));
        Assert.True(duplicate.AlreadyApplied); Assert.Equal(MessageRealtimeNotificationStatus.Skipped, await host.NotifyAsync("renter-a", duplicate));
        Assert.False(await renterThread.HasEventAsync()); Assert.False(await ownerThread.HasEventAsync());
    }

    /// <summary>Skips failed saves without events or persisted records.</summary>
    [Fact]
    public async Task FailedSave_ProducesNoNotification()
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); using var owner = await host.AccountAsync("owner");
        await using var connection = await owner.ConnectAsync(); await connection.InvokeAsync("JoinConversation", 1);
        var failed = await host.SaveAsync("renter-a", new(" ", Guid.NewGuid())); Assert.False(failed.IsSuccess);
        Assert.Equal(MessageRealtimeNotificationStatus.Skipped, await host.NotifyAsync("renter-a", failed));
        Assert.False(await connection.HasEventAsync()); Assert.Empty((await host.HistoryAsync("owner")).Value!.Messages);
    }

    /// <summary>Requires a new connection to resubscribe and recovers missed messages from the existing bounded persistent history.</summary>
    [Fact]
    public async Task Reconnection_DropsOldGroupsAndRecoversPersistedHistory()
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); using var account = await host.AccountAsync("renter-a");
        await using (var previous = await account.ConnectAsync()) Assert.True(Result(await previous.InvokeAsync("JoinConversation", 1)).GetProperty("isSuccess").GetBoolean());
        var missed = await host.SaveAsync("owner", new("While offline", Guid.NewGuid())); await host.NotifyAsync("owner", missed);
        await using var reconnected = await account.ConnectAsync();
        var next = await host.SaveAsync("owner", new("After reconnect", Guid.NewGuid())); await host.NotifyAsync("owner", next);
        Assert.Equal("ConversationUpdated", (await reconnected.NextEventAsync()).GetProperty("target").GetString());
        Assert.False(await reconnected.HasEventAsync());
        var history = await host.HistoryAsync("renter-a"); Assert.Equal(2, history.Value!.Messages.Count);
        Assert.True(Result(await reconnected.InvokeAsync("JoinConversation", 1)).GetProperty("isSuccess").GetBoolean());
        var last = await host.SaveAsync("owner", new("Subscribed again", Guid.NewGuid())); await host.NotifyAsync("owner", last);
        var live = new[] { await reconnected.NextEventAsync(), await reconnected.NextEventAsync() };
        Assert.Contains(live, message => message.GetProperty("target").GetString() == "MessageAvailable");
        var catchUp = await host.HistoryAsync("renter-a", new(AfterMessageId: history.Value.Messages[^1].MessageId));
        Assert.Equal(last.Value!.MessageId, Assert.Single(catchUp.Value!.Messages).MessageId);
    }

    /// <summary>Caps active subscriptions per connection without evicting authorized subscriptions or blocking repeated joins.</summary>
    [Fact]
    public async Task Subscriptions_AreBoundedAndCanBeReleased()
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); var ids = await host.AddConversationsAsync(MessagesHub.MAX_SUBSCRIPTIONS + 1);
        using var account = await host.AccountAsync("renter-a"); await using var connection = await account.ConnectAsync();
        foreach (var id in ids.Take(MessagesHub.MAX_SUBSCRIPTIONS)) Assert.True(Result(await connection.InvokeAsync("JoinConversation", id)).GetProperty("isSuccess").GetBoolean());
        Assert.True(Result(await connection.InvokeAsync("JoinConversation", ids[0])).GetProperty("alreadyApplied").GetBoolean());
        var capped = Result(await connection.InvokeAsync("JoinConversation", ids[^1]));
        Assert.Equal("Messages.SubscriptionLimit", capped.GetProperty("errors")[0].GetProperty("resourceKey").GetString());
        await connection.InvokeAsync("LeaveConversation", ids[0]);
        Assert.True(Result(await connection.InvokeAsync("JoinConversation", ids[^1])).GetProperty("isSuccess").GetBoolean());
    }

    /// <summary>Accepts same-origin negotiation and rejects cross-origin/null/malformed origins even with a valid Identity cookie.</summary>
    [Fact]
    public async Task Hub_EnforcesSameOriginOnNegotiationAndWebSockets()
    {
        await using var host = await MessagingRealtimeHost.StartAsync(); using var account = await host.AccountAsync("owner");
        foreach (var origin in new[] { "https://unrelated.invalid", "null", host.Address.GetLeftPart(UriPartial.Authority) + "/not-an-origin" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hubs/messages/negotiate?negotiateVersion=1"); request.Headers.TryAddWithoutValidation("Origin", origin);
            using var response = await account.Client.SendAsync(request); Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        using var allowed = new HttpRequestMessage(HttpMethod.Post, "/hubs/messages/negotiate?negotiateVersion=1");
        allowed.Headers.TryAddWithoutValidation("Origin", host.Address.GetLeftPart(UriPartial.Authority));
        using var success = await account.Client.SendAsync(allowed); Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        using var malicious = new ClientWebSocket(); malicious.Options.SetRequestHeader("Origin", "https://unrelated.invalid");
        await Assert.ThrowsAsync<WebSocketException>(() => malicious.ConnectAsync(new UriBuilder(host.Address) { Scheme = "ws", Path = "/hubs/messages" }.Uri, CancellationToken.None));
    }

    /// <summary>Extracts a structured hub result while requiring a normal completion instead of a transport exception.</summary>
    private static JsonElement Result(JsonElement completion)
    {
        Assert.False(completion.TryGetProperty("error", out _));
        return completion.GetProperty("result");
    }

    /// <summary>Requires exactly two persisted identifiers and no message text, token or Identity fields in each unsolicited event.</summary>
    private static void VerifyPayload(JsonElement message, int messageId, Guid token)
    {
        var payload = message.GetProperty("arguments")[0];
        Assert.Equal(2, payload.EnumerateObject().Count()); Assert.Equal(1, payload.GetProperty("conversationId").GetInt32());
        Assert.Equal(messageId, payload.GetProperty("messageId").GetInt32());
        Assert.DoesNotContain("PRIVATE", message.GetRawText()); Assert.DoesNotContain("Email", message.GetRawText()); Assert.DoesNotContain(token.ToString(), message.GetRawText());
    }
}
