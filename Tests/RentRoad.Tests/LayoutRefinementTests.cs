using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Services.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises refined compiled Razor and inclusive dates using private SQLite and synthetic authentication only.</summary>
public sealed class LayoutRefinementTests : IAsyncLifetime
{
    private readonly PublicPagesHost host = new();
    private HttpClient owner = null!;
    private string csrf = null!;
    private int listingId;

    /// <summary>Creates isolated HTTP, Identity and draft fixtures without loading production startup or secrets.</summary>
    public async Task InitializeAsync()
    {
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        var html = await owner.GetStringAsync("/my/listings/create");
        csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        using var scope = host.Application.Services.CreateScope();
        var listing = await scope.ServiceProvider.GetRequiredService<IListingService>()
            .CreateDraftAsync(OwnerMvcTestContext.Principal("test-owner"), new ListingUpdate { Title = "Inclusive dates" });
        listingId = listing.Value!.ListingId;
    }

    /// <summary>Disposes only private test infrastructure.</summary>
    public async Task DisposeAsync() { owner.Dispose(); await host.DisposeAsync(); }

    /// <summary>Persists inclusive calendar dates exactly once and round-trips unchanged edit forms across boundaries.</summary>
    [Theory]
    [InlineData("2026-11-10", "2026-11-14", "2026-11-15")]
    [InlineData("2026-11-10", "2026-11-10", "2026-11-11")]
    [InlineData("2026-11-30", "2026-11-30", "2026-12-01")]
    [InlineData("2026-12-31", "2026-12-31", "2027-01-01")]
    [InlineData("2028-02-29", "2028-02-29", "2028-03-01")]
    [InlineData("9999-12-30", "9999-12-30", "9999-12-31")]
    public async Task InclusiveDates_RoundTripWithoutExtendingSavedRange(string first, string last, string exclusive)
    {
        foreach (var group in new[] { "windows", "blocks" })
        {
            using var created = await PostAsync(group, new() { ["StartDate"] = first, ["LastDay"] = last, ["EndDate"] = "2099-01-01" });
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            using var scope = host.Application.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var storedEnd = group == "windows"
                ? await database.AvailabilityWindows.Where(row => row.ListingId == listingId).Select(row => row.EndDate).SingleAsync()
                : await database.AvailabilityBlocks.Where(row => row.ListingId == listingId).Select(row => row.EndDate).SingleAsync();
            Assert.Equal(DateOnly.Parse(exclusive), storedEnd);
            var editor = JsonNode.Parse(await owner.GetStringAsync($"/my/listings/editor/session?listingId={listingId}"))!;
            var editorDates = editor["state"]![group]!.AsArray();
            Assert.Equal(last, Assert.Single(editorDates)!["lastDay"]!.GetValue<string>());

            var recordId = group == "windows"
                ? await database.AvailabilityWindows.Where(row => row.ListingId == listingId).Select(row => row.AvailabilityWindowId).SingleAsync()
                : await database.AvailabilityBlocks.Where(row => row.ListingId == listingId).Select(row => row.AvailabilityBlockId).SingleAsync();
            var html = await owner.GetStringAsync($"/my/listings/{listingId}/availability");
            var route = $"/my/listings/{listingId}/availability/{group}/{recordId}/edit";
            if (group == "blocks")
            {
                Assert.DoesNotContain($"action=\"{route}\"", html);
                Assert.Contains($"/blocks/{recordId}/remove\"", html);
                continue;
            }
            var form = Regex.Matches(html, "<form[^>]*action=\"([^\"]+)\"[^>]*>(.*?)</form>", RegexOptions.Singleline)
                .Single(match => match.Groups[1].Value == route).Groups[2].Value;
            var displayedLast = Regex.Match(form, "name=\"LastDay\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.Equal(last, displayedLast);
            using var unchanged = await PostAsync($"{group}/{recordId}/edit", new() { ["StartDate"] = first, ["LastDay"] = displayedLast });
            Assert.Equal(HttpStatusCode.Redirect, unchanged.StatusCode);
            var reread = group == "windows"
                ? await database.AvailabilityWindows.AsNoTracking().Where(row => row.ListingId == listingId).Select(row => row.EndDate).SingleAsync()
                : await database.AvailabilityBlocks.AsNoTracking().Where(row => row.ListingId == listingId).Select(row => row.EndDate).SingleAsync();
            Assert.Equal(storedEnd, reread);
        }
    }

    /// <summary>Keeps rejected inclusive inputs and private reasons visible without inserting any dates.</summary>
    [Theory]
    [InlineData("2026-11-09")]
    [InlineData("not-a-date")]
    [InlineData("")]
    [InlineData("9999-12-31")]
    public async Task InvalidLastDay_PreservesAttemptAndSkipsMutation(string last)
    {
        using var response = await PostAsync("windows", new() { ["StartDate"] = "2026-11-10", ["LastDay"] = last });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains($"value=\"{last}\"", html);
        Assert.Contains("field-validation-error", html);
        Assert.DoesNotContain("end date (not included)", html, StringComparison.OrdinalIgnoreCase);
        using var scope = host.Application.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().AvailabilityBlocks.Where(row => row.ListingId == listingId).ToArrayAsync());
    }

