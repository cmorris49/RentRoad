using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies participant navigation, logout antiforgery and shared unread bindings.
/// </summary>
[Collection("Application shell workflows")]
public sealed class NavigationTests : ApplicationShellTestBase
{
    /// <summary>
    /// Uses one menu and unread binding while retaining secure desktop and mobile logout forms.
    /// </summary>
    /// <returns>A task representing the rendered navigation checks.</returns>
    [Fact]
    public async Task Navigation_UsesSingleCollapseAndSharedUnreadBinding()
    {
        var html = await owner.GetStringAsync("/");
        var header = Regex.Match(html, "<header[^>]*class=\"site-header\"[^>]*>.*?</header>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("data-theme-toggle", header);
        Assert.Single(Regex.Matches(header, "id=\"main-navigation\"").Cast<Match>());
        Assert.Single(Regex.Matches(header, "data-messages-navigation").Cast<Match>());
        Assert.Single(Regex.Matches(header, "data-navigation-unread").Cast<Match>());
        Assert.Contains("account-desktop", header);
        Assert.Contains("account-mobile", header);
        Assert.DoesNotContain("Manage account", header);
        Assert.Equal(2, Regex.Matches(header, "href=\"/settings\"").Count);
        var forms = Regex.Matches(header, "<form[^>]*action=\"[^\"]*/Identity/Account/Logout[^\"]*\".*?</form>", RegexOptions.Singleline);
        Assert.Equal(2, forms.Count);
        Assert.All(forms.Cast<Match>(), form =>
        {
            Assert.Contains("method=\"post\"", form.Value);
            Assert.Contains("__RequestVerificationToken", form.Value);
        });
        var anonymous = await host.Client.GetStringAsync("/");
        Assert.DoesNotContain("data-messages-navigation", anonymous);
        Assert.DoesNotContain("id=\"account-menu\"", anonymous);
        Assert.Contains("/Identity/Account/Login", anonymous);
        Assert.Contains("/Identity/Account/Register", anonymous);
    }

}
