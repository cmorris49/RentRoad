using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

public sealed partial class MessagingHttpTests
{
    /// <summary>Returns real saved HTTP data even when the independent notification boundary is unavailable.</summary>
    [Fact]
    public async Task HttpSend_ReportsPersistenceSuccessWhenNotificationFails()
    {
        var notifier = new MessagingNotifierSpy { Outcome = MessageRealtimeNotificationStatus.Unavailable };
        await using var isolated = await MessagingRealtimeHost.StartAsync(includeMvc: true,
            configure: services => services.AddSingleton<IMessageRealtimeNotifier>(notifier));
        using var account = await isolated.AccountAsync("renter-a"); var token = Guid.NewGuid();
        using var response = await PostJsonAsync(account.Client, "/messages/1/send", new { content = "Saved despite delivery outage", clientMessageId = token });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); var body = await BodyAsync(response);
        Assert.True(body.GetProperty("isSuccess").GetBoolean()); Assert.Equal("Success", body.GetProperty("status").GetString());
        Assert.Equal("Unavailable", body.GetProperty("notificationStatus").GetString()); Assert.Equal(token, body.GetProperty("data").GetProperty("clientMessageId").GetGuid());
        Assert.Equal(1, notifier.Count); Assert.True(notifier.Result!.IsSuccess);
        Assert.Single((await isolated.HistoryAsync("owner")).Value!.Messages);
    }

    /// <summary>Maps an exhausted persistence failure to safe HTTP 503 without calling live delivery or fabricating a saved message.</summary>
    [Fact]
    public async Task HttpSend_PersistenceFailureDoesNotNotify()
    {
        var service = new MessagingMvcStub { Status = MessagingServiceStatus.PersistenceFailed }; var notifier = new MessagingNotifierSpy();
        await using var isolated = await MessagingRealtimeHost.StartAsync(includeMvc: true, configure: services =>
        {
            services.AddSingleton<IMessagingService>(service); services.AddSingleton<IMessageRealtimeNotifier>(notifier);
        });
        using var account = await isolated.AccountAsync("renter-a");
        using var response = await PostJsonAsync(account.Client, "/messages/1/send", new { content = "Unconfirmed", clientMessageId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode); var body = await BodyAsync(response);
        Assert.False(body.GetProperty("isSuccess").GetBoolean()); Assert.Equal(JsonValueKind.Null, body.GetProperty("data").ValueKind);
        Assert.Equal("Messages.PersistenceUnconfirmed", body.GetProperty("errors")[0].GetProperty("resourceKey").GetString()); Assert.Equal(0, notifier.Count);
    }

    /// <summary>Connects bounded before/after cursor pages to authoritative history without loading another conversation.</summary>
    [Fact]
    public async Task History_ReturnsStableOlderAndReconnectPages()
    {
        var ids = await SeedMessagesAsync(7); await SeedMessagesAsync(1, content: "Other thread", conversationId: 2);
        using var latest = await renter.Client.GetAsync("/messages/1/history?limit=3"); var last = (await BodyAsync(latest)).GetProperty("data");
        Assert.Equal(ids.Skip(4), MessageIds(last)); Assert.True(last.GetProperty("hasMore").GetBoolean()); Assert.Equal(ids[4], last.GetProperty("nextCursor").GetInt32());
        using var older = await renter.Client.GetAsync("/messages/1/history?limit=3&beforeMessageId=" + ids[4]);
        Assert.Equal(ids.Skip(1).Take(3), MessageIds((await BodyAsync(older)).GetProperty("data")));
        using var newer = await renter.Client.GetAsync("/messages/1/history?limit=3&afterMessageId=" + ids[0]);
        Assert.Equal(ids.Skip(1).Take(3), MessageIds((await BodyAsync(newer)).GetProperty("data")));
        using var terminal = await renter.Client.GetAsync("/messages/1/history?afterMessageId=" + ids[^1]);
        var empty = (await BodyAsync(terminal)).GetProperty("data"); Assert.Empty(MessageIds(empty)); Assert.False(empty.GetProperty("hasMore").GetBoolean());
        Assert.True(latest.Headers.CacheControl!.NoStore);
    }

    /// <summary>Preserves service limits and rejects malformed HTTP query values instead of silently using defaults.</summary>
    [Theory]
    [InlineData("/messages/1/history?limit=0")]
    [InlineData("/messages/1/history?limit=101")]
    [InlineData("/messages/1/history?beforeMessageId=0")]
    [InlineData("/messages/1/history?beforeMessageId=1&afterMessageId=2")]
    [InlineData("/messages/1/history?limit=PRIVATE-INVALID")]
    [InlineData("/messages/unread-count?conversationId=PRIVATE-INVALID")]
    [InlineData("/messages?pageNumber=0")]
    [InlineData("/messages?pageSize=101")]
    [InlineData("/messages?pageNumber=PRIVATE-INVALID")]
    public async Task Queries_RejectInvalidFiltersAndBinding(string path)
    {
        using var response = await renter.Client.GetAsync(path); Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await BodyAsync(response); Assert.Equal("ValidationFailed", body.GetProperty("status").GetString());
        Assert.NotEmpty(body.GetProperty("errors").EnumerateArray()); Assert.DoesNotContain("PRIVATE-INVALID", body.GetRawText());
    }

    /// <summary>Rejects a cursor from another conversation and never authorizes it merely because its message ID exists.</summary>
    [Fact]
    public async Task History_RejectsCrossConversationCursor()
    {
        var other = await SeedMessagesAsync(1, conversationId: 2);
        using var response = await renter.Client.GetAsync("/messages/1/history?beforeMessageId=" + other[0]);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Messages.InvalidCursor", (await BodyAsync(response)).GetProperty("errors")[0].GetProperty("resourceKey").GetString());
    }

    /// <summary>Updates only eligible received rows through an observed boundary, preserving own outgoing/newer messages and prior timestamps.</summary>
    [Fact]
    public async Task Reads_PreserveObservedBoundaryOwnMessagesAndOriginalReceipts()
    {
        var first = (await SeedMessagesAsync(1))[0]; var own = (await SeedMessagesAsync(1, "renter-a"))[0]; var newer = (await SeedMessagesAsync(1))[0];
        using var response = await PostJsonAsync(renter.Client, "/messages/1/read", new { throughMessageId = own, conversationId = 2, readerId = "owner", readAtUtc = "2000-01-01" });
        var body = await BodyAsync(response); Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal(1, body.GetProperty("data").GetProperty("newlyReadCount").GetInt32());
        using var scope = host.Application.Services.CreateScope(); var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var receipt = (await database.Messages.AsNoTracking().SingleAsync(message => message.MessageId == first)).ReadAtUtc;
        Assert.NotNull(receipt); Assert.NotEqual(new DateTime(2000, 1, 1), receipt);
        using var repeat = await PostJsonAsync(renter.Client, "/messages/1/read", new { throughMessageId = own });
        Assert.True((await BodyAsync(repeat)).GetProperty("alreadyApplied").GetBoolean());
        Assert.Equal(receipt, (await database.Messages.AsNoTracking().SingleAsync(message => message.MessageId == first)).ReadAtUtc);
        Assert.Null((await database.Messages.AsNoTracking().SingleAsync(message => message.MessageId == own)).ReadAtUtc);
        Assert.Null((await database.Messages.AsNoTracking().SingleAsync(message => message.MessageId == newer)).ReadAtUtc);
        using var unread = await renter.Client.GetAsync("/messages/unread-count?conversationId=1");
        Assert.Equal(1, (await BodyAsync(unread)).GetProperty("data").GetProperty("unreadCount").GetInt32());
    }

    /// <summary>A message arriving after the client's history snapshot remains unread when only the earlier observed point is acknowledged.</summary>
    [Fact]
    public async Task Reads_KeepLaterHttpArrivalUnread()
    {
        var observed = (await SeedMessagesAsync(1))[0]; using var initial = await renter.Client.GetAsync("/messages/1/history");
        Assert.Equal(observed, MessageIds((await BodyAsync(initial)).GetProperty("data")).Single());
        using var owner = await host.AccountAsync("owner");
        using var arrival = await PostJsonAsync(owner.Client, "/messages/1/send", new { content = "Arrived later", clientMessageId = Guid.NewGuid() });
        var newId = (await BodyAsync(arrival)).GetProperty("data").GetProperty("messageId").GetInt32();
        using var read = await PostJsonAsync(renter.Client, "/messages/1/read", new { throughMessageId = observed }); Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var scope = host.Application.Services.CreateScope();
        Assert.Null((await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Messages.AsNoTracking().SingleAsync(message => message.MessageId == newId)).ReadAtUtc);
    }

    /// <summary>Returns safe validation failures for missing or cross-conversation observed boundaries.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(999)]
    public async Task Reads_RejectInvalidOrCrossConversationBoundaries(int through)
    {
        await SeedMessagesAsync(1, conversationId: 2);
        using var response = await PostJsonAsync(renter.Client, "/messages/1/read", new { throughMessageId = through });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Messages.InvalidCursor", (await BodyAsync(response)).GetProperty("errors")[0].GetProperty("resourceKey").GetString());
    }

    /// <summary>Counts only the authenticated user's received unread rows across relevant conversation scopes.</summary>
    [Fact]
    public async Task UnreadCounts_AreScopedAndNeverAcknowledge()
    {
        await SeedMessagesAsync(2); await SeedMessagesAsync(3, conversationId: 2); await SeedMessagesAsync(1, "other-owner", conversationId: 3);
        using var total = await renter.Client.GetAsync("/messages/unread-count"); using var one = await renter.Client.GetAsync("/messages/unread-count?conversationId=1");
        Assert.Equal(3, (await BodyAsync(total)).GetProperty("data").GetProperty("unreadCount").GetInt32());
        Assert.Equal(2, (await BodyAsync(one)).GetProperty("data").GetProperty("unreadCount").GetInt32());
        using var scope = host.Application.Services.CreateScope(); Assert.False(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Messages.AnyAsync(message => message.ReadAtUtc != null));
    }

    /// <summary>Observes persisted history as soon as an HTTP send produces a real SignalR hint, with correct audiences and replay suppression.</summary>
    [Fact]
    public async Task HttpSend_NotifiesOnlyAfterCommitAndSkipsFailedOrRepeatedSubmissions()
    {
        using var owner = await host.AccountAsync("owner"); using var rival = await host.AccountAsync("renter-b");
        await using var ownerThread = await owner.ConnectAsync(); await ownerThread.InvokeAsync("JoinConversation", 1);
        await using var senderTab = await renter.ConnectAsync(); await using var unrelated = await rival.ConnectAsync();
        var token = Guid.NewGuid(); var pending = PostJsonAsync(renter.Client, "/messages/1/send", new { content = "PRIVATE-BODY", clientMessageId = token });
        var firstEvent = await ownerThread.NextEventAsync(); var eventId = firstEvent.GetProperty("arguments")[0].GetProperty("messageId").GetInt32();
        Assert.Contains((await host.HistoryAsync("owner")).Value!.Messages, message => message.MessageId == eventId);
        using var response = await pending; Assert.Equal(HttpStatusCode.OK, response.StatusCode); var body = await BodyAsync(response);
        Assert.Equal(eventId, body.GetProperty("data").GetProperty("messageId").GetInt32()); Assert.Equal("Dispatched", body.GetProperty("notificationStatus").GetString());
        var secondEvent = await ownerThread.NextEventAsync(); var senderHint = await senderTab.NextEventAsync();
        Assert.Equal("ConversationUpdated", senderHint.GetProperty("target").GetString());
        foreach (var hint in new[] { firstEvent, secondEvent, senderHint })
        {
            Assert.Equal(2, hint.GetProperty("arguments")[0].EnumerateObject().Count()); Assert.DoesNotContain("PRIVATE-BODY", hint.GetRawText());
            Assert.DoesNotContain(token.ToString(), hint.GetRawText());
        }
        Assert.False(await unrelated.HasEventAsync());
        using var duplicate = await PostJsonAsync(renter.Client, "/messages/1/send", new { content = "PRIVATE-BODY", clientMessageId = token });
        Assert.True((await BodyAsync(duplicate)).GetProperty("alreadyApplied").GetBoolean());
        using var invalid = await PostJsonAsync(renter.Client, "/messages/1/send", new { content = " ", clientMessageId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode); Assert.False(await ownerThread.HasEventAsync()); Assert.False(await senderTab.HasEventAsync());
        Assert.Single((await host.HistoryAsync("owner")).Value!.Messages);
    }

    /// <summary>Rejects unsafe GET/POST route substitutions without changing persistent state.</summary>
    [Theory]
    [InlineData("GET", "/messages/start")]
    [InlineData("GET", "/messages/1/send")]
    [InlineData("GET", "/messages/1/read")]
    [InlineData("POST", "/messages/1/history")]
    [InlineData("POST", "/messages/unread-count")]
    public async Task Routes_EnforceHttpMethods(string method, string path)
    {
        using var response = await renter.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode); Assert.Empty((await host.HistoryAsync("renter-a")).Value!.Messages);
    }

    /// <summary>Requires JSON on asynchronous mutation endpoints without returning an unlocalized MVC content-type response.</summary>
    [Theory]
    [InlineData("send")]
    [InlineData("read")]
    public async Task JsonPosts_RejectUnsupportedContentType(string action)
    {
        var token = await TokenAsync(renter.Client); using var request = new HttpRequestMessage(HttpMethod.Post, "/messages/1/" + action)
            { Content = new StringContent("not-json", Encoding.UTF8, "text/plain") };
        request.Headers.Add("RequestVerificationToken", token); using var response = await renter.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("Messages.UnsupportedContentType", (await BodyAsync(response)).GetProperty("errors")[0].GetProperty("resourceKey").GetString());
    }

    /// <summary>Extracts stable persisted identifiers from a history response without using message timestamps as cursors.</summary>
    private static int[] MessageIds(JsonElement page) => page.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("messageId").GetInt32()).ToArray();
}
