using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Renders real compiled messaging Razor with private relational fixtures, actual cookies and no production entry point.</summary>
public sealed class MessagingRazorTests : IAsyncLifetime
{
    private MessagingRealtimeHost host = null!;
    private RealtimeAccount renter = null!;

    /// <summary>Enables real Razor rendering solely for this isolated HTTP host.</summary>
    public async Task InitializeAsync()
    {
        host = await MessagingRealtimeHost.StartAsync(includeMvc: true, renderViews: true);
        renter = await host.AccountAsync("renter-a");
    }

    /// <summary>Disposes the ephemeral host, authenticated browser jar and private database.</summary>
    public async Task DisposeAsync() { renter.Dispose(); await host.DisposeAsync(); }

    /// <summary>Renders both real pages and locally served official assets under the existing layout and theme controls.</summary>
    [Theory]
    [InlineData("/messages", ">Messages</h1>")]
    [InlineData("/messages/1", "owner display")]
    public async Task Pages_RenderCompiledViewsWithScopedAssets(string url, string label)
    {
        using var response = await renter.Client.GetAsync(url);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(label, html);
        Assert.DoesNotContain("data-theme-toggle", html);
        Assert.Contains("href=\"/settings\"", html);
        Assert.Contains("/css/messaging.css?v=", html);
        Assert.Contains("/js/messaging.js?v=", html);
        Assert.Contains("/lib/microsoft/signalr/dist/browser/signalr.min.js?v=", html);
        Assert.Contains("id=\"messaging-config\"", html);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.DoesNotContain("PRIVATE-STAMP", html);
        Assert.DoesNotContain("example.invalid", html);
        Assert.DoesNotContain("private-fixture", html);
        Assert.DoesNotContain("private.png", html);
    }

    /// <summary>Checks empty inbox and history guidance without inventing messages or auto-acknowledging received records.</summary>
    [Fact]
    public async Task EmptyStates_UseLocalizedGuidance()
    {
        using var outsider = await host.AccountAsync("outsider");
        var inbox = await outsider.Client.GetStringAsync("/messages");
        Assert.Contains("A conversation starts here", inbox);
        var conversation = await renter.Client.GetStringAsync("/messages/1");
        Assert.Contains("No messages yet. Say hello", conversation);
        Assert.Contains("data-message-input disabled", conversation);
        Assert.Contains("maxlength=\"2000\"", conversation);
        Assert.Contains("data-message-form", conversation);
    }

    /// <summary>Preserves user-authored plain text and hostile JSON characters without executable HTML in either presentation boundary.</summary>
    [Fact]
    public async Task Messages_AreEncodedInMarkupAndSerializedConfiguration()
    {
        await host.SaveAsync("owner", new("<script>alert('private')</script>\n  & text", Guid.NewGuid()));
        var html = await renter.Client.GetStringAsync("/messages/1");
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.Contains("\\u003Cscript\\u003E", html);
        Assert.Contains("message-row-received", html);
        var count = await renter.Client.GetFromJsonAsync<JsonElement>("/messages/unread-count?conversationId=1");
        Assert.Equal(1, count.GetProperty("data").GetProperty("unreadCount").GetInt32());
    }

    /// <summary>Retains archived conversation context without private image URLs or links to unavailable public details.</summary>
    [Fact]
    public async Task ArchivedListing_RenterSeesPlaceholderAndRetainedHistory()
    {
        await host.ArchiveListingAsync();
        var html = await renter.Client.GetStringAsync("/messages/1");
        Assert.Contains("Archived", html);
        Assert.Contains("no longer publicly available", html);
        Assert.DoesNotContain("/listings/1/images/1", html);
        Assert.DoesNotContain("href=\"/listings/1\"", html);
        Assert.Contains("owner display", html);
    }

    /// <summary>Excludes another user's inbox and private conversation content at the real HTTP boundary.</summary>
    [Fact]
    public async Task PrivateConversation_RemainsUnavailableToUnrelatedAccount()
    {
        using var outsider = await host.AccountAsync("outsider");
        using var response = await outsider.Client.GetAsync("/messages/1");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var html = await outsider.Client.GetStringAsync("/messages");
        Assert.DoesNotContain("data-conversation-id=\"1\"", html);
    }

    /// <summary>Uses the actual Razor-generated user-bound anti-forgery field in a successful JSON submission and rejects missing headers.</summary>
    [Fact]
    public async Task ComposerToken_ProtectsActualJsonSubmission()
    {
        var html = await renter.Client.GetStringAsync("/messages/1");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        var submission = new { content = "  Exact composition\nsecond line  ", clientMessageId = Guid.NewGuid() };
        using var rejected = await renter.Client.PostAsJsonAsync("/messages/1/send", submission);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/messages/1/send") { Content = JsonContent.Create(submission) };
        request.Headers.Add("RequestVerificationToken", WebUtility.HtmlDecode(token));
        using var accepted = await renter.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var body = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(submission.content, body.GetProperty("data").GetProperty("content").GetString());
        var after = await renter.Client.GetStringAsync("/messages/1");
        Assert.Contains("message-row-mine", after);
        Assert.Contains("second line", after);
    }

    /// <summary>Preserves inbox page size and service pagination through real tag helper links.</summary>
    [Fact]
    public async Task InboxPagination_PreservesPageSizeAndDirection()
    {
        var first = await renter.Client.GetStringAsync("/messages?pageSize=1");
        Assert.Contains("pageNumber=2", first);
        Assert.Contains("pageSize=1", first);
        Assert.Contains("rel=\"next\"", first);
        var second = await renter.Client.GetStringAsync("/messages?pageSize=1&pageNumber=2");
        Assert.Contains("rel=\"prev\"", second);
        Assert.Contains("Conversation page 2 of 2", second);
    }

    /// <summary>Returns a controlled missing-image response from the isolated storage stub rather than resolving any live storage service.</summary>
    [Fact]
    public async Task FixtureImages_UseIsolatedMissingStorageFallback()
    {
        using var response = await renter.Client.GetAsync("/listings/1/images/1");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>Serves the pinned browser bundle, scoped responsive CSS and exact source map locally with no runtime CDN.</summary>
    [Theory]
    [InlineData("/lib/microsoft/signalr/dist/browser/signalr.min.js", "HubConnectionBuilder")]
    [InlineData("/lib/microsoft/signalr/dist/browser/signalr.min.js.map", "sourcesContent")]
    [InlineData("/css/messaging.css", "--rr-primary")]
    [InlineData("/js/messaging.js", "afterMessageId")]
    public async Task StaticAssets_AreLocalAndAvailable(string path, string expected)
    {
        var content = await renter.Client.GetStringAsync(path);
        Assert.Contains(expected, content);
    }
}
