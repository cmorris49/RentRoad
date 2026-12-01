using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies compiled public-page homeshowcase contracts with the existing private host.
/// </summary>
public sealed partial class PublicPagesTests
{
    /// <summary>
    /// Reuses one accessible wordmark in the unchanged hero, navigation and footer structures.
    /// </summary>
    /// <returns>A task representing Home and shared branding checks.</returns>
    [Fact]
    public async Task Home_UsesSharedWordmarkAndRequestedCopy()
    {
        var html = await host.Client.GetStringAsync("/");
        var hero = Regex.Match(html, "<h1[^>]*id=\"home-heading\"[^>]*>.*?</h1>", RegexOptions.Singleline).Value;
        Assert.Contains("class=\"brand-wordmark\"", hero);
        Assert.Contains("class=\"visually-hidden\">RentRoad</span>", hero);
        Assert.Contains("class=\"brand-rent\">Rent</span>", hero);
        Assert.Contains("class=\"brand-road\">Road</span>", hero);
        Assert.Contains("class=\"brand-dot\">.</span>", hero);
        Assert.DoesNotContain("<br", hero);
        Assert.Equal(3, Regex.Matches(html, "class=\"brand-wordmark\"").Count);
        Assert.Equal(2, Regex.Matches(html, "Big plans\\. Less to own\\.").Count);
        Assert.DoesNotContain("Starting in Vancouver, British Columbia", html);
        Assert.DoesNotContain("More possibilities. Less to own.", html);
        Assert.DoesNotContain("A little closer. A lot more possible.", html);
        Assert.Contains("data-hero-showcase", html);
        Assert.Matches("hero-browse-link[^>]*><span[^>]*>Browse all rentals</span><span[^>]*aria-hidden=\"true\"[^>]*>→</span>", html);
    }

    /// <summary>
    /// Preserves real button elements and localized names while limiting visible content to decorative icons.
    /// </summary>
    /// <returns>A task representing the compiled control checks.</returns>
    [Fact]
    public async Task Home_UsesAccessibleIconControlsAsync()
    {
        var html = await host.Client.GetStringAsync("/");
        var showcase = Regex.Match(html, "<section[^>]*data-hero-showcase.*?</section>", RegexOptions.Singleline).Value;
        var buttons = Regex.Matches(showcase, "<button[^>]*>.*?</button>", RegexOptions.Singleline);

        Assert.Equal(3, buttons.Count);

        foreach (var (index, label) in new[] { "Previous listing", "Pause listing showcase", "Next listing" }.Index())
        {
            var button = buttons[index].Value;

            Assert.Contains("type=\"button\"", button);
            Assert.Contains($"aria-label=\"{label}\"", button);
            Assert.Contains($"title=\"{label}\"", button);
            Assert.Contains("aria-hidden=\"true\"", button);
            Assert.Contains("<svg", button);
            Assert.DoesNotContain("tabindex=\"-1\"", button);
            Assert.DoesNotContain("href=", button);
            Assert.DoesNotContain(label, button[(button.IndexOf('>') + 1)..]);
        }

        Assert.Contains("data-showcase-controls hidden", showcase);
        Assert.Contains("data-showcase-pause-icon", showcase);
        Assert.Contains("data-showcase-play-icon hidden", showcase);
        Assert.DoesNotContain("private-blob", showcase);
        Assert.Contains("id=\"popular-listings-track\"", html);
    }

    /// <summary>
    /// Uses intrinsic grid height and the exact navbar desktop query while reserving reachable controls.
    /// </summary>
    /// <returns>A task representing the served stylesheet checks.</returns>
    [Fact]
    public async Task Styles_ContainCardsAndMatchNavbarBreakpointAsync()
    {
        var css = await host.Client.GetStringAsync("/css/hero-listing-showcase.css");
        var stage = Regex.Match(css, @"\.hero-showcase-stage\s*\{([^}]+)\}").Groups[1].Value;
        var card = Regex.Match(css, @"\.hero-showcase-card\s*\{([^}]+)\}").Groups[1].Value;
        var controls = Regex.Match(css, @"\.hero-showcase-controls\s*\{([^}]+)\}").Groups[1].Value;

        Assert.Contains("display: grid", stage);
        Assert.Contains("overflow: clip", stage);
        Assert.DoesNotContain("height:", stage);
        Assert.Contains("grid-area: 1 / 1", card);
        Assert.DoesNotContain("position: absolute", card);
        Assert.Contains("max-width: 17rem", card);
        Assert.Contains("@media (min-width: 1200px)", css);
        Assert.DoesNotContain("575.98px", css);
        Assert.Contains("opacity: 0", controls);
        Assert.DoesNotContain("visibility: hidden", controls);
        Assert.Contains(".hero-showcase:focus-within .hero-showcase-controls", css);
        Assert.Contains(".hero-showcase:hover .hero-showcase-controls", css);
        Assert.Contains("border: 0", css);
        Assert.Contains("background: none", css);
        Assert.Contains("color: var(--rr-muted)", css);
        Assert.DoesNotContain("outline: none", css);
    }

}
