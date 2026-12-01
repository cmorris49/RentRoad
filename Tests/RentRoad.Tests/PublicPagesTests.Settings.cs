using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies compiled public-page settings contracts with the existing private host.
/// </summary>
public sealed partial class PublicPagesTests
{
    /// <summary>
    /// Opens the overview from both account navigation variants and preserves section deep links.
    /// </summary>
    /// <returns>A task representing the navigation checks.</returns>
    [Fact]
    public async Task SettingsNavigation_OpensOverviewWithoutManageAccount()
    {
        var html = await GetOwnerHtmlAsync("/");
        var header = Regex.Match(html, "<header[^>]*class=\"site-header\"[^>]*>.*?</header>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("Manage account", header);
        Assert.DoesNotContain("/settings?section=", header);
        Assert.Equal(2, Regex.Matches(header, "href=\"/settings\"").Count);
        var settings = await GetOwnerHtmlAsync("/settings");
        Assert.Contains("<h1 id=\"settings-heading\">Settings</h1>", settings);
        Assert.Contains("Account Management", settings);
        Assert.Contains("Accessibility", settings);
        Assert.Contains("Appearance", settings);
        Assert.Contains("/Identity/Account/Manage/Email", settings);
        Assert.DoesNotContain("data-theme-choice", settings);
        var settingsNav = Regex.Match(settings, "<nav[^>]*class=\"settings-navigation\"[^>]*>.*?</nav>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("aria-current=\"page\"", settingsNav);
        Assert.DoesNotContain("YOUR ACCOUNT", settings, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Displays the selected preference with separate desktop and mobile title semantics.
    /// </summary>
    /// <param name="section">The supported preference route.</param>
    /// <param name="heading">The localized selected section name.</param>
    /// <returns>A task representing the selected-panel checks.</returns>
    [Theory]
    [InlineData("theme", "Theme")]
    [InlineData("language", "Language")]
    public async Task SettingsSelection_UsesOneHeading(string section, string heading)
    {
        var html = await GetOwnerHtmlAsync("/settings?section=" + section);
        Assert.Contains($"<h1 class=\"settings-mobile-title\">{heading}</h1>", html);
        Assert.Contains($"class=\"settings-desktop-title\">{heading}</h2>", html);
        Assert.Equal(2, Regex.Matches(html, "<h1\\b").Count);
        Assert.True(html.IndexOf("class=\"settings-back\"", StringComparison.Ordinal)
            < html.IndexOf("<h1 class=\"settings-mobile-title\"", StringComparison.Ordinal));
        Assert.DoesNotContain("<h2>" + heading, html);
        Assert.DoesNotContain("Your theme preference is saved", html);
        Assert.DoesNotContain("YOUR ACCOUNT", html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Keeps original Identity forms reachable with their own page titles in the shared shell.
    /// </summary>
    /// <param name="page">The existing Identity page suffix.</param>
    /// <param name="heading">The title supplied by that framework page.</param>
    /// <returns>A task representing Identity route and heading verification.</returns>
    [Theory]
    [InlineData("", "Profile")]
    [InlineData("/Email", "Change email")]
    [InlineData("/ChangePassword", "Change password")]
    [InlineData("/PersonalData", "Personal Data")]
    public async Task IdentityPages_KeepTheirSelectedTitle(string page, string heading)
    {
        var html = await GetOwnerHtmlAsync("/Identity/Account/Manage" + page);
        Assert.Contains("settings-identity-content", html);
        Assert.Contains($"<h1 class=\"settings-mobile-title\">{heading}</h1>", html);
        Assert.Contains($"class=\"settings-desktop-title\">{heading}</h2>", html);
        Assert.Equal(2, Regex.Matches(html, "<h1\\b").Count);
        Assert.Contains("Back to Settings", html);
        Assert.Contains("<h1 id=\"settings-heading\">Settings</h1>", html);
    }

    /// <summary>
    /// Requests authenticated presentation using only the fixture's synthetic owner principal.
    /// </summary>
    /// <param name="path">The local application route to render.</param>
    /// <returns>The successful HTML response.</returns>
    private async Task<string> GetOwnerHtmlAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Test-Owner", "true");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Keeps the desktop Settings title and selected-panel titles without replacing Identity forms.
    /// </summary>
    /// <returns>A task representing responsive heading and navigation checks.</returns>
    [Fact]
    public async Task Settings_ContainsViewportSpecificHeadingHierarchy()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/settings?section=theme");
        request.Headers.Add("X-Test-Owner", "true");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<h1 id=\"settings-heading\">Settings</h1>", html);
        Assert.Contains("<h2 id=\"settings-section-heading\" class=\"settings-desktop-title\">Theme</h2>", html);
        Assert.Contains("<h1 class=\"settings-mobile-title\">Theme</h1>", html);
        Assert.Contains("Back to Settings", html);
        Assert.Contains("aria-current=\"page\"", html);
        Assert.Equal(3, Regex.Matches(html, "data-theme-choice").Count);
    }

}
