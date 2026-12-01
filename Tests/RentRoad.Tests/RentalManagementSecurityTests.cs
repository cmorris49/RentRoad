using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises real routing, principal binding, CSRF and overposting without production configuration or rental views.</summary>
public sealed class RentalManagementSecurityTests : IAsyncLifetime
{
    private readonly RentalManagementStub stub = new();
    private PublicPagesHost host = null!;
    private HttpClient client = null!;

    /// <summary>Starts a private fixture and a test-only view inspector for future management pages.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddSingleton<IRentalRequestService>(stub); services.AddSingleton<IRentalManagementReadService>(stub);
            services.Configure<MvcOptions>(options => options.Filters.Add(new InspectHistory()));
        } };
        await host.InitializeAsync();
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
    }

    /// <summary>Disposes all loopback-only fixture resources.</summary>
    public async Task DisposeAsync() { client.Dispose(); await host.DisposeAsync(); }

    /// <summary>Uses a real authenticated layout token and its cookie.</summary>
    private async Task<string> TokenAsync()
    {
        client.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        var html = await client.GetStringAsync("/");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token); return WebUtility.HtmlDecode(token);
    }

    /// <summary>Every management route requires authentication before reads or writes.</summary>
    [Theory]
    [InlineData("GET", "mine")] [InlineData("GET", "incoming")]
    [InlineData("POST", "17/approve")] [InlineData("POST", "17/decline")] [InlineData("POST", "17/cancel")]
    [InlineData("POST", "17/activate")] [InlineData("POST", "17/complete")]
    public async Task Routes_ChallengeAnonymous(string method, string path)
    {
        using var message = new HttpRequestMessage(new HttpMethod(method), "/rentals/" + path);
        using var response = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Contains("/Identity/Account/Login", response.Headers.Location!.ToString());
        Assert.Null(stub.Operation);
    }

    /// <summary>All transition endpoints require genuine matching anti-forgery tokens.</summary>
    [Theory]
    [InlineData("approve", false)] [InlineData("approve", true)] [InlineData("decline", false)] [InlineData("decline", true)]
    [InlineData("cancel", false)] [InlineData("cancel", true)] [InlineData("activate", false)] [InlineData("activate", true)]
    [InlineData("complete", false)] [InlineData("complete", true)]
    public async Task Transitions_RejectMissingOrTamperedToken(string action, bool tampered)
    {
        await TokenAsync();
        using var response = await client.PostAsync("/rentals/17/" + action, new FormUrlEncodedContent(new Dictionary<string, string>
            { ["__RequestVerificationToken"] = tampered ? "tampered-token" : string.Empty }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Null(stub.Operation);
    }

    /// <summary>Only route ID and the current principal reach the service despite malicious form fields and redirect targets.</summary>
    [Theory]
    [InlineData("approve")] [InlineData("decline")] [InlineData("cancel")] [InlineData("activate")] [InlineData("complete")]
    public async Task Transitions_PreventOverpostingAndOpenRedirects(string action)
    {
        var token = await TokenAsync();
        using var response = await client.PostAsync("/rentals/17/" + action + "?id=999&OwnerId=spoofed", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["id"] = "888", ["OwnerId"] = "victim", ["RenterId"] = "victim", ["Status"] = "Completed",
            ["DailyPriceAtRequestCents"] = "1", ["TotalPriceCents"] = "1", ["CompletedAtUtc"] = "2000-01-01", ["returnUrl"] = "https://attacker.invalid"
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Equal("/rentals/transactions?tab=" + (action == "cancel" ? "renting" : "incoming") + "&pageNumber=1&pageSize=20#rental-17", response.Headers.Location!.ToString());
        Assert.Equal(action, stub.Operation); Assert.Equal(17, stub.Id); Assert.Equal("test-owner", stub.Principal!.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
    }

    /// <summary>GET on a transition route cannot mutate state.</summary>
    [Theory]
    [InlineData("approve")] [InlineData("decline")] [InlineData("cancel")] [InlineData("activate")] [InlineData("complete")]
    public async Task Transitions_ArePostOnly(string action)
    {
        await TokenAsync();
        using var response = await client.GetAsync("/rentals/17/" + action);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode); Assert.Null(stub.Operation);
    }

    /// <summary>Read endpoints ignore arbitrary participant IDs and preserve validated pagination through their service contract.</summary>
    [Theory]
    [InlineData("mine")] [InlineData("incoming")]
    public async Task Reads_UseOnlyCurrentIdentity(string action)
    {
        await TokenAsync();
        using var response = await client.GetAsync("/rentals/" + action + "?pageNumber=2&pageSize=3&OwnerId=victim&RenterId=victim&userId=victim");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Transactions", json.RootElement.GetProperty("view").GetString());
        Assert.Equal(new RentalHistoryParameters(2, 3), stub.Parameters); Assert.Equal("test-owner", stub.Principal!.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
        Assert.Equal(action, stub.Operation);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
    }

    /// <summary>Malformed query pagination yields a localized 400 before the read service.</summary>
    [Fact]
    public async Task Reads_RejectMalformedPagination()
    {
        await TokenAsync();
        using var response = await client.GetAsync("/rentals/mine?pageNumber=not-a-number");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Null(stub.Operation);
        Assert.Contains(SharedResource.Get("RentalManagement.InvalidPagination"), await response.Content.ReadAsStringAsync());
    }

    /// <summary>Unauthorized and nonexistent requests receive the same opaque not-found response.</summary>
    [Fact]
    public async Task Transitions_KeepMissingResultsOpaque()
    {
        var token = await TokenAsync(); stub.Result = new(RentalRequestServiceStatus.NotFound, null, false,
            new[] { new RentalRequestError(string.Empty, "RentalRequest.RequestUnavailable") });
        using var response = await client.PostAsync("/rentals/17/approve", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); Assert.DoesNotContain("secret-id", await response.Content.ReadAsStringAsync());
    }

    /// <summary>Inspects actual ViewResults only in this isolated host rather than adding product placeholder UI.</summary>
    private sealed class InspectHistory : IAsyncResultFilter
    {
        /// <summary>Returns a narrow test snapshot of the future view contract.</summary>
        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            if (context.Result is ViewResult view && view.Model is RentalManagementViewModel model)
                context.Result = new JsonResult(new { view = view.ViewName, model });
            await next();
        }
    }
}
