using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises messaging entry points through real MVC, Identity cookies, private SQL fixtures and authenticated WebSockets.</summary>
public sealed class MessagingIntegrationTests : IAsyncLifetime
{
    private MessagingRealtimeHost host = null!;
    private RealtimeAccount renter = null!;
    private RealtimeAccount owner = null!;

    /// <summary>Starts compiled application Views and production participant services without production Program or Azure.</summary>
    public async Task InitializeAsync()
    {
        host = await MessagingRealtimeHost.StartAsync(includeMvc: true, renderViews: true);
        renter = await host.AccountAsync("renter-a");
        owner = await host.AccountAsync("owner");
    }

    /// <summary>Releases both authenticated sessions, isolated server and private database.</summary>
    public async Task DisposeAsync() { renter.Dispose(); owner.Dispose(); await host.DisposeAsync(); }

    /// <summary>Extracts only the named messaging form's real user-bound anti-forgery value.</summary>
    private static string StartToken(string html)
    {
        var form = Regex.Match(html, "<form[^>]*action=\"[^\"]*/messages/start\".*?</form>", RegexOptions.Singleline).Value;
        return WebUtility.HtmlDecode(Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
    }

    /// <summary>Uses the ordinary existing form POST, never client-supplied participant IDs.</summary>
    private static Task<HttpResponseMessage> StartAsync(HttpClient client, int listingId, string token) => client.PostAsync("/messages/start",
        new FormUrlEncodedContent(new Dictionary<string, string> { ["ListingId"] = listingId.ToString(), ["__RequestVerificationToken"] = token }));

    /// <summary>Sends JSON with a genuine token from the existing isolated anti-forgery helper.</summary>
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object data)
    {
        var token = await client.GetFromJsonAsync<JsonElement>("/__isolated/antiforgery");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(data) };
        request.Headers.Add("RequestVerificationToken", token.GetProperty("token").GetString());
        return await client.SendAsync(request);
    }

    /// <summary>Published listing forms post only ListingId and anti-forgery and retain the independent rental request action.</summary>
    [Fact]
    public async Task ListingDetails_RenterFormReusesConversationAndPreservesRentalAction()
    {
        var html = await renter.Client.GetStringAsync("/listings/1");
        Assert.Contains("Message Owner", html); Assert.Contains("/listings/1/request", html);
        var token = StartToken(html); Assert.NotEmpty(token);
        using var first = await StartAsync(renter.Client, 1, token);
        using var again = await StartAsync(renter.Client, 1, token);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/messages/1", first.Headers.Location!.ToString()); Assert.Equal(first.Headers.Location, again.Headers.Location);
        var form = Regex.Match(html, "<form[^>]*action=\"/messages/start\".*?</form>", RegexOptions.Singleline).Value;
        foreach (var name in new[] { "OwnerId", "RenterId", "SenderId", "ConversationId" }) Assert.DoesNotContain("name=\"" + name + "\"", form);
    }

    /// <summary>Signed-out messaging uses a GET login return to public details and cannot redirect through a state-changing request.</summary>
    [Fact]
    public async Task AnonymousDetails_ReturnLoginToDetailsAndDoNotLoadPrivateNavigation()
    {
        using var anonymous = new HttpClient { BaseAddress = host.Address };
        var html = WebUtility.HtmlDecode(await anonymous.GetStringAsync("/listings/1"));
        Assert.Contains("Log in to message the owner", html);
        var links = Regex.Matches(html, "href=\"([^\"]+)\"[^>]*>Log in to message the owner");
        var href = Assert.Single(links.Cast<Match>()).Groups[1].Value;
        Assert.Contains("/Identity/Account/Login?", href);
        Assert.Equal("/listings/1", QueryHelpers.ParseQuery(new Uri(host.Address, href).Query)["returnUrl"].ToString());
        Assert.DoesNotContain("/messages/start", html);
        Assert.DoesNotContain("data-messages-navigation", html);
        Assert.DoesNotContain("messaging-unread.js", html);
    }

    /// <summary>Own-listing controls do not offer a self-conversation and a forged POST remains forbidden by the existing service.</summary>
    [Fact]
    public async Task OwnListing_HidesMessagingAndServerStillForbidsSelfStart()
    {
        var html = await owner.Client.GetStringAsync("/listings/1");
        Assert.DoesNotContain("action=\"/messages/start\"", html);
        using var response = await PostAsync(owner.Client, "/messages/1/send", new { content = "Allowed existing conversation", clientMessageId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = await owner.Client.GetFromJsonAsync<JsonElement>("/__isolated/antiforgery");
        using var self = await StartAsync(owner.Client, 1, token.GetProperty("token").GetString()!);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
    }

    /// <summary>Private listings cannot expose details or acquire an unrelated new conversation through a stale button.</summary>
    [Theory]
    [InlineData(4)] [InlineData(5)] [InlineData(6)]
    public async Task PrivateListings_DoNotCreateNewConversations(int listingId)
    {
        using var details = await renter.Client.GetAsync("/listings/" + listingId); Assert.Equal(HttpStatusCode.NotFound, details.StatusCode);
        var token = await renter.Client.GetFromJsonAsync<JsonElement>("/__isolated/antiforgery");
        using var start = await StartAsync(renter.Client, listingId, token.GetProperty("token").GetString()!);
        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
    }

    /// <summary>Rental shortcuts match each trusted request's listing and renter; owners never receive renter-start forms.</summary>
    [Fact]
    public async Task RentalShortcuts_UseExactPairsAndPreserveHistoricalAccess()
    {
        await host.AddRentalAsync(1, renterId: "renter-a"); await host.AddRentalAsync(2, renterId: "renter-b");
        var incoming = await owner.Client.GetStringAsync("/rentals/incoming");
        var first = Card(incoming, 1); var second = Card(incoming, 2);
        Assert.Contains("href=\"/messages/1\"", first); Assert.DoesNotContain("href=\"/messages/2\"", first);
        Assert.Contains("href=\"/messages/2\"", second); Assert.DoesNotContain("href=\"/messages/1\"", second);
        Assert.DoesNotContain("action=\"/messages/start\"", incoming); Assert.Contains("Message Renter", incoming);
        var mine = await renter.Client.GetStringAsync("/rentals/mine");
        Assert.Contains("href=\"/messages/1\"", mine); Assert.DoesNotContain("data-rental-record=\"2\"", mine);
        await host.ArchiveListingAsync();
        var archived = await renter.Client.GetStringAsync("/rentals/mine");
        Assert.Contains("href=\"/messages/1\"", archived); Assert.DoesNotContain("href=\"/listings/1\"", archived);
        Assert.DoesNotContain("/listings/1/images/1", archived);
        using var retained = await renter.Client.GetAsync("/messages/1"); Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
    }

    /// <summary>Renters can start from published rental context while owner initiation remains an explicit unexpanded policy.</summary>
    [Fact]
    public async Task RentalWithoutConversation_OffersOnlyEligibleRenterStart()
    {
        await host.AddRentalAsync(1, listingId: 2);
        var mine = await renter.Client.GetStringAsync("/rentals/mine"); var token = StartToken(mine); Assert.NotEmpty(token);
        var incoming = await owner.Client.GetStringAsync("/rentals/incoming");
        Assert.Contains("The renter can start one", incoming); Assert.DoesNotContain("action=\"/messages/start\"", incoming);
        using var result = await StartAsync(renter.Client, 2, token); Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        Assert.Contains("href=\"" + result.Headers.Location + "\"", await owner.Client.GetStringAsync("/rentals/incoming"));
    }

    /// <summary>Historical rentals without a conversation cannot silently expand published-listing creation rules.</summary>
    [Fact]
    public async Task HistoricalRentalWithoutConversation_ExplainsUnavailableShortcut()
    {
        await host.AddRentalAsync(1, listingId: 6);
        var mine = await renter.Client.GetStringAsync("/rentals/mine");
        Assert.Contains("has no existing conversation", mine); Assert.DoesNotContain("action=\"/messages/start\"", mine);
        var incoming = await owner.Client.GetStringAsync("/rentals/incoming"); Assert.Contains("The renter can start one", incoming);
    }

    /// <summary>Navigation preserves account actions and loads one shared official client without a synchronous unread query.</summary>
    [Fact]
    public async Task Navigation_ProvidesScopedBadgeAndExactlyOneClientBundle()
    {
        var html = await renter.Client.GetStringAsync("/messages/1");
        Assert.Contains("data-messages-navigation", html); Assert.Contains("data-navigation-unread role=\"img\" hidden", html);
        Assert.Contains("renter-a display", html);
        foreach (var route in new[] { "/rentals/transactions?tab=renting", "/settings" }) Assert.Contains(route, html);
        Assert.Single(Regex.Matches(html, "<script src=\"/lib/microsoft/signalr/dist/browser/signalr.min.js").Cast<Match>());
        Assert.Single(Regex.Matches(html, "<script src=\"/js/messaging-realtime.js").Cast<Match>());
        Assert.Contains("/messages/unread-count", html);
        Assert.DoesNotContain("PRIVATE-STAMP", html); Assert.DoesNotContain("example.invalid", html);
    }

    /// <summary>Exercises listing entry, saved messages, owner inbox and multi-tab ID hints, exact retry, reads, reconnect and archival.</summary>
    [Fact]
    public async Task EndToEnd_TwoUsersMultipleTabsPersistReadReconnectAndRetainHistory()
    {
        var html = await renter.Client.GetStringAsync("/listings/2");
        using var started = await StartAsync(renter.Client, 2, StartToken(html));
        var id = int.Parse(started.Headers.Location!.ToString().Split('/')[^1]);
        await using var ownerTab = await owner.ConnectAsync(); await using var ownerSecondTab = await owner.ConnectAsync();
        await using var renterTab = await renter.ConnectAsync();
        await ownerTab.InvokeAsync("JoinConversation", id); await renterTab.InvokeAsync("JoinConversation", id);
        var token = Guid.NewGuid(); var body = new { content = "Exact <b>text</b>\nsecond line", clientMessageId = token };
        using var sent = await PostAsync(renter.Client, $"/messages/{id}/send", body); Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var saved = (await sent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data"); var messageId = saved.GetProperty("messageId").GetInt32();
        var firstEvent = await ownerTab.NextEventAsync(); Assert.DoesNotContain("Exact", firstEvent.GetRawText());
        var otherTabEvent = await ownerSecondTab.NextEventAsync(); Assert.Equal("ConversationUpdated", otherTabEvent.GetProperty("target").GetString());
        Assert.Equal(1, await CountAsync(owner.Client));
        var inbox = WebUtility.HtmlDecode(await owner.Client.GetStringAsync("/messages")); Assert.Contains("Exact <b>text</b>", inbox); Assert.Contains("1 unread message", inbox);
        using var replay = await PostAsync(renter.Client, $"/messages/{id}/send", body);
        Assert.True((await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("alreadyApplied").GetBoolean());
        using var conflict = await PostAsync(renter.Client, $"/messages/{id}/send", new { content = "Changed", clientMessageId = token }); Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var read = await PostAsync(owner.Client, $"/messages/{id}/read", new { throughMessageId = messageId }); Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(0, await CountAsync(owner.Client));
        using var reply = await PostAsync(owner.Client, $"/messages/{id}/send", new { content = "Reply", clientMessageId = Guid.NewGuid() }); Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var history = await renter.Client.GetFromJsonAsync<JsonElement>($"/messages/{id}/history?afterMessageId={messageId}"); Assert.Single(history.GetProperty("data").GetProperty("messages").EnumerateArray());
        await using var reconnected = await owner.ConnectAsync(); await reconnected.InvokeAsync("JoinConversation", id);
        var fetched = await owner.Client.GetFromJsonAsync<JsonElement>($"/messages/{id}/history"); Assert.Equal(2, fetched.GetProperty("data").GetProperty("messages").GetArrayLength());
        await host.ArchiveListingAsync(2);
        using var retained = await renter.Client.GetAsync($"/messages/{id}"); Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
    }

    /// <summary>Retrieves an aggregate only through the existing authenticated HTTP boundary.</summary>
    private static async Task<int> CountAsync(HttpClient client) => (await client.GetFromJsonAsync<JsonElement>("/messages/unread-count"))
        .GetProperty("data").GetProperty("unreadCount").GetInt32();

    /// <summary>Selects one rendered rental card so another renter's conversation link cannot mask incorrect pairing.</summary>
    private static string Card(string html, int id) => Regex.Match(html, "<article[^>]*data-rental-record=\"" + id + "\".*?</article>", RegexOptions.Singleline).Value;
}
