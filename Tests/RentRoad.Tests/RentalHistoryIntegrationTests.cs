using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Connects the actual read service, lifecycle service, MVC and Razor against disposable private SQLite.</summary>
public sealed class RentalHistoryIntegrationTests
{
    /// <summary>Each real confirmation changes only the authorized rental, preserves terms and renders the updated history.</summary>
    [Theory]
    [InlineData("approve", RentalStatus.Pending, RentalStatus.Approved)]
    [InlineData("decline", RentalStatus.Pending, RentalStatus.Declined)]
    [InlineData("cancel", RentalStatus.Pending, RentalStatus.Cancelled)]
    [InlineData("activate", RentalStatus.Approved, RentalStatus.Active)]
    [InlineData("complete", RentalStatus.Active, RentalStatus.Completed)]
    public async Task Confirmation_UsesExistingServiceAndRendersResult(string action, RentalStatus source, RentalStatus target)
    {
        var host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddScoped<IRentalManagementReadService, RentalManagementReadService>();
            services.AddScoped<IRentalRequestService, RentalRequestService>();
            services.AddSingleton<TimeProvider>(new Clock());
        } };
        await host.InitializeAsync();
        try
        {
            using (var scope = host.Application.Services.CreateScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                database.Users.Add(new ApplicationUser { Id = "test-renter", DisplayName = "Public renter" });
                database.RentalRequests.Add(new RentalRequest { RentalRequestId = 17, ListingId = 1, RenterId = "test-renter", Status = source,
                    StartDate = new(2026, 12, action == "complete" ? 8 : 10), EndDate = new(2026, 12, action == "complete" ? 10 : 12),
                    DailyPriceAtRequestCents = 2199, TotalPriceCents = 4398, CreatedAtUtc = DateTime.UnixEpoch });
                await database.SaveChangesAsync();
            }
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
            client.DefaultRequestHeaders.Add(action == "cancel" ? "X-Test-Renter" : "X-Test-Owner", "true");
            var path = action == "cancel" ? "mine" : "incoming";
            var html = await client.GetStringAsync("/rentals/" + path);
            var form = Regex.Match(html, "<form[^>]*action=\"/rentals/17/" + action + "[^\"]*\".*?</form>", RegexOptions.Singleline).Value;
            Assert.NotEmpty(form);
            var token = WebUtility.HtmlDecode(Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
            using var post = await client.PostAsync($"/rentals/17/{action}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
            html = await client.GetStringAsync(post.Headers.Location);
            Assert.Contains(SharedResource.Get("RentalStatus." + target), html); Assert.Contains("CA$43.98", html);
            Assert.Contains("data-rental-management-feedback", html);
            using var repeat = await client.PostAsync($"/rentals/17/{action}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
            html = await client.GetStringAsync(repeat.Headers.Location);
            Assert.Contains(SharedResource.Get("RentalManagement." + char.ToUpperInvariant(action[0]) + action[1..] + "Repeated"), WebUtility.HtmlDecode(html));
            using var verify = host.Application.Services.CreateScope();
            var stored = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().RentalRequests.AsNoTracking().SingleAsync();
            Assert.Equal(target, stored.Status); Assert.Equal(2199, stored.DailyPriceAtRequestCents); Assert.Equal(4398, stored.TotalPriceCents);
            Assert.Equal(DateTime.UnixEpoch, stored.CreatedAtUtc); Assert.Equal("test-renter", stored.RenterId);
        }
        finally { await host.DisposeAsync(); }
    }

    /// <summary>Actual owner and renter queries render only their own relationships, including when participants share listings.</summary>
    [Fact]
    public async Task Histories_DoNotRenderOtherParticipantsPrivateRequests()
    {
        var host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddScoped<IRentalManagementReadService, RentalManagementReadService>();
            services.AddScoped<IRentalRequestService, RentalRequestService>();
        } };
        await host.InitializeAsync();
        try
        {
            using (var scope = host.Application.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.Users.AddRange(new ApplicationUser { Id = "test-renter", DisplayName = "My renter" }, new ApplicationUser { Id = "other-renter", DisplayName = "Other renter" }, new ApplicationUser { Id = "other-owner", DisplayName = "Other owner" });
                db.Listings.Add(new Listing { ListingId = 8, OwnerId = "other-owner", Title = "Other-owned private history", Status = ListingStatus.Archived, CreatedAtUtc = DateTime.UnixEpoch, UpdatedAtUtc = DateTime.UnixEpoch });
                db.RentalRequests.AddRange(Request(17, 1, "test-renter"), Request(18, 1, "other-renter"), Request(19, 8, "test-renter"), Request(20, 8, "other-renter"));
                await db.SaveChangesAsync();
            }
            using var client = new HttpClient { BaseAddress = host.Client.BaseAddress };
            client.DefaultRequestHeaders.Add("X-Test-Owner", "true");
            var html = await client.GetStringAsync("/rentals/incoming");
            Assert.Contains("data-rental-record=\"17\"", html); Assert.Contains("data-rental-record=\"18\"", html);
            Assert.DoesNotContain("Other-owned private history", html); Assert.DoesNotContain("data-rental-record=\"19\"", html);
            client.DefaultRequestHeaders.Remove("X-Test-Owner"); client.DefaultRequestHeaders.Add("X-Test-Renter", "true");
            html = await client.GetStringAsync("/rentals/mine");
            Assert.Contains("data-rental-record=\"17\"", html); Assert.Contains("data-rental-record=\"19\"", html);
            Assert.DoesNotContain("data-rental-record=\"18\"", html); Assert.DoesNotContain("data-rental-record=\"20\"", html);
            Assert.DoesNotContain("Other renter", html); Assert.DoesNotContain("private-email", html); Assert.DoesNotContain("private-container", html);
        }
        finally { await host.DisposeAsync(); }
    }

    /// <summary>Builds one synthetic history record inside the private fixture.</summary>
    private static RentalRequest Request(int id, int listing, string renter) => new() { RentalRequestId = id, ListingId = listing,
        RenterId = renter, Status = RentalStatus.Pending, StartDate = new(2026, 12, 10), EndDate = new(2026, 12, 12),
        DailyPriceAtRequestCents = 1250, TotalPriceCents = 2500, CreatedAtUtc = DateTime.UnixEpoch };

    /// <summary>Provides deterministic UTC lifecycle eligibility without changing business rules.</summary>
    private sealed class Clock : TimeProvider
    {
        /// <summary>Returns the first day for activation and the exclusive end date for completion scenarios.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    }
}
