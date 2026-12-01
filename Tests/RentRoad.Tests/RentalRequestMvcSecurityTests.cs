using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Executes real HTTP routing, authorization, binding and anti-forgery using ephemeral keys and fake business services.</summary>
public sealed class RentalRequestMvcSecurityTests : IAsyncLifetime
{
    private readonly RentalCreationStub rentals = new();
    private readonly PublicListingServiceStub listings = new() { DetailsResult = ListingServiceResult<ListingDetails>.Success(RentalRequestMvcTests.PublicListing()) };
    private PublicPagesHost host = null!;
    private HttpClient client = null!;

    /// <summary>Starts only the established private loopback fixture, substituting a test-only view-result inspector.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddSingleton<IListingService>(listings); services.AddSingleton<IRentalRequestService>(rentals);
            services.Configure<MvcOptions>(options => options.Filters.Add(new InspectRentalForm()));
        } };
        await host.InitializeAsync();
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
    }

    /// <summary>Releases the private HTTP client, host and in-memory database.</summary>
    public async Task DisposeAsync() { client.Dispose(); await host.DisposeAsync(); }

    /// <summary>Obtains a genuine token from the existing authenticated layout, not a temporary rental Razor page.</summary>
    private async Task<string> TokenAsync()
    {
        client.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        var html = await client.GetStringAsync("/");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return WebUtility.HtmlDecode(token);
    }

    /// <summary>Creates valid inclusive form values independently of the application's database clock.</summary>
    private static Dictionary<string, string> Form(string? token = null) => new()
    {
        ["FirstDay"] = "2026-12-10", ["LastDay"] = "2026-12-12", ["PickupTime"] = "09:30", ["ReturnTime"] = "17:45",
        ["__RequestVerificationToken"] = token ?? string.Empty
    };

    /// <summary>Both routes challenge anonymous access while public Listing Details remains anonymously accessible.</summary>
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task RequestRoutes_RequireAuthentication(string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/listings/17/request");
        if (method == "POST") request.Content = new FormUrlEncodedContent(Form());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Identity/Account/Login", response.Headers.Location!.ToString());
        Assert.Equal(0, rentals.Calls);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/listings/17")).StatusCode);
    }

    /// <summary>Authenticated POST requires a token matching its user and anti-forgery cookie.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("tampered")]
    [InlineData("different-user")]
    public async Task Post_RejectsInvalidAntiForgery(string scenario)
    {
        var token = await TokenAsync();
        if (scenario == "different-user")
        {
            using var scope = host.Application.Services.CreateScope();
            var antiforgery = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
            var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>>().Value;
            var anonymousContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var anonymousTokens = antiforgery.GetAndStoreTokens(anonymousContext);
            using var differentUser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = host.Client.BaseAddress };
            differentUser.DefaultRequestHeaders.Add("X-Test-Owner", "true");
            differentUser.DefaultRequestHeaders.Add("Cookie", options.Cookie.Name + "=" + anonymousTokens.CookieToken);
            using var denied = await differentUser.PostAsync("/listings/17/request", new FormUrlEncodedContent(Form(anonymousTokens.RequestToken)));
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.Equal(0, rentals.Calls);
            return;
        }
        if (scenario == "missing") token = string.Empty;
        if (scenario == "tampered") token = "tampered-token";
        using var response = await client.PostAsync("/listings/17/request", new FormUrlEncodedContent(Form(token)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, rentals.Calls);
    }

    /// <summary>Binding accepts only dates/times, using the route and authenticated principal instead of posted identity or price fields.</summary>
    [Fact]
    public async Task Post_PreventsOverpostingAndUsesPrg()
    {
        var token = await TokenAsync();
        var values = Form(token);
        foreach (var key in new[] { "ListingId", "RenterId", "OwnerId", "DailyPriceCents", "DailyPriceAtRequestCents", "TotalPriceCents", "Status",
            "CompletedAtUtc", "DecisionAtUtc", "RentalDays", "EstimatedTotal.Cents", "Listing.Title", "Listing.DailyPrice.Cents" }) values[key] = "999";
        using var response = await client.PostAsync("/listings/17/request", new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/listings/17", response.Headers.Location!.ToString());
        Assert.Equal(17, rentals.Input!.ListingId);
        Assert.Equal(new DateOnly(2026, 12, 13), rentals.Input.EndDate);
        Assert.Equal("test-owner", rentals.Principal!.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
        Assert.Equal(1, rentals.Calls);
    }

    /// <summary>Malformed dates/times retain ModelState attempted values and do not reach the service.</summary>
    [Theory]
    [InlineData("FirstDay", "not-a-date")]
    [InlineData("LastDay", "2026-02-30")]
    [InlineData("PickupTime", "25:61")]
    [InlineData("LastDay", "2026-12-09")]
    [InlineData("LastDay", "9999-12-31")]
    public async Task Post_PreservesBindingAndValidationFailures(string field, string attempted)
    {
        var token = await TokenAsync(); var form = Form(token); form[field] = attempted;
        using var response = await client.PostAsync("/listings/17/request", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(attempted, json.RootElement.GetProperty("attempted").GetProperty(field).GetString());
        Assert.True(json.RootElement.GetProperty("errors").GetProperty(field).GetArrayLength() > 0);
        Assert.Equal(0, rentals.Calls);
    }

    /// <summary>GET renders a safe test snapshot while the production action still targets the future strongly typed Create view.</summary>
    [Fact]
    public async Task Get_UsesExpectedRouteAndTrustedDisplayPrice()
    {
        await TokenAsync();
        using var response = await client.GetAsync("/listings/17/request?DailyPriceCents=1&RenterId=spoofed");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal(1250, json.RootElement.GetProperty("price").GetInt64());
        Assert.Equal("Create", json.RootElement.GetProperty("view").GetString());
        Assert.DoesNotContain("private-container", body); Assert.DoesNotContain("secret-blob", body);
        Assert.Equal(0, rentals.Calls);
    }

    /// <summary>Consumes only test rental ViewResults to inspect real binding without adding product placeholders or Razor Views.</summary>
    private sealed class InspectRentalForm : IAsyncResultFilter
    {
        /// <summary>Exposes a narrow test snapshot exclusively inside this fixture's filter registration.</summary>
        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            if (context.Result is ViewResult view && view.Model is RentalRequestFormViewModel form)
            {
                context.Result = new JsonResult(new { view = view.ViewName, price = form.Listing.DailyPrice.Cents,
                    form.FirstDay, form.LastDay, form.RentalDays, total = form.EstimatedTotal?.Cents,
                    attempted = context.ModelState.ToDictionary(pair => pair.Key, pair => pair.Value!.AttemptedValue),
                    errors = context.ModelState.Where(pair => pair.Value!.Errors.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Value!.Errors.Select(error => error.ErrorMessage).ToArray())
                }) { StatusCode = view.StatusCode };
            }
            await next();
        }
    }
}
