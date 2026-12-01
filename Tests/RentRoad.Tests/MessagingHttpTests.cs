using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises real messaging MVC routing, Identity cookies, CSRF, JSON contracts and persistence only against a private loopback database.</summary>
public sealed partial class MessagingHttpTests : IAsyncLifetime
{
    private MessagingRealtimeHost host = null!;
    private RealtimeAccount renter = null!;

    /// <summary>Starts isolated production controllers/services with a test-only ViewResult inspector and actual Identity cookie authentication.</summary>
    public async Task InitializeAsync()
    {
        host = await MessagingRealtimeHost.StartAsync(includeMvc: true);
        renter = await host.AccountAsync("renter-a");
    }

    /// <summary>Closes all HTTP/server/database resources belonging to this test only.</summary>
    public async Task DisposeAsync() { renter.Dispose(); await host.DisposeAsync(); }

    /// <summary>Preserves browser page login challenges while JSON endpoints reject anonymous calls without returning login HTML.</summary>
    [Theory]
    [InlineData("GET", "/messages", 302)]
    [InlineData("GET", "/messages/1", 302)]
    [InlineData("GET", "/messages/1/history", 401)]
    [InlineData("GET", "/messages/unread-count", 401)]
    [InlineData("POST", "/messages/start", 401)]
    [InlineData("POST", "/messages/1/send", 401)]
    [InlineData("POST", "/messages/1/read", 401)]
    public async Task Authentication_UsesBrowserAndJsonContracts(string method, string path, int status)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Address };
        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(status, (int)response.StatusCode);
        if (status == 302) Assert.Contains("/Identity/Account/Login", response.Headers.Location!.ToString());
        else Assert.DoesNotContain("<html", await response.Content.ReadAsStringAsync());
    }

    /// <summary>Requires a genuine matching antiforgery token on every state-changing route, including JSON posts.</summary>
    [Theory]
    [InlineData("start", false)]
    [InlineData("start", true)]
    [InlineData("1/send", false)]
    [InlineData("1/send", true)]
    [InlineData("1/read", false)]
    [InlineData("1/read", true)]
    public async Task Posts_RejectMissingOrTamperedAntiforgery(string route, bool tampered)
    {
        await TokenAsync(renter.Client);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/messages/" + route)
        {
            Content = route == "start" ? new FormUrlEncodedContent(new Dictionary<string, string> { ["ListingId"] = "2" })
                : JsonContent.Create(new { content = "Must not save", clientMessageId = Guid.NewGuid(), throughMessageId = 1 })
        };
        if (tampered) request.Headers.Add("RequestVerificationToken", "tampered");
        using var response = await renter.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await BodyAsync(response); Assert.False(body.GetProperty("isSuccess").GetBoolean());
        Assert.Equal("Messages.InvalidAntiforgeryToken", body.GetProperty("errors")[0].GetProperty("resourceKey").GetString());
        Assert.Empty((await host.HistoryAsync("renter-a")).Value!.Messages);
    }

    /// <summary>Rejects another authenticated user's token even when both users have valid cookies and antiforgery cookies.</summary>
    [Theory]
    [InlineData("start")]
    [InlineData("1/send")]
    [InlineData("1/read")]
    public async Task Posts_RejectWrongUserToken(string route)
    {
        var wrong = await TokenAsync(renter.Client); using var owner = await host.AccountAsync("owner"); await TokenAsync(owner.Client);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/messages/" + route)
        {
            Content = route == "start" ? new FormUrlEncodedContent(new Dictionary<string, string> { ["ListingId"] = "3" })
                : JsonContent.Create(new { content = "Must not save", clientMessageId = Guid.NewGuid(), throughMessageId = 1 })
        };
        request.Headers.Add("RequestVerificationToken", wrong);
        using var response = await owner.Client.SendAsync(request); Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>Creates and reuses the current renter's pair using PRG, ignoring forged identities and redirect destinations.</summary>
    [Fact]
    public async Task Start_CreatesReusesAndRedirectsOnlyToTrustedConversation()
    {
        var token = await TokenAsync(renter.Client);
        var values = new Dictionary<string, string> { ["ListingId"] = "2", ["RenterId"] = "renter-b", ["OwnerId"] = "outsider",
            ["ReturnUrl"] = "https://unrelated.invalid", ["__RequestVerificationToken"] = token };
        using var first = await renter.Client.PostAsync("/messages/start", new FormUrlEncodedContent(values));
        using var second = await renter.Client.PostAsync("/messages/start", new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode); Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.StartsWith("/messages/", first.Headers.Location!.ToString()); Assert.DoesNotContain("unrelated", first.Headers.Location.ToString());
        using var scope = host.Application.Services.CreateScope(); var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var pair = await context.Conversations.AsNoTracking().SingleAsync(conversation => conversation.ListingId == 2);
        Assert.Equal("renter-a", pair.RenterId); Assert.EndsWith("/" + pair.ConversationId, first.Headers.Location.ToString());
    }

    /// <summary>Preserves the existing self-start and published-only new conversation policy.</summary>
    [Theory]
    [InlineData("owner", 1, 403)]
    [InlineData("renter-a", 4, 404)]
    [InlineData("renter-a", 5, 404)]
    [InlineData("renter-a", 6, 404)]
    [InlineData("renter-a", 999, 404)]
    public async Task Start_DelegatesEligibilityAndOwnership(string actor, int listingId, int status)
    {
        using var account = await host.AccountAsync(actor); var token = await TokenAsync(account.Client);
        using var response = await account.Client.PostAsync("/messages/start", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["ListingId"] = listingId.ToString(), ["__RequestVerificationToken"] = token }));
        Assert.Equal(status, (int)response.StatusCode); Assert.False((await BodyAsync(response)).GetProperty("isSuccess").GetBoolean());
    }

    /// <summary>Inspects page ViewModels through the isolated filter without creating or rendering placeholder product Views.</summary>
    [Fact]
    public async Task Pages_PrepareSafeBoundedModelsAndPathBaseAwareEndpointsWithoutReadingMessages()
    {
        await SeedMessagesAsync(1, "owner", "PRIVATE-BODY <script>");
        using var inbox = await renter.Client.GetAsync("/messages?pageNumber=2&pageSize=1"); var page = (await BodyAsync(inbox)).GetProperty("model");
        Assert.Equal(2, page.GetProperty("totalCount").GetInt32()); Assert.Equal(2, page.GetProperty("pageNumber").GetInt32());
        Assert.Equal(1, page.GetProperty("pageSize").GetInt32()); Assert.Single(page.GetProperty("conversations").EnumerateArray());
        using var conversation = await renter.Client.GetAsync("/demo/messages/1"); var prepared = await BodyAsync(conversation);
        Assert.Equal("Conversation", prepared.GetProperty("view").GetString()); var model = prepared.GetProperty("model");
        Assert.False(model.GetProperty("conversation").GetProperty("isOwner").GetBoolean());
        Assert.Equal("/demo/hubs/messages", model.GetProperty("realtime").GetProperty("hubUrl").GetString());
        Assert.Equal("/demo/messages/1/send", model.GetProperty("endpoints").GetProperty("sendUrl").GetString());
        Assert.Equal("RequestVerificationToken", model.GetProperty("antiforgeryHeaderName").GetString());
        Assert.Equal(JsonValueKind.Null, model.GetProperty("sendInput").GetProperty("clientMessageId").ValueKind);
        Assert.Equal(1, model.GetProperty("history").GetProperty("messages").GetArrayLength());
        Assert.DoesNotContain("PRIVATE-STAMP", model.GetRawText()); Assert.DoesNotContain("example.invalid", model.GetRawText());
        Assert.True(conversation.Headers.CacheControl!.NoStore);
        using var unread = await renter.Client.GetAsync("/messages/unread-count?conversationId=1");
        Assert.Equal(1, (await BodyAsync(unread)).GetProperty("data").GetProperty("unreadCount").GetInt32());
        using var outsider = await host.AccountAsync("outsider"); using var empty = await outsider.Client.GetAsync("/messages");
        Assert.Equal(0, (await BodyAsync(empty)).GetProperty("model").GetProperty("totalCount").GetInt32());
    }

    /// <summary>Allows retained archived context but preserves the existing renter/owner image policy.</summary>
    [Fact]
    public async Task ArchivedPages_RetainParticipantAccessWithoutPrivateImageLeaks()
    {
        await host.ArchiveListingAsync();
        using var response = await renter.Client.GetAsync("/messages/1"); var renterContext = (await BodyAsync(response)).GetProperty("model").GetProperty("conversation");
        Assert.False(renterContext.GetProperty("isListingPublic").GetBoolean()); Assert.Equal(JsonValueKind.Null, renterContext.GetProperty("image").ValueKind);
        using var owner = await host.AccountAsync("owner"); using var owned = await owner.Client.GetAsync("/messages/1");
        Assert.Equal(1, (await BodyAsync(owned)).GetProperty("model").GetProperty("conversation").GetProperty("image").GetProperty("listingImageId").GetInt32());
    }

    /// <summary>Returns the same private/missing JSON for unrelated owners and renters on context, history, counts and mutations.</summary>
    [Theory]
    [InlineData("renter-b")]
    [InlineData("other-owner")]
    [InlineData("outsider")]
    public async Task Endpoints_PreserveMissingAndUnauthorizedEquivalence(string actor)
    {
        var ids = await SeedMessagesAsync(1); using var account = await host.AccountAsync(actor);
        foreach (var suffix in new[] { "", "/history" })
        {
            using var denied = await account.Client.GetAsync("/messages/1" + suffix); using var absent = await account.Client.GetAsync("/messages/999" + suffix);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode); Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
            Assert.Equal((await BodyAsync(denied)).GetRawText(), (await BodyAsync(absent)).GetRawText());
        }
        using var count = await account.Client.GetAsync("/messages/unread-count?conversationId=1"); Assert.Equal(HttpStatusCode.NotFound, count.StatusCode);
        using var send = await PostJsonAsync(account.Client, "/messages/1/send", new { content = "Forged", clientMessageId = Guid.NewGuid() });
        using var read = await PostJsonAsync(account.Client, "/messages/1/read", new { throughMessageId = ids[0] });
        Assert.Equal(HttpStatusCode.NotFound, send.StatusCode); Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
    }

    /// <summary>Preserves exact message text, trusts only the cookie sender/route, and returns safe persisted values.</summary>
    [Fact]
    public async Task Send_UsesTrustedSenderAndRouteWithoutOverposting()
    {
        var text = "  <script>plain & café 🌲</script>\n  "; var token = Guid.NewGuid();
        using var response = await PostJsonAsync(renter.Client, "/messages/1/send", new
        {
            content = text, clientMessageId = token, senderId = "owner", renterId = "renter-b", ownerId = "outsider", conversationId = 2,
            messageId = 999, sentAtUtc = "2000-01-01", readAtUtc = "2000-01-01", status = "Completed"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); var body = await BodyAsync(response); var message = body.GetProperty("data");
        Assert.Equal("Success", body.GetProperty("status").GetString()); Assert.Equal("Dispatched", body.GetProperty("notificationStatus").GetString());
        Assert.Equal(text, message.GetProperty("content").GetString()); Assert.Equal(token, message.GetProperty("clientMessageId").GetGuid());
        Assert.True(message.GetProperty("isMine").GetBoolean()); Assert.Equal(1, message.GetProperty("conversationId").GetInt32());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("readAtUtc").ValueKind); Assert.DoesNotContain("<script>", body.GetRawText());
        using var scope = host.Application.Services.CreateScope(); var stored = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Messages.AsNoTracking().SingleAsync();
        Assert.Equal("renter-a", stored.SenderId); Assert.Equal(text, stored.Content); Assert.NotEqual(999, stored.MessageId);
    }

    /// <summary>Returns the same persisted message for retry and a localized conflict for changed content using that token.</summary>
    [Fact]
    public async Task Send_RetriesIdempotentlyAndRejectsChangedContent()
    {
        var token = Guid.NewGuid();
        using var first = await PostJsonAsync(renter.Client, "/messages/1/send", new { content = "Saved", clientMessageId = token });
        using var retry = await PostJsonAsync(renter.Client, "/messages/1/send", new { content = "Saved", clientMessageId = token });
        var original = await BodyAsync(first); var repeated = await BodyAsync(retry);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode); Assert.True(repeated.GetProperty("alreadyApplied").GetBoolean());
        Assert.Equal("Skipped", repeated.GetProperty("notificationStatus").GetString());
        Assert.Equal(original.GetProperty("data").GetRawText(), repeated.GetProperty("data").GetRawText());
        using var conflict = await PostJsonAsync(renter.Client, "/messages/1/send", new { content = "Different", clientMessageId = token });
        var error = (await BodyAsync(conflict)).GetProperty("errors")[0]; Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("ClientMessageId", error.GetProperty("field").GetString()); Assert.Equal("Messages.DuplicateTokenConflict", error.GetProperty("resourceKey").GetString());
        Assert.Equal(SharedResource.Get("Messages.DuplicateTokenConflict"), error.GetProperty("message").GetString());
        Assert.Single((await host.HistoryAsync("renter-a")).Value!.Messages);
    }

    /// <summary>Delegates required content, model maximum and valid parsed GUID validation to the existing service.</summary>
    [Theory]
    [InlineData("NullContent", "Messages.InvalidContent")]
    [InlineData("Whitespace", "Messages.InvalidContent")]
    [InlineData("TooLong", "Messages.ContentTooLong")]
    [InlineData("MissingGuid", "Messages.InvalidClientMessageId")]
    [InlineData("EmptyGuid", "Messages.InvalidClientMessageId")]
    public async Task Send_ReturnsLocalizedServiceValidation(string invalid, string key)
    {
        using var response = await PostJsonAsync(renter.Client, "/messages/1/send", new
        {
            content = invalid == "NullContent" ? null : invalid == "Whitespace" ? " \n\t" : invalid == "TooLong" ? new string('x', 2001) : "Valid",
            clientMessageId = invalid == "MissingGuid" ? (Guid?)null : invalid == "EmptyGuid" ? Guid.Empty : Guid.NewGuid()
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await BodyAsync(response)).GetProperty("errors").EnumerateArray().Single(item => item.GetProperty("resourceKey").GetString() == key);
        Assert.NotEqual(key, error.GetProperty("message").GetString()); Assert.Empty((await host.HistoryAsync("renter-a")).Value!.Messages);
    }

    /// <summary>Sanitizes malformed UUID/JSON values rather than returning attempted private strings or serializer diagnostics.</summary>
    [Theory]
    [InlineData("{\"content\":\"Text\",\"clientMessageId\":\"PRIVATE-INVALID\"}")]
    [InlineData("{\"content\":PRIVATE-INVALID}")]
    public async Task Send_SanitizesMalformedBinding(string content)
    {
        var token = await TokenAsync(renter.Client); using var request = new HttpRequestMessage(HttpMethod.Post, "/messages/1/send")
            { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        request.Headers.Add("RequestVerificationToken", token);
        using var response = await renter.Client.SendAsync(request); Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain("PRIVATE-INVALID", raw); Assert.DoesNotContain("JsonException", raw);
        Assert.Equal("ValidationFailed", (await BodyAsync(response)).GetProperty("status").GetString());
    }

    /// <summary>Issues a real matching user-bound token through the ignored host-only endpoint.</summary>
    private static async Task<string> TokenAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/__isolated/antiforgery"); var body = await BodyAsync(response);
        Assert.Equal("RequestVerificationToken", body.GetProperty("headerName").GetString());
        return body.GetProperty("token").GetString()!;
    }

    /// <summary>Posts JSON using the application's standard antiforgery header and this authenticated cookie jar.</summary>
    private static async Task<HttpResponseMessage> PostJsonAsync<T>(HttpClient client, string path, T value)
    {
        var token = await TokenAsync(client); using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(value) };
        request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request);
    }

    /// <summary>Reads a JSON snapshot without introducing production response parsing code.</summary>
    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); return body.RootElement.Clone();
    }

    /// <summary>Seeds deterministic messages only into the host's private relational fixture.</summary>
    private async Task<int[]> SeedMessagesAsync(int count, string sender = "owner", string content = "Fixture message", int conversationId = 1)
    {
        using var scope = host.Application.Services.CreateScope(); var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = Enumerable.Range(0, count).Select(index => new Message { ConversationId = conversationId, SenderId = sender,
            Content = content, SentAtUtc = DateTime.UnixEpoch.AddMinutes(index) }).ToArray();
        database.Messages.AddRange(rows); await database.SaveChangesAsync(); return rows.Select(message => message.MessageId).ToArray();
    }
}
