using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Renders real participant history views and confirmation forms with private fixtures and controlled safe projections.</summary>
public sealed class RentalHistoryPageTests : IAsyncLifetime
{
    private readonly RentalManagementStub stub = new();
    private PublicPagesHost host = null!;
    private HttpClient client = null!;

    /// <summary>Creates an isolated loopback host without production startup, secrets or Azure connections.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddSingleton<IRentalManagementReadService>(stub);
            services.AddSingleton<IRentalRequestService>(stub);
        } };
        await host.InitializeAsync();
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        client.DefaultRequestHeaders.Add("X-Test-Owner", "true");
    }

    /// <summary>Disposes only isolated HTTP, keys and private relational resources.</summary>
    public async Task DisposeAsync() { client.Dispose(); await host.DisposeAsync(); }

    /// <summary>Provides one card for each status with explicit server-selected action flags and malicious user display text.</summary>
    private void History(bool incoming, int page = 1, int size = 20)
    {
        var rows = Enum.GetValues<RentalStatus>().Select((status, index) => RentalManagementStub.Item() with
        {
            RentalRequestId = index + 1, ListingTitle = "Camera <script>bad()</script>", CounterpartyDisplayName = "Public <b>name</b>",
            Status = status, CompletedAtUtc = status == RentalStatus.Completed ? DateTime.UnixEpoch : null,
            Actions = incoming ? new(false, status == RentalStatus.Pending, status == RentalStatus.Pending,
                status == RentalStatus.Approved, status == RentalStatus.Active)
                : new(status is RentalStatus.Pending or RentalStatus.Approved, false, false, false, false)
        }).ToArray();
        stub.HistoryResult = new(RentalRequestServiceStatus.Success, new(rows, 45, page, size), Array.Empty<RentalRequestError>());
    }

    /// <summary>Retrieves the anti-forgery token from a particular real confirmation form.</summary>
    private static string Token(string html, string action)
    {
        var form = Regex.Matches(html, "<form[^>]*action=\"[^\"]*/" + action + "[^\"]*\".*?</form>", RegexOptions.Singleline).First().Value;
        return WebUtility.HtmlDecode(Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
    }

    /// <summary>Both views render safe historical terms, all statuses, inclusive dates and the intended participant action set.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task History_RendersTermsStatusesAndActions(bool incoming)
    {
        History(incoming); var html = await client.GetStringAsync(incoming ? "/rentals/incoming" : "/rentals/mine");
        Assert.Contains(incoming ? "Incoming Requests" : "My Rentals", html);
        Assert.Contains("Camera &lt;script&gt;bad()&lt;/script&gt;", html); Assert.Contains("Public &lt;b&gt;name&lt;/b&gt;", html);
        Assert.DoesNotContain("<script>bad()", html); Assert.DoesNotContain("<b>name</b>", html);
        Assert.Contains("datetime=\"2026-12-10\"", html); Assert.Contains("1 rental day", html); Assert.Contains("CA$12.50", html);
        Assert.Contains("/listings/1/images/11", html); Assert.Contains("href=\"/listings/1\"", html);
        Assert.Contains("1970", html); Assert.Contains("UTC", html); Assert.Contains("Completed on", html);
        foreach (var status in Enum.GetValues<RentalStatus>())
        {
            Assert.Contains(SharedResource.Get("RentalStatus." + status), html);
            Assert.Contains(SharedResource.Get("RentalManagementUi." + status + "Description"), WebUtility.HtmlDecode(html));
        }
        var forms = Regex.Matches(html, "<form[^>]*action=\"(/rentals/[^\"]+)\".*?</form>", RegexOptions.Singleline).Cast<Match>().ToArray();
        Assert.Equal(incoming ? 4 : 2, forms.Length);
        foreach (var form in forms)
        {
            Assert.Contains("method=\"post\"", form.Value); Assert.Contains("__RequestVerificationToken", form.Value);
            Assert.Contains("pageNumber=1", form.Value); Assert.Contains("pageSize=20", form.Value);
            foreach (var field in new[] { "OwnerId", "RenterId", "Status", "TotalPriceCents" }) Assert.DoesNotContain("name=\"" + field + "\"", form.Value);
        }
        Assert.Contains("<details class=\"rental-action-confirmation\">", html);
        Assert.Contains(incoming ? "Review approval" : "Review cancellation", html);
        Assert.Contains(incoming ? "Confirm approval" : "Confirm cancellation", html);
        Assert.Contains("aria-label=\"", html); Assert.Contains("rental-management.css", html);
        Assert.Contains("listing-images.js", html);
        Assert.DoesNotContain("secret-id", html);
    }

    /// <summary>Empty histories and out-of-range pages remain distinct and never emit zero or negative page links.</summary>
    [Theory]
    [InlineData(false, 0, 1)] [InlineData(true, 0, 1)] [InlineData(false, 45, 4)]
    public async Task EmptyAndOutOfRangePages_AreHelpful(bool incoming, int total, int number)
    {
        stub.HistoryResult = new(RentalRequestServiceStatus.Success, new(Array.Empty<RentalHistoryItem>(), total, number, 20), Array.Empty<RentalRequestError>());
        var html = WebUtility.HtmlDecode(await client.GetStringAsync($"/rentals/{(incoming ? "incoming" : "mine")}?pageNumber={number}&pageSize=20"));
        Assert.Contains(SharedResource.Get(total == 0 ? incoming ? "RentalManagement.IncomingEmpty" : "RentalManagement.MineEmpty" : "RentalManagementUi.EmptyPage"), html);
        Assert.DoesNotContain("pageNumber=0", html); Assert.DoesNotContain("data-rental-record", html);
        if (number > 1) Assert.Contains("pageNumber=1&pageSize=20", html);
        else Assert.Contains("aria-disabled=\"true\"", html);
    }

    /// <summary>Pagination preserves size and uses bounded Previous/Next links with an accurate current-page label.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Pagination_PreservesHistoryContext(bool incoming)
    {
        History(incoming, 2, 3); var path = incoming ? "incoming" : "mine";
        var html = WebUtility.HtmlDecode(await client.GetStringAsync($"/rentals/{path}?pageNumber=2&pageSize=3"));
        Assert.Contains($"/rentals/transactions?tab={(incoming ? "incoming" : "renting")}&pageNumber=1&pageSize=3", html); Assert.Contains($"/rentals/transactions?tab={(incoming ? "incoming" : "renting")}&pageNumber=3&pageSize=3", html);
        Assert.Contains("Page 2 of 15", html); Assert.Contains("aria-label=\"Rental history pages\"", html);
        Assert.Contains("pageNumber=2&pageSize=3", html);
    }

    /// <summary>Each consequential action posts a genuine token, retains page context and consumes new/repeated feedback exactly once.</summary>
    [Theory]
    [InlineData("approve", false)] [InlineData("approve", true)]
    [InlineData("decline", false)] [InlineData("decline", true)]
    [InlineData("cancel", false)] [InlineData("cancel", true)]
    [InlineData("activate", false)] [InlineData("activate", true)]
    [InlineData("complete", false)] [InlineData("complete", true)]
    public async Task ConfirmationPosts_ShowOneTimeFeedback(string action, bool repeated)
    {
        var incoming = action != "cancel"; History(incoming, 2, 3);
        var path = incoming ? "incoming" : "mine";
        var html = await client.GetStringAsync($"/rentals/{path}?pageNumber=2&pageSize=3");
        var token = Token(html, action);
        stub.Result = RentalManagementMvcTests.Success(repeated);
        using var response = await client.PostAsync($"/rentals/17/{action}?pageNumber=2&pageSize=3", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["__RequestVerificationToken"] = token, ["OwnerId"] = "spoof", ["Status"] = "Completed", ["TotalPriceCents"] = "1" }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Equal($"/rentals/transactions?tab={(incoming ? "incoming" : "renting")}&pageNumber=2&pageSize=3#rental-17", response.Headers.Location!.ToString());
        Assert.Equal(action, stub.Operation); Assert.Equal(17, stub.Id); Assert.Equal("test-owner", stub.Principal!.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
        html = WebUtility.HtmlDecode(await client.GetStringAsync(response.Headers.Location));
        var alert = Regex.Match(html, "<div[^>]*data-rental-management-feedback.*?</div>", RegexOptions.Singleline).Value;
        var resource = "RentalManagement." + char.ToUpperInvariant(action[0]) + action[1..] + (repeated ? "Repeated" : "Succeeded");
        Assert.Contains(SharedResource.Get(resource), alert); Assert.Contains("role=\"status\"", alert);
        Assert.DoesNotContain("data-rental-management-error", html);
        Assert.DoesNotContain("data-rental-management-feedback", await client.GetStringAsync(response.Headers.Location));
    }

    /// <summary>Invalid transitions, availability/conflict races and uncertain writes redirect with error feedback rather than stale success.</summary>
    [Theory]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.InvalidTransition")]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.ReservedDates")]
    [InlineData(RentalRequestServiceStatus.ConcurrencyFailed, "RentalRequest.ConcurrentChange")]
    [InlineData(RentalRequestServiceStatus.PersistenceFailed, "RentalRequest.DecisionUnconfirmed")]
    public async Task FailedActions_ShowOnlyOneTimeError(RentalRequestServiceStatus status, string key)
    {
        History(true); var html = await client.GetStringAsync("/rentals/incoming"); var token = Token(html, "approve");
        using var succeeded = await client.PostAsync("/rentals/1/approve", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        stub.Result = new(status, null, false, new[] { new RentalRequestError("Status", key) });
        using var failed = await client.PostAsync("/rentals/1/approve", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, failed.StatusCode);
        html = WebUtility.HtmlDecode(await client.GetStringAsync(failed.Headers.Location));
        Assert.Contains(SharedResource.Get(key), html); Assert.Contains("role=\"alert\"", html);
        Assert.Contains("data-rental-management-error", html); Assert.DoesNotContain("data-rental-management-feedback", html);
        Assert.DoesNotContain("data-rental-management-error", await client.GetStringAsync(failed.Headers.Location));
    }

    /// <summary>Primary navigation exposes the unified page while the account menu preserves Settings and logout.</summary>
    [Fact]
    public async Task AccountNavigation_ContainsAuthenticatedHistoryLinks()
    {
        var html = await client.GetStringAsync("/");
        var menu = Regex.Match(html, "<ul class=\"dropdown-menu.*?</ul>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("/rentals/transactions", menu); Assert.DoesNotContain("/rentals/mine", menu); Assert.DoesNotContain("/rentals/incoming", menu);
        Assert.Contains("href=\"/rentals/transactions?tab=renting\"", html);
        Assert.Contains("Test Owner", html); Assert.Contains("/settings", menu); Assert.Contains("/Identity/Account/Logout", menu);
        client.DefaultRequestHeaders.Remove("X-Test-Owner"); html = await client.GetStringAsync("/");
        Assert.DoesNotContain("href=\"/rentals/mine\"", html); Assert.DoesNotContain("href=\"/rentals/incoming\"", html);
    }

    /// <summary>Read failures render an error without pretending a history was successfully empty.</summary>
    [Fact]
    public async Task ReadFailure_IsNotAnEmptyHistory()
    {
        stub.HistoryResult = new(RentalRequestServiceStatus.PersistenceFailed, null, new[] { new RentalRequestError("", "RentalManagement.ReadUnavailable") });
        using var response = await client.GetAsync("/rentals/mine");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode); var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(SharedResource.Get("RentalManagement.ReadUnavailable"), html); Assert.DoesNotContain(SharedResource.Get("RentalManagement.MineEmpty"), html);
    }
}
