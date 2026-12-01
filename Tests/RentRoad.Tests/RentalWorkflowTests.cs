using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using RentRoad.Services.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises complete MVC/Razor workflows and targeted final-stage regressions without live SQL or Blob access.</summary>
public sealed class RentalWorkflowTests : IAsyncLifetime
{
    private readonly RentalWorkflowFixture fixture = new();
    private HttpClient owner = null!;
    private HttpClient renter = null!;
    private HttpClient second = null!;

    /// <summary>Creates independent actor sessions and fully real business services within the private fixture.</summary>
    public async Task InitializeAsync()
    {
        await fixture.InitializeAsync(); owner = fixture.Client("owner"); renter = fixture.Client("a"); second = fixture.Client("b");
    }

    /// <summary>Disposes sessions, ephemeral keys and private data.</summary>
    public async Task DisposeAsync() { owner.Dispose(); renter.Dispose(); second.Dispose(); await fixture.DisposeAsync(); }

    /// <summary>Extracts a genuine request token from the real rendered page.</summary>
    private static string Token(string html) => WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);

    /// <summary>Submits inclusive dates and adversarial ignored fields with a genuine token, retaining the response before PRG consumption.</summary>
    private async Task<HttpResponseMessage> SubmitAsync(HttpClient client, string first = "2026-12-10", string last = "2026-12-12")
    {
        var html = await client.GetStringAsync("/listings/1/request");
        return await client.PostAsync("/listings/1/request", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["FirstDay"] = first, ["LastDay"] = last, ["__RequestVerificationToken"] = Token(html), ["RenterId"] = "test-owner", ["OwnerId"] = "other-owner", ["Status"] = "Completed", ["DailyPriceAtRequestCents"] = "1", ["TotalPriceCents"] = "1" }));
    }

    /// <summary>Posts a route-only lifecycle operation with a real token for the current actor.</summary>
    private async Task<HttpResponseMessage> DecideAsync(HttpClient client, int id, string action)
    {
        var html = await client.GetStringAsync(action == "cancel" ? "/rentals/mine" : "/rentals/incoming");
        return await client.PostAsync($"/rentals/{id}/{action}", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["__RequestVerificationToken"] = Token(html), ["OwnerId"] = "other-owner", ["RenterId"] = "test-owner", ["Status"] = "Completed", ["TotalPriceCents"] = "1" }));
    }

    /// <summary>Reads a fresh persisted request without leaking a tracking graph between operations.</summary>
    private async Task<RentalRequest> RequestAsync(string actor = "test-renter")
    {
        RentalRequest request = null!;
        await fixture.WithDatabaseAsync(async database => request = await database.RentalRequests.AsNoTracking().SingleAsync(row => row.RenterId == actor));
        return request;
    }

    /// <summary>Requires one history card's status, keeping assertions independent of other cards and hidden resources.</summary>
    private static void CardStatus(string html, int id, RentalStatus status)
    {
        var card = Regex.Match(html, "<article[^>]*data-rental-record=\"" + id + "\".*?</article>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(card); Assert.Contains("rental-status-" + status.ToString().ToLowerInvariant(), card);
    }

    /// <summary>Traverses real creation, competing requests, approval, protected reservations, activation and completion through HTTP/Razor.</summary>
    [Fact]
    public async Task CompleteWorkflow_PreservesTermsAndSerialReservationRules()
    {
        var details = await renter.GetStringAsync("/listings/1");
        Assert.Contains("href=\"/listings/1/request\"", details); Assert.Contains("/listings/1/images/1", details);
        using var photo = await renter.GetAsync("/listings/1/images/1");
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode); Assert.Equal("image/png", photo.Content.Headers.ContentType!.MediaType);
        Assert.Equal(RentalWorkflowFixture.Photo, await photo.Content.ReadAsByteArrayAsync());
        using var sent = await SubmitAsync(renter); Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        Assert.Contains(SharedResource.Get("RentalRequest.Submitted"), WebUtility.HtmlDecode(await renter.GetStringAsync(sent.Headers.Location)));
        var original = await RequestAsync();
        Assert.Equal(RentalStatus.Pending, original.Status); Assert.Equal(new DateOnly(2026, 12, 13), original.EndDate);
        Assert.Equal(2199, original.DailyPriceAtRequestCents); Assert.Equal(6597, original.TotalPriceCents); Assert.Null(original.DecisionAtUtc);
        using var duplicate = await SubmitAsync(renter);
        Assert.Contains(SharedResource.Get("RentalRequest.AlreadyPending"), WebUtility.HtmlDecode(await renter.GetStringAsync(duplicate.Headers.Location)));
        using var competing = await SubmitAsync(second); Assert.Equal(HttpStatusCode.Redirect, competing.StatusCode);
        var competitor = await RequestAsync("test-renter-b");
        CardStatus(await renter.GetStringAsync("/rentals/mine"), original.RentalRequestId, RentalStatus.Pending);
        var incoming = await owner.GetStringAsync("/rentals/incoming");
        Assert.Contains("Renter A &lt;public&gt;", incoming); Assert.Contains("Renter B &lt;public&gt;", incoming);
        Assert.DoesNotContain("Renter B", await renter.GetStringAsync("/rentals/mine"));
        await fixture.WithDatabaseAsync(async database => await database.Listings.Where(row => row.ListingId == 1)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.DailyPriceCents, 9999L)));
        using var approved = await DecideAsync(owner, original.RentalRequestId, "approve");
        CardStatus(await owner.GetStringAsync(approved.Headers.Location), original.RentalRequestId, RentalStatus.Approved);
        CardStatus(await renter.GetStringAsync("/rentals/mine"), original.RentalRequestId, RentalStatus.Approved);
        var approval = await RequestAsync(); Assert.NotNull(approval.DecisionAtUtc); Assert.Equal(6597, approval.TotalPriceCents);
        using var replay = await DecideAsync(owner, original.RentalRequestId, "approve");
        Assert.Contains(SharedResource.Get("RentalManagement.ApproveRepeated"), WebUtility.HtmlDecode(await owner.GetStringAsync(replay.Headers.Location)));
        Assert.Equal(approval.DecisionAtUtc, (await RequestAsync()).DecisionAtUtc);
        using var blockedApproval = await DecideAsync(owner, competitor.RentalRequestId, "approve");
        Assert.Contains(SharedResource.Get("RentalRequest.ReservedDates"), WebUtility.HtmlDecode(await owner.GetStringAsync(blockedApproval.Headers.Location)));
        Assert.Equal(RentalStatus.Pending, (await RequestAsync("test-renter-b")).Status);
        using var conflict = await SubmitAsync(second, "2026-12-11", "2026-12-12");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode); Assert.Contains(SharedResource.Get("RentalRequest.ReservedDates"), await conflict.Content.ReadAsStringAsync());
        using (var scope = fixture.Application.Services.CreateScope())
        {
            var deniedBlock = await scope.ServiceProvider.GetRequiredService<IListingService>().CreateAvailabilityBlockAsync(1,
                OwnerMvcTestContext.Principal("test-owner"), new(new(2026, 12, 10), new(2026, 12, 13), "Private reason"));
            Assert.Equal(ListingServiceStatus.Conflict, deniedBlock.Status);
        }
        using var early = await DecideAsync(owner, original.RentalRequestId, "activate");
        Assert.Contains(SharedResource.Get("RentalRequest.ActivationTooEarly"), WebUtility.HtmlDecode(await owner.GetStringAsync(early.Headers.Location)));
        fixture.Clock.Now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        using var tooLateCancel = await DecideAsync(renter, original.RentalRequestId, "cancel");
        Assert.Contains(SharedResource.Get("RentalRequest.CancellationTooLate"), WebUtility.HtmlDecode(await renter.GetStringAsync(tooLateCancel.Headers.Location)));
        using var active = await DecideAsync(owner, original.RentalRequestId, "activate");
        CardStatus(await renter.GetStringAsync("/rentals/mine"), original.RentalRequestId, RentalStatus.Active);
        using var activeConflict = await DecideAsync(owner, competitor.RentalRequestId, "approve");
        Assert.Contains(SharedResource.Get("RentalRequest.ReservedDates"), WebUtility.HtmlDecode(await owner.GetStringAsync(activeConflict.Headers.Location)));
        using var earlyComplete = await DecideAsync(owner, original.RentalRequestId, "complete");
        Assert.Contains(SharedResource.Get("RentalRequest.CompletionTooEarly"), WebUtility.HtmlDecode(await owner.GetStringAsync(earlyComplete.Headers.Location)));
        fixture.Clock.Now = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        using var completed = await DecideAsync(owner, original.RentalRequestId, "complete");
        CardStatus(await owner.GetStringAsync(completed.Headers.Location), original.RentalRequestId, RentalStatus.Completed);
        var finished = await RequestAsync(); Assert.Equal(fixture.Clock.Now.UtcDateTime, finished.CompletedAtUtc);
        using var completedReplay = await DecideAsync(owner, original.RentalRequestId, "complete");
        Assert.Equal(finished.CompletedAtUtc, (await RequestAsync()).CompletedAtUtc);
        Assert.Equal(original.CreatedAtUtc, finished.CreatedAtUtc); Assert.Equal(original.StartDate, finished.StartDate); Assert.Equal(original.EndDate, finished.EndDate);
        Assert.Equal(approval.DecisionAtUtc, finished.DecisionAtUtc); Assert.Equal(2199, finished.DailyPriceAtRequestCents); Assert.Equal(6597, finished.TotalPriceCents);
        using (var scope = fixture.Application.Services.CreateScope())
        {
            var freed = await scope.ServiceProvider.GetRequiredService<IListingService>().CreateAvailabilityBlockAsync(1,
                OwnerMvcTestContext.Principal("test-owner"), new(new(2026, 12, 10), new(2026, 12, 13), "Completed history does not reserve"));
            Assert.True(freed.IsSuccess);
        }
        using var future = await SubmitAsync(second, "2026-12-14", "2026-12-15"); Assert.Equal(HttpStatusCode.Redirect, future.StatusCode);
    }

    /// <summary>Pending/Approved cancellation preserves history and releases reservations for an existing competing request.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Cancellation_ReleasesDatesWithoutDeletingTerms(bool approve)
    {
        using var sent = await SubmitAsync(renter); using var competing = await SubmitAsync(second);
        var original = await RequestAsync(); var other = await RequestAsync("test-renter-b");
        if (approve) { using var decision = await DecideAsync(owner, original.RentalRequestId, "approve"); }
        var before = await RequestAsync();
        using var cancelled = await DecideAsync(renter, original.RentalRequestId, "cancel");
        CardStatus(await renter.GetStringAsync(cancelled.Headers.Location), original.RentalRequestId, RentalStatus.Cancelled);
        using var replay = await DecideAsync(renter, original.RentalRequestId, "cancel");
        Assert.Contains(SharedResource.Get("RentalManagement.CancelRepeated"), WebUtility.HtmlDecode(await renter.GetStringAsync(replay.Headers.Location)));
        using var next = await DecideAsync(owner, other.RentalRequestId, "approve");
        CardStatus(await owner.GetStringAsync(next.Headers.Location), other.RentalRequestId, RentalStatus.Approved);
        var after = await RequestAsync(); Assert.Equal(before.DecisionAtUtc, after.DecisionAtUtc); Assert.Equal(before.CreatedAtUtc, after.CreatedAtUtc);
        Assert.Equal(before.TotalPriceCents, after.TotalPriceCents); Assert.Equal(before.EndDate, after.EndDate);
    }

    /// <summary>Declining is terminal, idempotent and does not reserve dates or automatically affect another request.</summary>
    [Fact]
    public async Task Decline_RetainsHistoryAndCannotReopen()
    {
        using var sent = await SubmitAsync(renter); var original = await RequestAsync();
        using var decline = await DecideAsync(owner, original.RentalRequestId, "decline");
        CardStatus(await renter.GetStringAsync("/rentals/mine"), original.RentalRequestId, RentalStatus.Declined);
        var decided = await RequestAsync();
        using var replay = await DecideAsync(owner, original.RentalRequestId, "decline");
        Assert.Equal(decided.DecisionAtUtc, (await RequestAsync()).DecisionAtUtc);
        using var invalid = await DecideAsync(owner, original.RentalRequestId, "approve");
        Assert.Contains(SharedResource.Get("RentalRequest.InvalidTransition"), WebUtility.HtmlDecode(await owner.GetStringAsync(invalid.Headers.Location)));
        using var secondSent = await SubmitAsync(second); var other = await RequestAsync("test-renter-b");
        using var approved = await DecideAsync(owner, other.RentalRequestId, "approve");
        Assert.Equal(RentalStatus.Approved, (await RequestAsync("test-renter-b")).Status);
    }

    /// <summary>Owners can close overdue reservations on nonpublic listings without reopening them or changing agreed terms.</summary>
    [Theory]
    [InlineData(ListingStatus.Archived)] [InlineData(ListingStatus.Unavailable)]
    public async Task OverduePrivateRental_CanActivateThenComplete(ListingStatus status)
    {
        using var sent = await SubmitAsync(renter); var original = await RequestAsync();
        using var approved = await DecideAsync(owner, original.RentalRequestId, "approve");
        await fixture.WithDatabaseAsync(async db => await db.Listings.Where(row => row.ListingId == 1).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, status)));
        fixture.Clock.Now = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        using var shortcut = await DecideAsync(owner, original.RentalRequestId, "complete");
        Assert.Equal(RentalStatus.Approved, (await RequestAsync()).Status);
        using var active = await DecideAsync(owner, original.RentalRequestId, "activate");
        Assert.Equal(RentalStatus.Active, (await RequestAsync()).Status);
        using var completed = await DecideAsync(owner, original.RentalRequestId, "complete");
        CardStatus(await renter.GetStringAsync("/rentals/mine"), original.RentalRequestId, RentalStatus.Completed);
        var after = await RequestAsync(); Assert.Equal(original.TotalPriceCents, after.TotalPriceCents); Assert.Equal(original.EndDate, after.EndDate);
        using var reopen = await DecideAsync(owner, original.RentalRequestId, "activate");
        Assert.Equal(RentalStatus.Completed, (await RequestAsync()).Status);
    }

    /// <summary>Actual request binding and service validation agree on window unions, blocks and calendar boundaries.</summary>
    [Theory]
    [InlineData("adjacent", "2026-12-10", "2026-12-12", 302, 3)]
    [InlineData("one", "2026-12-10", "2026-12-10", 302, 1)]
    [InlineData("year", "2026-12-31", "2027-01-01", 302, 2)]
    [InlineData("gap", "2026-12-10", "2026-12-12", 409, 0)]
    [InlineData("partial", "2026-12-31", "2027-01-02", 409, 0)]
    [InlineData("blocked", "2026-12-19", "2026-12-21", 409, 0)]
    [InlineData("past", "2026-11-10", "2026-11-11", 400, 0)]
    [InlineData("past", "2026-11-11", "2026-11-11", 400, 0)]
    public async Task AvailabilityAndCalendar_AgreeAcrossHttpAndStorage(string scenario, string first, string last, int expected, int days)
    {
        if (scenario == "gap") await fixture.WithDatabaseAsync(async database => await database.AvailabilityWindows
            .Where(row => row.ListingId == 1 && row.StartDate == new DateOnly(2026, 12, 11))
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.StartDate, new DateOnly(2026, 12, 12))));
        using var response = await SubmitAsync(renter, first, last);
        Assert.Equal(expected, (int)response.StatusCode);
        if (days > 0)
        {
            var request = await RequestAsync(); Assert.Equal(DateOnly.Parse(last).AddDays(1), request.EndDate);
            Assert.Equal(2199L * days, request.TotalPriceCents);
            var history = await renter.GetStringAsync("/rentals/mine"); Assert.Contains(DateOnly.Parse(last).ToString("MMM d, yyyy"), history);
        }
        else
        {
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            var key = scenario == "past" ? "RentalRequest.FutureStartRequired" : scenario == "blocked" ? "RentalRequest.BlockedDates" : "RentalRequest.OutsideAvailability";
            Assert.Contains(SharedResource.Get(key), html); Assert.Contains("value=\"" + first + "\"", html);
            await fixture.WithDatabaseAsync(async database => Assert.Equal(0, await database.RentalRequests.CountAsync()));
        }
    }

    /// <summary>Reservations touching the exclusive boundary do not overlap.</summary>
    [Fact]
    public async Task AdjacentReservations_AreAllowed()
    {
        using var first = await SubmitAsync(renter); var a = await RequestAsync();
        using var approvedA = await DecideAsync(owner, a.RentalRequestId, "approve");
        using var next = await SubmitAsync(second, "2026-12-13", "2026-12-14"); Assert.Equal(HttpStatusCode.Redirect, next.StatusCode);
        var b = await RequestAsync("test-renter-b"); using var approvedB = await DecideAsync(owner, b.RentalRequestId, "approve");
        Assert.Equal(RentalStatus.Approved, (await RequestAsync()).Status); Assert.Equal(RentalStatus.Approved, (await RequestAsync("test-renter-b")).Status);
    }

    /// <summary>Real service authorization rejects role forgery and keeps missing versus unauthorized identifiers opaque.</summary>
    [Theory]
    [InlineData("approve")] [InlineData("decline")] [InlineData("activate")] [InlineData("complete")] [InlineData("cancel")]
    public async Task RoleForgery_DoesNotRevealOrChangeRequests(string action)
    {
        using var sent = await SubmitAsync(renter); var stored = await RequestAsync();
        var client = action == "cancel" ? owner : renter;
        using var denied = await DecideAsync(client, stored.RentalRequestId, action);
        using var absent = await DecideAsync(client, 999, action);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode); Assert.Equal(absent.StatusCode, denied.StatusCode);
        Assert.Equal(await absent.Content.ReadAsStringAsync(), await denied.Content.ReadAsStringAsync());
        Assert.Equal(RentalStatus.Pending, (await RequestAsync()).Status);
        using var other = fixture.Client("other");
        var incoming = await other.GetStringAsync("/rentals/incoming?OwnerId=test-owner"); Assert.DoesNotContain("data-rental-record", incoming);
        var mine = await second.GetStringAsync("/rentals/mine?RenterId=test-renter"); Assert.DoesNotContain("data-rental-record", mine);
    }

    /// <summary>Anonymous access challenges Identity and self-rental remains forbidden despite forged form identifiers.</summary>
    [Fact]
    public async Task AuthenticationAndSelfRental_RemainProtected()
    {
        using var anonymous = fixture.Client();
        using var get = await anonymous.GetAsync("/listings/1/request");
        Assert.Equal(HttpStatusCode.Redirect, get.StatusCode); Assert.Contains("ReturnUrl=%2Flistings%2F1%2Frequest", get.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        var token = Token(await owner.GetStringAsync("/rentals/incoming"));
        using var denied = await owner.PostAsync("/listings/1/request", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["FirstDay"] = "2026-12-10", ["LastDay"] = "2026-12-12", ["RenterId"] = "test-renter", ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("/Identity/Account/AccessDenied", denied.Headers.Location!.ToString());
        await fixture.WithDatabaseAsync(async database => Assert.Equal(0, await database.RentalRequests.CountAsync()));
    }

    /// <summary>Historical rental cards must remain useful without directing renters to private public-detail URLs or requesting private photos.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft)] [InlineData(ListingStatus.Unavailable)] [InlineData(ListingStatus.Archived)]
    public async Task PrivateHistory_AvoidsBrokenPublicLinksAndPrivateImageRequests(ListingStatus status)
    {
        using var submitted = await SubmitAsync(renter);
        Assert.Equal(HttpStatusCode.Redirect, submitted.StatusCode);
        var before = await RequestAsync();
        await fixture.WithDatabaseAsync(async database => await database.Listings.Where(row => row.ListingId == 1).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, status)));
        using var publicDetails = await renter.GetAsync("/listings/1"); Assert.Equal(HttpStatusCode.NotFound, publicDetails.StatusCode);
        var mine = await renter.GetStringAsync("/rentals/mine");
        Assert.DoesNotContain("href=\"/listings/1\"", mine); Assert.DoesNotContain("src=\"/listings/1/images/", mine);
        Assert.Contains(SharedResource.Get("RentalManagementUi.HistoricalListingUnavailable"), mine);
        Assert.Contains("CA$65.97", mine); Assert.Contains("Dec 12, 2026", mine); Assert.Contains("Test Owner", mine);
        var incoming = await owner.GetStringAsync("/rentals/incoming");
        Assert.DoesNotContain("href=\"/listings/1\"", incoming); Assert.Contains("href=\"/my/listings/1/edit\"", incoming);
        using var editable = await owner.GetAsync("/my/listings/1/edit"); Assert.Equal(HttpStatusCode.OK, editable.StatusCode);
        using var denied = await renter.GetAsync("/listings/1/images/1"); Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var allowed = await owner.GetAsync("/listings/1/images/1"); Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(RentalWorkflowFixture.Photo, await allowed.Content.ReadAsByteArrayAsync());
        var after = await RequestAsync(); Assert.Equal(before.DailyPriceAtRequestCents, after.DailyPriceAtRequestCents); Assert.Equal(before.TotalPriceCents, after.TotalPriceCents);
    }

    /// <summary>Missing primary flags and legacy missing image metadata do not hide or corrupt rental history.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task MissingPrimaryImage_HasSafeHistoryFallback(bool removeMetadata)
    {
        using var sent = await SubmitAsync(renter);
        await fixture.WithDatabaseAsync(async database =>
        {
            if (removeMetadata) await database.ListingImages.Where(row => row.ListingId == 1).ExecuteDeleteAsync();
            else await database.ListingImages.Where(row => row.ListingId == 1).ExecuteUpdateAsync(set => set.SetProperty(row => row.IsPrimary, false));
        });
        var html = await renter.GetStringAsync("/rentals/mine");
        Assert.Contains("CA$65.97", html); Assert.Contains("Dec 12, 2026", html);
        if (removeMetadata)
        {
            Assert.Contains(SharedResource.Get("Gallery.Empty"), html); Assert.DoesNotContain("src=\"/listings/1/images/", html);
        }
        else
        {
            Assert.Contains("src=\"/listings/1/images/1\"", html);
            using var image = await renter.GetAsync("/listings/1/images/1"); Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        }
    }

    /// <summary>Unconsumed request confirmation must not appear on another listing's Details page.</summary>
    [Fact]
    public async Task SubmissionFeedback_IsScopedToItsListing()
    {
        using var submitted = await SubmitAsync(renter); Assert.Equal(HttpStatusCode.Redirect, submitted.StatusCode);
        var otherListing = await renter.GetStringAsync("/listings/2"); Assert.DoesNotContain("data-rental-feedback", otherListing);
    }

    /// <summary>A failed second submission must not leave an earlier unconsumed success message attached to later Details navigation.</summary>
    [Fact]
    public async Task FailedSubmission_DiscardsStaleSuccessFeedback()
    {
        using var submitted = await SubmitAsync(renter); Assert.Equal(HttpStatusCode.Redirect, submitted.StatusCode);
        using var invalid = await SubmitAsync(renter, "2026-12-12", "2026-12-10"); Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var html = await renter.GetStringAsync("/listings/1"); Assert.DoesNotContain("data-rental-feedback", html);
    }
}
