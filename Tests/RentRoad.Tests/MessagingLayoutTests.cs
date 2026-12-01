using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies the compiled messaging workspace and contextual navigation with private users and databases only.</summary>
public sealed class MessagingLayoutTests : IAsyncLifetime
{
    private MessagingRealtimeHost host = null!;
    private RealtimeAccount renter = null!;

    /// <summary>Starts authorized production MVC projections and Razor against the disposable fixture.</summary>
    public async Task InitializeAsync()
    {
        host = await MessagingRealtimeHost.StartAsync(includeMvc: true, renderViews: true);
        renter = await host.AccountAsync("renter-a");
    }

    /// <summary>Disposes all resources owned by this fixture.</summary>
    public async Task DisposeAsync() { renter.Dispose(); await host.DisposeAsync(); }

    /// <summary>Both direct routes render the same viewport shell and separate scrolling panels without refresh controls.</summary>
    [Theory]
    [InlineData("/messages", false)]
    [InlineData("/messages/1", true)]
    public async Task Routes_RenderUnifiedViewportWorkspace(string path, bool active)
    {
        var html = await renter.Client.GetStringAsync(path);
        Assert.Contains("site-shell--messaging", html);
        Assert.Contains("data-messaging-workspace", html);
        Assert.Contains("data-conversation-sidebar", html); Assert.Contains("data-active-panel", html);
        Assert.Matches("<h1[^>]*>Messages</h1>", html);
        Assert.Contains("interactive-widget=resizes-content", html);
        Assert.Contains("messaging-workspace.js", html);
        var configText = Regex.Match(html, "<script type=\"application/json\" id=\"messaging-config\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value;
        using var config = JsonDocument.Parse(configText);
        Assert.StartsWith("/messages?", config.RootElement.GetProperty("inboxUrl").GetString());
        Assert.Equal("/messages", config.RootElement.GetProperty("workspaceUrl").GetString());
        Assert.DoesNotContain("data-refresh-history", html);
        var buttons = string.Join(" ", Regex.Matches(html, "<button.*?</button>", RegexOptions.Singleline).Select(match => match.Value));
        Assert.DoesNotContain("Refresh messages", buttons); Assert.DoesNotContain("Reload messages", buttons);
        Assert.DoesNotContain("Your messages</h1>", html);
        Assert.Equal(active, html.Contains("class=\"messages-page messages-workspace has-active-conversation\"", StringComparison.Ordinal));
    }

    /// <summary>The mailbox precedes the account dropdown, appears only once and preserves the unread binding and safe local route.</summary>
    [Fact]
    public async Task Mailbox_IsOutsideAccountDropdownAndBeforeItsToggle()
    {
        var html = await renter.Client.GetStringAsync("/messages/1");
        var mailbox = html.IndexOf("data-messages-navigation", StringComparison.Ordinal);
        var account = html.IndexOf("id=\"account-menu\"", StringComparison.Ordinal);
        Assert.True(mailbox > 0 && mailbox < account);
        Assert.Single(Regex.Matches(html, "data-messages-navigation").Cast<Match>());
        Assert.Contains("aria-label=\"Messages\" title=\"Messages\"", html);
        Assert.Contains("data-navigation-unread role=\"img\" hidden", html);
        var menu = Regex.Match(html, "<ul class=\"dropdown-menu.*?</ul>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("data-messages-navigation", menu);
        Assert.Contains("renter-a display", html); Assert.Contains("/settings", menu);
    }

    /// <summary>The active pane keeps the exact server limit, protected JSON form, top-aligned Send action and compact safe listing context.</summary>
    [Fact]
    public async Task ActivePanel_UsesCompactHeaderAndComposerContract()
    {
        var html = await renter.Client.GetStringAsync("/messages/1");
        var header = Regex.Match(html, "<header class=\"messages-chat-header\">.*?</header>", RegexOptions.Singleline).Value;
        Assert.Contains("owner display", header); Assert.Contains("/listings/1?conversationId=1", header);
        Assert.DoesNotContain("eyebrow", header);
        var form = Regex.Match(html, "<form class=\"messages-composer\".*?</form>", RegexOptions.Singleline).Value;
        Assert.Contains("messages-compose-row", form); Assert.Contains("rows=\"2\"", form);
        Assert.Contains("maxlength=\"2000\"", form); Assert.Contains("__RequestVerificationToken", form);
        Assert.Contains(">Send</button>", form); Assert.DoesNotContain("message-help", form);
        Assert.DoesNotContain("data-character-count", form);
        Assert.DoesNotContain("Enter to send", form);
        Assert.Contains("aria-describedby=\"message-feedback\"", form);
        Assert.True(form.IndexOf("<textarea", StringComparison.Ordinal) < form.IndexOf("data-send", StringComparison.Ordinal));
        Assert.Contains("aria-current=\"page\"", html);
    }

    /// <summary>Conversation previews occur below participant/listing context and retain stable links, paging and safe plain text.</summary>
    [Fact]
    public async Task Sidebar_PreservesPreviewOrderSelectionAndPagination()
    {
        await host.SaveAsync("owner", new("<b>Preview</b>", Guid.NewGuid()));
        var html = await renter.Client.GetStringAsync("/messages/1?pageSize=1");
        var row = Regex.Match(html, "<li[^>]*data-conversation-id=\"1\".*?</li>", RegexOptions.Singleline).Value;
        Assert.Contains("is-selected", row); Assert.Contains("&lt;b&gt;Preview&lt;/b&gt;", row);
        Assert.True(row.IndexOf("messages-inbox-person", StringComparison.Ordinal) < row.IndexOf("messages-inbox-preview", StringComparison.Ordinal));
        Assert.Contains("data-workspace-link", row); Assert.Contains("pageSize=1", row);
        Assert.Contains("rel=\"next\"", html);
    }

    /// <summary>Only a matching participant-authorized context can change a public listing's in-app Back destination.</summary>
    [Theory]
    [InlineData("renter-a", 1, true)] [InlineData("owner", 1, true)]
    [InlineData("outsider", 1, false)] [InlineData("renter-a", 2, false)]
    [InlineData("renter-a", 3, false)] [InlineData("renter-a", 999, false)]
    [InlineData("renter-a", -1, false)]
    public async Task ListingBack_ValidatesParticipantAndListing(string actor, int id, bool expected)
    {
        using var account = await host.AccountAsync(actor);
        var html = WebUtility.HtmlDecode(await account.Client.GetStringAsync($"/listings/1?conversationId={id}&returnUrl=https://unrelated.invalid"));
        var breadcrumb = Regex.Match(html, "<nav[^>]*class=\"details-breadcrumb\".*?</nav>", RegexOptions.Singleline).Value;
        Assert.Equal(expected, breadcrumb.Contains("Back to conversation", StringComparison.Ordinal));
        Assert.Contains(expected ? "href=\"/messages/1\"" : "href=\"/listings\"", breadcrumb);
        Assert.DoesNotContain("unrelated.invalid", breadcrumb);
    }

    /// <summary>Anonymous viewers retain Browse navigation even when a valid private context ID is supplied.</summary>
    [Fact]
    public async Task AnonymousListingBack_DoesNotTrustConversationId()
    {
        using var client = new HttpClient { BaseAddress = host.Address };
        var html = await client.GetStringAsync("/listings/1?conversationId=1");
        Assert.DoesNotContain("Back to conversation", html); Assert.DoesNotContain("data-messages-navigation", html);
    }

    /// <summary>Malformed sidebar inputs and guessed private conversation URLs remain rejected by existing service authorization.</summary>
    [Theory]
    [InlineData("/messages/1?pageSize=101", 400)]
    [InlineData("/messages/1?pageNumber=0", 400)]
    [InlineData("/messages/2", 404)]
    public async Task InvalidNavigation_RetainsHttpBoundaries(string path, int status)
    {
        using var response = await renter.Client.GetAsync(path); Assert.Equal(status, (int)response.StatusCode);
    }

    /// <summary>Archival keeps the selected chat accessible without a public listing link or renter access to private photos.</summary>
    [Fact]
    public async Task ArchivedContext_RemainsPrivateInCompactHeader()
    {
        await host.ArchiveListingAsync();
        var html = await renter.Client.GetStringAsync("/messages/1");
        var header = Regex.Match(html, "<header class=\"messages-chat-header\">.*?</header>", RegexOptions.Singleline).Value;
        Assert.Contains("Archived", header); Assert.DoesNotContain("href=\"/listings/1", header);
        Assert.DoesNotContain("/listings/1/images/1", html);
    }
}
