using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Recommendations;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Tests actual MVC interaction recording and recommendations with isolated relational data and synthetic users.
/// </summary>
public sealed class RecommendationIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryListingImageStorage storage = new();
    private PublicPagesHost host = null!;
    private HttpClient owner = null!;

    /// <summary>Creates a private host with enabled tracking and no retention timer races.</summary>
    public async Task InitializeAsync()
    {
        host = RecommendationWorkflowFixture.Host(storage);
        await host.InitializeAsync();
        await RecommendationWorkflowFixture.SeedAsync(host, storage);
        owner = new HttpClient(new HttpClientHandler {AllowAutoRedirect = false}) {BaseAddress = host.Client.BaseAddress};
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
    }

    /// <summary>Releases only this fixture's local database and HTTP host.</summary>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
        storage.Dispose();
    }

    /// <summary>Uses actual eligible detail navigation, suppressing own, private and repeated category views.</summary>
    [Fact]
    public async Task Views_AreScopedDeduplicatedAndCategoryOnly()
    {
        await owner.GetStringAsync("/listings/12");
        await owner.GetStringAsync("/listings/12");
        await owner.GetStringAsync("/listings/13");
        await owner.GetStringAsync("/listings/1");
        using var hidden = await owner.GetAsync("/listings/5");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        await host.Client.GetStringAsync("/listings/12");
        using var scope = host.Application.Services.CreateScope();
        var row = Assert.Single(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserActivities.ToArrayAsync());
        Assert.Equal("test-owner", row.UserId);
        Assert.Equal(ListingCategory.Cameras, row.Category);
        Assert.Equal(UserActivityType.View, row.ActivityType);
        Assert.Null(row.ListingId);
    }

    /// <summary>Searches record validated category intent and preserve exact normal result/filter behavior.</summary>
    [Fact]
    public async Task Searches_RecordMeaningfulSignalsOnly()
    {
        await owner.GetStringAsync("/listings?Category=Tools");
        await owner.GetStringAsync("/listings?Category=Tools&PageNumber=2");
        await owner.GetStringAsync("/listings?SearchText=cameras");
        await owner.GetStringAsync("/listings?SearchText=some+arbitrary+private+phrase");
        using var invalid = await owner.GetAsync("/listings?Category=1234");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var scope = host.Application.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserActivities.ToArrayAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal(UserActivityType.Search, row.ActivityType));
        Assert.Contains(rows, row => row.Category == ListingCategory.Tools);
        Assert.Contains(rows, row => row.Category == ListingCategory.Cameras);
    }

    /// <summary>Identifiable speculative, automated and cross-site requests cannot bias personalized results.</summary>
    [Theory]
    [InlineData("Purpose", "prefetch")]
    [InlineData("Sec-Purpose", "prefetch;prerender")]
    [InlineData("X-Moz", "prefetch")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Mode", "cors")]
    [InlineData("Sec-Fetch-Dest", "image")]
    [InlineData("User-Agent", "SyntheticCrawler")]
    public async Task AutomatedRequests_AreIgnored(string header, string value)
    {
        owner.DefaultRequestHeaders.TryAddWithoutValidation(header, value);
        await owner.GetStringAsync("/listings/12");
        await owner.GetStringAsync("/listings?Category=Tools");
        using var scope = host.Application.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserActivities.ToArrayAsync());
    }

    /// <summary>Real category activity changes recommended card order while ownership and visibility remain authoritative.</summary>
    [Fact]
    public async Task Recommendations_AdaptToActualActivity_AndNeverExposeOwnOrPrivateListings()
    {
        using var scope = host.Application.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ListingRecommendationService>();
        var user = OwnerMvcTestContext.Principal("test-owner");
        var before = await service.GetAsync(user);
        Assert.Equal(ListingCategory.Tools, before[0].Category);
        await owner.GetStringAsync("/listings/12");
        var viewed = await service.GetAsync(user);
        Assert.Equal(ListingCategory.Cameras, viewed[0].Category);
        var personalized = await owner.GetStringAsync("/");
        var track = Regex.Match(personalized, "<ul id=\"popular-listings-track\".*?</ul>", RegexOptions.Singleline).Value;
        var rendered = Regex.Matches(track, "href=\"/listings/(\\d+)\"")
            .Select(match => int.Parse(match.Groups[1].Value)).Distinct().ToArray();
        Assert.Equal(viewed.Select(item => item.ListingId), rendered);
        await owner.GetStringAsync("/listings?Category=Tools");
        var searched = await service.GetAsync(user);
        Assert.Equal(ListingCategory.Tools, searched[0].Category);
        Assert.Equal(searched.Select(item => item.ListingId), (await service.GetAsync(user)).Select(item => item.ListingId));
        Assert.All(searched, item => Assert.True(item.ListingId >= 8));
        Assert.Equal(searched.Count, searched.Select(item => item.ListingId).Distinct().Count());
        Assert.InRange(searched.Count(item => item.Category == ListingCategory.Tools), 1, 3);
        var anonymous = await service.GetAsync(null);
        Assert.Equal(ListingCategory.Tools, anonymous[0].Category);
        Assert.DoesNotContain(anonymous, item => item.ListingId is 5 or 6 or 7);
        var home = await owner.GetAsync("/");
        Assert.Contains("no-store", home.Headers.CacheControl!.ToString());
        Assert.Contains("Recommended Listings", await home.Content.ReadAsStringAsync());
    }

    /// <summary>Private history cannot be read or reset through a supplied identity, and CSRF remains required.</summary>
    [Fact]
    public async Task Reset_IsProtectedAndOnlyClearsCurrentAccount()
    {
        await owner.GetStringAsync("/listings/12");
        using var scope = host.Application.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.UserActivities.Add(new() {UserId = "test-renter", Category = ListingCategory.Tools,
            ActivityType = UserActivityType.Search, CreatedAtUtc = DateTime.UtcNow});
        await db.SaveChangesAsync();
        using var csrf = await owner.PostAsync("/settings/recommendations/reset", new FormUrlEncodedContent(new Dictionary<string,string>()));
        Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using var anonymous = await new HttpClient(new HttpClientHandler {AllowAutoRedirect = false}) {BaseAddress = host.Client.BaseAddress}
            .PostAsync("/settings/recommendations/reset", new FormUrlEncodedContent(new Dictionary<string,string>()));
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        using var reset = await AccountWorkflowTestBase.PostAsync(owner, "/settings", new() {["userId"] = "test-renter"});
        Assert.Equal(HttpStatusCode.MethodNotAllowed, reset.StatusCode);
        var html = await owner.GetStringAsync("/settings");
        var token = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        using var success = await owner.PostAsync("/settings/recommendations/reset", new FormUrlEncodedContent(new Dictionary<string,string>
            {["__RequestVerificationToken"] = token, ["userId"] = "test-renter"}));
        Assert.Equal(HttpStatusCode.Redirect, success.StatusCode);
        Assert.Equal("test-renter", (await db.UserActivities.AsNoTracking().SingleAsync()).UserId);
    }

    /// <summary>Disabled rollout, stale identities and forged browser identity fields cannot write history.</summary>
    [Fact]
    public async Task Tracking_RequiresEnabledFeatureAndAuthenticatedExistingUser()
    {
        using var scope = host.Application.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<RecommendationHistory>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<RecommendationOptions>>().Value;
        options.Enabled = false;
        await owner.GetStringAsync("/listings?Category=Tools");
        Assert.Empty(await db.UserActivities.ToArrayAsync());
        options.Enabled = true;
        await history.RecordSearchAsync(OwnerMvcTestContext.Principal("missing"), ListingCategory.Tools, default);
        Assert.Empty(await db.UserActivities.ToArrayAsync());
        await owner.GetStringAsync("/listings?Category=Tools&userId=test-renter");
        Assert.Equal("test-owner", (await db.UserActivities.SingleAsync()).UserId);
        using var browser = new HttpClient(new HttpClientHandler {AllowAutoRedirect = false}) {BaseAddress = host.Client.BaseAddress};
        using var signIn = await browser.GetAsync("/__task14/sign-in/owner");
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/listings?Category=Cameras")).StatusCode);
        Assert.Equal(2, await db.UserActivities.CountAsync(item => item.UserId == "test-owner"));
    }

    /// <summary>Parallel navigations cannot create independent daily refresh signals.</summary>
    [Fact]
    public async Task ConcurrentViews_AreDeduplicated()
    {
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => owner.GetStringAsync("/listings/12")));
        using var scope = host.Application.Services.CreateScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserActivities.ToArrayAsync());
    }

    /// <summary>Missing activity storage degrades to public fallback without breaking normal public pages.</summary>
    [Fact]
    public async Task MissingHistoryStorage_DoesNotBreakBrowseOrFallback()
    {
        using var scope = host.Application.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.True(db.Database.IsSqlite());
        await db.Database.ExecuteSqlRawAsync("DROP TABLE UserActivities");
        var cards = await scope.ServiceProvider.GetRequiredService<ListingRecommendationService>()
            .GetAsync(OwnerMvcTestContext.Principal("test-owner"));
        Assert.NotEmpty(cards);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/listings/12")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/listings?Category=Tools")).StatusCode);
    }

    /// <summary>Repeated explicit resets receive a localized account-scoped 429 response.</summary>
    [Fact]
    public async Task Reset_IsRateLimitedPerAccount()
    {
        var html = await owner.GetStringAsync("/settings");
        var token = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            using var result = await owner.PostAsync("/settings/recommendations/reset", new FormUrlEncodedContent(
                new Dictionary<string, string> {["__RequestVerificationToken"] = token}));
            Assert.Equal(attempt < 5 ? HttpStatusCode.Redirect : HttpStatusCode.TooManyRequests, result.StatusCode);
        }
    }

    /// <summary>Retention, per-user caps, invalid input and deletion use real relational operations.</summary>
    [Fact]
    public async Task RetentionCapsAndAccountDeletion_PreserveOtherUsers()
    {
        using var scope = host.Application.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var history = scope.ServiceProvider.GetRequiredService<RecommendationHistory>();
        var now = DateTime.UtcNow;
        db.UserActivities.AddRange(Enumerable.Range(0, 150).Select(index => new UserActivity
            {UserId = "test-owner", Category = ListingCategory.Tools, ActivityType = UserActivityType.View, CreatedAtUtc = now.AddHours(-index)}));
        db.UserActivities.Add(new() {UserId = "test-renter", Category = ListingCategory.Tools, ActivityType = UserActivityType.Search,
            CreatedAtUtc = now.AddDays(-90)});
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await history.RecordSearchAsync(OwnerMvcTestContext.Principal("test-owner"), ListingCategory.Cameras, default);
        Assert.Equal(120, await db.UserActivities.CountAsync(item => item.UserId == "test-owner"));
        await history.CleanupAsync(default);
        Assert.Empty(await db.UserActivities.Where(item => item.UserId == "test-renter").ToArrayAsync());
        await history.RecordSearchAsync(OwnerMvcTestContext.Principal("test-owner"), (ListingCategory)99, default);
        Assert.Equal(120, await db.UserActivities.CountAsync(item => item.UserId == "test-owner"));
        var isolated = new ApplicationUser {Id = "deletable", DisplayName = "Synthetic account"};
        db.Users.Add(isolated);
        db.UserActivities.Add(new() {UserId = isolated.Id, Category = ListingCategory.Other, CreatedAtUtc = now});
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Users.Where(item => item.Id == isolated.Id).ExecuteDeleteAsync();
        Assert.Empty(await db.UserActivities.Where(item => item.UserId == isolated.Id).ToArrayAsync());
        Assert.Equal(120, await db.UserActivities.CountAsync(item => item.UserId == "test-owner"));
    }
}
