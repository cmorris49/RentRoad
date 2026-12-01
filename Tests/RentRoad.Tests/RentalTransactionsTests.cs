using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using RentRoad.Services.Reviews;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises unified rental navigation, participant scoping and existing mutations with isolated real MVC fixtures.
/// </summary>
public sealed class RentalTransactionsTests : IAsyncLifetime
{
    private PublicPagesHost host = null!;
    private HttpClient owner = null!;
    private HttpClient renter = null!;

    /// <summary>
    /// Starts private SQLite and real application services without production configuration or external providers.
    /// </summary>
    /// <returns>Completion of fixture startup and synthetic rental insertion.</returns>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost
        {
            ConfigureServices = services =>
            {
                services.AddScoped<IRentalRequestService, RentalRequestService>();
                services.AddScoped<IRentalManagementReadService, RentalManagementReadService>();
                services.AddScoped<IReviewService, ReviewService>();
                services.AddReviewSummaries(new ConfigurationBuilder().Build());
                services.AddSingleton<TimeProvider>(new FixtureClock());
            }
        };
        await host.InitializeAsync();
        owner = Client("X-Test-Owner");
        renter = Client("X-Test-Renter");
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.Users.AddRange(new ApplicationUser { Id = "test-renter", DisplayName = "Test Renter" },
            new ApplicationUser { Id = "unrelated-owner", DisplayName = "Unrelated Owner" },
            new ApplicationUser { Id = "unrelated-renter", DisplayName = "Unrelated Renter" });
        database.Listings.AddRange(Listing(8, "test-renter", "Renter-owned listing"),
            Listing(9, "unrelated-owner", "Unrelated private activity"));
        foreach (var status in Enum.GetValues<RentalStatus>())
        {
            database.RentalRequests.Add(Rental(100 + (int)status, 1, "test-renter", status));
        }
        database.RentalRequests.AddRange(Rental(200, 8, "test-owner", RentalStatus.Pending),
            Rental(300, 9, "unrelated-renter", RentalStatus.Pending));
        await database.SaveChangesAsync();
    }

    /// <summary>
    /// Disposes only private host resources and synthetic account clients.
    /// </summary>
    /// <returns>Completion of fixture disposal.</returns>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        renter.Dispose();
        await host.DisposeAsync();
    }

    /// <summary>
    /// Selects one scoped tab, normalizes invalid values and renders one unified heading and two ordinary navigation links.
    /// </summary>
    /// <param name="query">The tab query to exercise.</param>
    /// <param name="incoming">Whether owner activity should be selected.</param>
    /// <returns>Completion of tab and participant-scoping assertions.</returns>
    [Theory]
    [InlineData("", false)]
    [InlineData("?tab=renting", false)]
    [InlineData("?tab=incoming", true)]
    [InlineData("?tab=INCOMING", true)]
    [InlineData("?tab=invalid", false)]
    [InlineData("?tab=", false)]
    [InlineData("?tab=https%3A%2F%2Fattacker.invalid", false)]
    public async Task TabsSelectOnlyAuthorizedActivityAsync(string query, bool incoming)
    {
        var html = await renter.GetStringAsync("/rentals/transactions" + query);
        Assert.Contains("<h1>Rental Transactions</h1>", html);
        Assert.Single(Regex.Matches(html, "<h1[ >]"));
        Assert.Contains(incoming ? "Items others are renting from you" : "Items you are renting from others", html);
        Assert.DoesNotContain(incoming ? "Items you are renting from others" : "Items others are renting from you", html);
        var tabs = Regex.Match(html, "<nav class=\"rental-history-navigation\".*?</nav>", RegexOptions.Singleline).Value;
        Assert.Equal(2, Regex.Matches(tabs, "<a ").Count);
        Assert.Single(Regex.Matches(tabs, "aria-current=\"page\""));
        Assert.Contains("/rentals/transactions?tab=renting", tabs);
        Assert.Contains("/rentals/transactions?tab=incoming", tabs);
        Assert.Equal(incoming ? new[] { 200 } : new[] { 105, 104, 103, 102, 101, 100 }, CardIds(html));
        Assert.DoesNotContain("Unrelated private activity", html);
    }

    /// <summary>
    /// Places the unified destination in authenticated primary navigation and removes redundant account-menu links.
    /// </summary>
    /// <returns>Completion of navbar order, active state and account-menu assertions.</returns>
    [Fact]
    public async Task NavbarUsesOnePrimaryAuthenticatedDestinationAsync()
    {
        var html = await owner.GetStringAsync("/rentals/transactions?tab=incoming");
        var primary = Regex.Match(html, "<ul[^>]*class=\"navbar-nav primary-navigation\".*?</ul>", RegexOptions.Singleline).Value;
        var labels = Regex.Matches(primary, "<a[^>]*>(.*?)</a>", RegexOptions.Singleline)
            .Select(match => WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, "<[^>]+>", "")).Trim()).ToArray();
        Assert.Equal(new[] { "Home", "Browse Listings", "My Listings", "Create Listing", "Rental Transactions" }, labels);
        Assert.Contains("aria-current=\"page\"", Regex.Match(primary, "<a[^>]*>Rental Transactions</a>").Value);
        Assert.Contains("href=\"/rentals/transactions?tab=renting\"", primary);
        var account = Regex.Match(html, "<ul[^>]*class=\"navbar-nav account-navigation\".*?</ul>\\s*</li>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("href=\"/rentals/transactions", account);
        Assert.DoesNotContain("href=\"/rentals/mine", account);
        Assert.DoesNotContain("href=\"/rentals/incoming", account);
        Assert.Contains("/messages", html);
        Assert.Contains("/settings", html);
        Assert.Contains("/Identity/Account/Logout", html);
        var anonymous = await host.Client.GetStringAsync("/");
        Assert.DoesNotContain("Rental Transactions", anonymous);
    }

    /// <summary>
    /// Preserves existing URLs and query-only exact-card focus using the existing authorized read service.
    /// </summary>
    /// <param name="path">The legacy route.</param>
    /// <param name="incoming">Whether the owner tab is expected.</param>
    /// <returns>Completion of compatibility and focus assertions.</returns>
    [Theory]
    [InlineData("mine", false)]
    [InlineData("incoming", true)]
    public async Task LegacyRoutesRenderTheUnifiedSelectedTabAsync(string path, bool incoming)
    {
        var client = incoming ? owner : renter;
        var html = await client.GetStringAsync($"/rentals/{path}?requestId=100&pageNumber=999&pageSize=1");
        Assert.Contains("<h1>Rental Transactions</h1>", html);
        Assert.Contains(incoming ? "Items others are renting from you" : "Items you are renting from others", html);
        Assert.Equal(new[] { 100 }, CardIds(html));
        Assert.Contains("data-rental-focus=\"true\"", html);
        Assert.Contains("rental-record-focused", html);
        Assert.Contains("rental-transactions.js", html);
        Assert.Contains("/rentals/transactions?tab=", html);
        Assert.DoesNotContain("href=\"/rentals/mine", html);
        Assert.DoesNotContain("href=\"/rentals/incoming", html);
    }

    /// <summary>
    /// Keeps the exact rental visible after canonical action redirects, with only one approval form and unchanged price terms.
    /// </summary>
    /// <param name="action">The existing lifecycle operation.</param>
    /// <param name="id">The eligible isolated rental.</param>
    /// <param name="incoming">Whether the owner performs the action.</param>
    /// <param name="expected">The persisted target status.</param>
    /// <returns>Completion of actual mutation, redirect and historical-price assertions.</returns>
    [Theory]
    [InlineData("approve", 100, true, RentalStatus.Approved)]
    [InlineData("decline", 100, true, RentalStatus.Declined)]
    [InlineData("cancel", 100, false, RentalStatus.Cancelled)]
    [InlineData("activate", 101, true, RentalStatus.Active)]
    [InlineData("complete", 103, true, RentalStatus.Completed)]
    public async Task ExistingActionsReturnToTheirFocusedTabAsync(string action, int id, bool incoming, RentalStatus expected)
    {
        var client = incoming ? owner : renter;
        var tab = incoming ? "incoming" : "renting";
        var html = await client.GetStringAsync($"/rentals/transactions?tab={tab}&requestId={id}");
        Assert.Single(Regex.Matches(html, $"<form[^>]*action=\"[^\"]*/{id}/{action}[^\"]*\""));
        using var result = await PostAsync(client, $"/rentals/{id}/{action}?pageNumber=1&pageSize=20&focus=true", html, []);
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        var destination = result.Headers.Location!.OriginalString;
        Assert.Equal($"/rentals/transactions?tab={tab}&pageNumber=1&pageSize=20&requestId={id}#rental-{id}", destination);
        var updated = await client.GetStringAsync(destination);
        Assert.Equal(new[] { id }, CardIds(updated));
        Assert.Contains("CA$25.00", updated);
        using var scope = host.Application.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RentalRequests.FindAsync(id);
        Assert.Equal(expected, stored!.Status);
        Assert.Equal(2500, stored.TotalPriceCents);
    }

    /// <summary>
    /// Retains renter review creation, update, delete, antiforgery and unified-page return context.
    /// </summary>
    /// <returns>Completion of the actual review CRUD flow.</returns>
    [Fact]
    public async Task ReviewCrudReturnsToTheUnifiedRenterTabAsync()
    {
        var html = await renter.GetStringAsync("/rentals/transactions?tab=renting&requestId=104");
        Assert.Contains("data-review-panel", html);
        Assert.Contains("returnUrl", html);
        var destination = "/rentals/transactions?tab=renting&requestId=104";
        using var create = await PostAsync(renter, "/reviews/create", html, new()
        {
            ["RentalRequestId"] = "104", ["ListingId"] = "1", ["Rating"] = "4",
            ["Comment"] = "Original isolated rental feedback.", ["returnUrl"] = destination
        });
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        Assert.Equal(destination, create.Headers.Location!.OriginalString);
        html = await renter.GetStringAsync(destination);
        Assert.Contains("Original isolated rental feedback.", html);
        using var update = await PostAsync(renter, "/reviews/update", html, new()
        {
            ["RentalRequestId"] = "104", ["Rating"] = "3", ["Comment"] = "Edited isolated feedback.", ["returnUrl"] = destination
        });
        Assert.Equal(HttpStatusCode.Redirect, update.StatusCode);
        html = await renter.GetStringAsync(destination);
        Assert.Contains("Edited isolated feedback.", html);
        using var delete = await PostAsync(renter, "/reviews/delete", html,
            new() { ["rentalRequestId"] = "104", ["returnUrl"] = destination });
        Assert.Equal(HttpStatusCode.Redirect, delete.StatusCode);
        using var scope = host.Application.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reviews.ToListAsync());
    }

    /// <summary>
    /// Does not leak a rental by changing tabs or supplying another participant's request identifier.
    /// </summary>
    /// <param name="tab">The requested unauthorized scope.</param>
    /// <param name="id">The inaccessible or nonexistent rental.</param>
    /// <returns>Completion of opaque not-found assertions.</returns>
    [Theory]
    [InlineData("incoming", 100)]
    [InlineData("incoming", 300)]
    [InlineData("incoming", 999999)]
    [InlineData("renting", 200)]
    [InlineData("renting", 300)]
    public async Task ForgedDeepLinksRemainOpaqueAsync(string tab, int id)
    {
        using var response = await renter.GetAsync($"/rentals/transactions?tab={tab}&requestId={id}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Unrelated private activity", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Requires authentication for both tabs before any private history is returned.
    /// </summary>
    /// <param name="tab">The requested tab.</param>
    /// <returns>Completion of authentication assertions.</returns>
    [Theory]
    [InlineData("renting")]
    [InlineData("incoming")]
    public async Task UnifiedRouteRequiresAuthenticationAsync(string tab)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        using var result = await client.GetAsync("/rentals/transactions?tab=" + tab);
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        Assert.Contains("/Identity/Account/Login", result.Headers.Location!.OriginalString);
    }

    /// <summary>
    /// Keeps tab selection in canonical pagination and rejects malformed bounds without leaking activity.
    /// </summary>
    /// <returns>Completion of page-size and validation assertions.</returns>
    [Fact]
    public async Task PaginationKeepsTheSelectedTabAsync()
    {
        var html = WebUtility.HtmlDecode(await renter.GetStringAsync("/rentals/transactions?tab=renting&pageNumber=2&pageSize=1"));
        Assert.Contains("/rentals/transactions?tab=renting&pageNumber=3&pageSize=1", html);
        Assert.Single(CardIds(html));
        using var malformed = await renter.GetAsync("/rentals/transactions?tab=incoming&pageNumber=invalid");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    /// <summary>
    /// Uses concise, role-specific empty states with the same shared page and no opposite-scope records.
    /// </summary>
    /// <param name="incoming">Whether to exercise the owner tab.</param>
    /// <returns>Completion of empty-state assertions.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyScopesKeepMinimalUnifiedPresentationAsync(bool incoming)
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.Messages.RemoveRange(database.Messages);
        database.RentalRequests.RemoveRange(database.RentalRequests);
        await database.SaveChangesAsync();
        var html = WebUtility.HtmlDecode(await renter.GetStringAsync("/rentals/transactions?tab=" + (incoming ? "incoming" : "renting")));
        Assert.Contains(incoming ? "No rental requests yet." : "You haven't rented anything yet.", html);
        Assert.Empty(CardIds(html));
        Assert.Contains("<h1>Rental Transactions</h1>", html);
    }

    /// <summary>
    /// Keeps one tab useful when the account has activity only in the opposite participant role.
    /// </summary>
    /// <param name="renterOnly">Whether to remove the renter's owned listing as well as the reciprocal rental.</param>
    /// <returns>Completion of one-sided account activity assertions.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneSidedActivityDoesNotHideTheOtherTabAsync(bool renterOnly)
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.RentalRequests.Remove((await database.RentalRequests.FindAsync(200))!);

        if (renterOnly)
        {
            database.AvailabilityWindows.RemoveRange(database.AvailabilityWindows.Where(window => window.ListingId == 8));
            database.Listings.Remove((await database.Listings.FindAsync(8))!);
        }

        await database.SaveChangesAsync();
        var client = renterOnly ? renter : owner;
        var emptyTab = renterOnly ? "incoming" : "renting";
        var activeTab = renterOnly ? "renting" : "incoming";
        var empty = await client.GetStringAsync("/rentals/transactions?tab=" + emptyTab);
        var active = await client.GetStringAsync("/rentals/transactions?tab=" + activeTab);
        Assert.Empty(CardIds(empty));
        Assert.Equal(6, CardIds(active).Length);
        Assert.Contains("/rentals/transactions?tab=" + activeTab, empty);
    }

    /// <summary>
    /// Creates a synthetic participant client with cookies confined to the private test host.
    /// </summary>
    /// <param name="header">The test-only identity header.</param>
    /// <returns>The isolated authenticated client.</returns>
    private HttpClient Client(string header)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        client.DefaultRequestHeaders.Add(header, "true");
        return client;
    }

    /// <summary>
    /// Collects rendered rental identifiers without inspecting account information.
    /// </summary>
    /// <param name="html">The real MVC page.</param>
    /// <returns>The displayed rental identifiers in presentation order.</returns>
    private static int[] CardIds(string html) => Regex.Matches(html, "data-rental-record=\"([0-9]+)\"")
        .Select(match => int.Parse(match.Groups[1].Value)).ToArray();

    /// <summary>
    /// Posts only editable fixture values with a genuine matching antiforgery token.
    /// </summary>
    /// <param name="client">The private authenticated client.</param>
    /// <param name="url">The existing POST endpoint.</param>
    /// <param name="html">The corresponding form page.</param>
    /// <param name="values">The test form values.</param>
    /// <returns>The actual MVC response without following redirects.</returns>
    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string html, Dictionary<string, string> values)
    {
        values["__RequestVerificationToken"] = WebUtility.HtmlDecode(Regex.Match(html,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        return client.PostAsync(url, new FormUrlEncodedContent(values));
    }

    /// <summary>
    /// Builds a public synthetic listing for reciprocal and unrelated participant scopes.
    /// </summary>
    /// <param name="id">The test listing identifier.</param>
    /// <param name="ownerId">The synthetic owner identity.</param>
    /// <param name="title">The public fixture title.</param>
    /// <returns>The isolated listing.</returns>
    private static Listing Listing(int id, string ownerId, string title) => new()
    {
        ListingId = id, OwnerId = ownerId, Title = title, Description = "Isolated rental navigation fixture.",
        Status = ListingStatus.Published, DailyPriceCents = 9999, PickupArea = "Vancouver",
        Category = ListingCategory.Tools, Condition = ItemCondition.Good,
        CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch, PublishedAtUtc = DateTime.UnixEpoch,
        AvailabilityWindows = [new() { StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2027, 1, 1) }]
    };

    /// <summary>
    /// Builds a stored-price rental fixture at a deterministic lifecycle boundary.
    /// </summary>
    /// <param name="id">The fixture rental identifier.</param>
    /// <param name="listingId">The fixture listing.</param>
    /// <param name="renterId">The synthetic renter.</param>
    /// <param name="status">The persisted status.</param>
    /// <returns>The isolated rental.</returns>
    private static RentalRequest Rental(int id, int listingId, string renterId, RentalStatus status)
    {
        var first = status is RentalStatus.Pending ? 14 : status is RentalStatus.Active ? 8 : status is RentalStatus.Completed ? 6 : 10;
        return new RentalRequest
        {
            RentalRequestId = id, ListingId = listingId, RenterId = renterId, Status = status,
            StartDate = new DateOnly(2026, 12, first), EndDate = new DateOnly(2026, 12, first + 2),
            DailyPriceAtRequestCents = 1250, TotalPriceCents = 2500, CreatedAtUtc = DateTime.UnixEpoch,
            CompletedAtUtc = status == RentalStatus.Completed ? DateTime.UnixEpoch : null
        };
    }

    /// <summary>
    /// Keeps existing date-sensitive lifecycle rules deterministic without changing the application's clock.
    /// </summary>
    private sealed class FixtureClock : TimeProvider
    {
        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    }
}