    /// <summary>Reads DisplayName from Identity and safely falls back without exposing email-based usernames.</summary>
    [Theory]
    [InlineData("Cameron <Owner>", "cam-owner", "Cameron &lt;Owner&gt;")]
    [InlineData("", "cam-owner", "cam-owner")]
    [InlineData(" ", "private@example.test", "Account")]
    public async Task Navigation_UsesSafeCurrentIdentityLabel(string display, string username, string expected)
    {
        using (var scope = host.Application.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = await database.Users.SingleAsync(user => user.Id == "test-owner");
            user.DisplayName = display;
            user.UserName = username;
            await database.SaveChangesAsync();
        }
        var html = await owner.GetStringAsync("/");
        Assert.Contains($"class=\"account-display-name\">{expected}</span>", html);
        Assert.DoesNotContain("private@example.test", html);
        Assert.DoesNotContain("private-email@example.test", html);
        Assert.Contains("href=\"/settings\"", html);
        Assert.DoesNotContain("/settings?section=account", html);
        Assert.Contains("/Identity/Account/Logout", html);
        Assert.DoesNotContain("<Owner>", html);
    }

    /// <summary>Requires authentication for Settings while preserving its safe coming-soon response.</summary>
    [Fact]
    public async Task Settings_RequiresAuthenticationAndRendersAppearance()
    {
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        using var denied = await anonymous.GetAsync("/settings");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Identity/Account/Login", denied.Headers.Location!.ToString());
        var html = await owner.GetStringAsync("/settings");
        Assert.DoesNotContain("data-theme-choice", html);
        Assert.Contains("/settings?section=theme", html);
        Assert.Contains("settings-navigation", html);
        Assert.Contains("<h1 id=\"settings-heading\">Settings</h1>", html);
        Assert.DoesNotContain("name=\"Password", html);
    }

    /// <summary>Keeps accessible ordering alternatives, narrow date inputs and review actions in the refined editor.</summary>
    [Fact]
    public async Task Editor_RetainsProtectedWorkflowWithoutRepeatedReorderButtons()
    {
        var html = await owner.GetStringAsync($"/my/listings/{listingId}/edit");
        Assert.DoesNotContain("data-order-handle", html);
        Assert.DoesNotContain(">⠿ Reorder<", html);
        Assert.Contains("Drag photos to reorder them.", html);
        Assert.Contains("data-order-surface", html);
        Assert.Contains("data-photo-action=\"up\"", html);
        Assert.Contains("data-photo-action=\"down\"", html);
        Assert.Contains("name=\"LastDay\"", html);
        Assert.DoesNotContain("name=\"EndDate\"", html);
        Assert.Contains("editor-action-row", html);
        Assert.Contains("Confirm &amp; publish", html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
        Assert.Contains("data-editor-review", html);
    }

    /// <summary>Submits the presentation contract with a real issued anti-forgery token to existing protected endpoints.</summary>
    private Task<HttpResponseMessage> PostAsync(string suffix, Dictionary<string, string> values)
    {
        values["__RequestVerificationToken"] = csrf;
        return owner.PostAsync($"/my/listings/{listingId}/availability/{suffix}", new FormUrlEncodedContent(values));
    }
}
