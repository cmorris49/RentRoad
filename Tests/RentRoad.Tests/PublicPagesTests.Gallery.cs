using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies compiled public-page gallery contracts with the existing private host.
/// </summary>
public sealed partial class PublicPagesTests
{
    /// <summary>
    /// Removes only the public photo badge while retaining secure images and owner-management indicators.
    /// </summary>
    /// <returns>A task representing public and owner gallery checks.</returns>
    [Fact]
    public async Task Gallery_HidesPublicBadgeAndKeepsOwnerIndicators()
    {
        var html = await host.Client.GetStringAsync("/listings/1");
        Assert.DoesNotContain("rr-gallery-primary", html);
        Assert.Contains("data-gallery-primary=\"true\"", html);
        Assert.Contains("/listings/1/images/", html);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/my/listings/1/edit");
        request.Headers.Add("X-Test-Owner", "true");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-primary-badge", await response.Content.ReadAsStringAsync());
    }

}
