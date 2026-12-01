using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies branded document 404 responses preserve other HTTP and content-negotiation contracts.
/// </summary>
[Collection("Application shell workflows")]
public sealed class StatusPageTests : ApplicationShellTestBase
{
    /// <summary>
    /// Preserves 404 status for missing routes and resources without revealing private details.
    /// </summary>
    /// <param name="path">The missing application route or resource.</param>
    /// <returns>A task representing the missing-page checks.</returns>
    [Theory]
    [InlineData("/does-not-exist")]
    [InlineData("/listings/999999")]
    [InlineData("/listings/5")]
    [InlineData("/Home/PageNotFound")]
    public async Task MissingHtml_RendersBranded404(string path)
    {
        using var response = await host.Client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Page Not Found", html);
        Assert.Contains("Go Home", html);
        Assert.Contains("404", html);
        Assert.DoesNotContain("Private draft", html);
    }

    /// <summary>
    /// Keeps machine-readable, excluded HTML, and image requests outside document status handling.
    /// </summary>
    /// <param name="accept">The caller's response content preference.</param>
    /// <returns>A task representing content-negotiation verification.</returns>
    [Theory]
    [InlineData("application/json")]
    [InlineData("application/problem+json")]
    [InlineData("image/png")]
    [InlineData("text/html;q=0")]
    public async Task NonDocument404_RemainsUnreplaced(string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/missing-machine-route");
        request.Headers.Accept.ParseAdd(accept);
        using var response = await owner.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Supports document HEAD requests and leaves thrown server failures outside 404 rendering.
    /// </summary>
    /// <returns>A task representing HEAD and exception-status verification.</returns>
    [Fact]
    public async Task HeadAndExceptions_PreserveTheirHttpContracts()
    {
        using var head = new HttpRequestMessage(HttpMethod.Head, "/missing-head-route");
        head.Headers.Accept.ParseAdd("text/html");
        using var response = await owner.SendAsync(head);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        using var failure = await owner.GetAsync("/__throw");
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.DoesNotContain("Page Not Found", await failure.Content.ReadAsStringAsync());
        Assert.DoesNotContain("Isolated failure", await failure.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Leaves unrelated status codes, JSON responses, and non-document requests unchanged.
    /// </summary>
    /// <returns>A task representing content negotiation and status checks.</returns>
    [Fact]
    public async Task StatusHandling_PreservesOtherFailuresAndJson()
    {
        foreach (var code in new[] { 401, 403, 500 })
        {
            using var response = await owner.GetAsync("/__status/" + code);
            Assert.Equal(code, (int)response.StatusCode);
            Assert.DoesNotContain("Page Not Found", await response.Content.ReadAsStringAsync());
        }
        using var json = await owner.GetAsync("/__json-missing");
        Assert.Equal(HttpStatusCode.NotFound, json.StatusCode);
        Assert.Contains("application/json", json.Content.Headers.ContentType!.ToString());
        Assert.Contains("missing", await json.Content.ReadAsStringAsync());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/missing-json-route");
        request.Headers.Accept.ParseAdd("application/json");
        using var empty = await owner.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, empty.StatusCode);
        Assert.Equal(string.Empty, await empty.Content.ReadAsStringAsync());
    }

}
