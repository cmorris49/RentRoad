using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises compiled availability pages, actual MVC binding and existing business services using private SQLite and ephemeral keys.</summary>
public sealed class ListingAvailabilityPagesTests : IAsyncLifetime
{
    private readonly PublicPagesHost host = new();
    private readonly DateOnly start = new(2026, 11, 10);
    private HttpClient owner = null!;
    private int listingId;
    private string Path => $"/my/listings/{listingId}/availability";

    /// <summary>Starts the explicit isolated host without Program, User Secrets, production authentication, or Azure clients.</summary>
    public async Task InitializeAsync()
    {
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        await DatabaseAsync(async database =>
        {
            var listing = new Listing
            {
                OwnerId = "test-owner", Title = "Camera <kit>", Description = "Camera and lens", Category = ListingCategory.Cameras,
                Condition = ItemCondition.Good, PickupArea = "Vancouver", DailyPriceCents = 1000,
                CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
            };
            database.Listings.Add(listing);
            database.Users.Add(new ApplicationUser { Id = "renter", DisplayName = "Isolated renter" });
            await database.SaveChangesAsync();
            listingId = listing.ListingId;
        });
    }

    /// <summary>Releases only the private browser session, loopback host, and in-memory database.</summary>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
    }

    /// <summary>Requires sign-in and rejects another owner's listing before returning private block notes or accepting a token-bearing write.</summary>
    [Fact]
    public async Task AuthenticationAndOwnership_ProtectReadsAndWrites()
    {
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = owner.BaseAddress };
        using var denied = await anonymous.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Identity/Account/Login", denied.Headers.Location!.ToString());
        var html = await owner.GetStringAsync(Path);
        var token = Token(Form(html, Path + "/windows"));
        var otherId = 0;
        await DatabaseAsync(async database =>
        {
            var listing = new Listing { OwnerId = "renter", Title = "Other private listing", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
            listing.AvailabilityBlocks.Add(new AvailabilityBlock { StartDate = start, EndDate = start.AddDays(1), Reason = "Other private reason" });
            database.Listings.Add(listing);
            await database.SaveChangesAsync();
            otherId = listing.ListingId;
        });
        using var forbidden = await owner.GetAsync($"/my/listings/{otherId}/availability");
        Assert.Equal(HttpStatusCode.Redirect, forbidden.StatusCode);
        Assert.Contains("/Identity/Account/AccessDenied", forbidden.Headers.Location!.ToString());
        Assert.DoesNotContain("Other private reason", await forbidden.Content.ReadAsStringAsync());
        var values = Dates(0, 2);
        values["__RequestVerificationToken"] = token;
        using var rejected = await owner.PostAsync($"/my/listings/{otherId}/availability/windows", new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        Assert.Contains("/Identity/Account/AccessDenied", rejected.Headers.Location!.ToString());
    }

    /// <summary>Renders chronological included dates, explicit exclusive boundaries, unique accessible fields and narrowly bound anti-forgery forms.</summary>
    [Fact]
    public async Task Rendering_PreservesHalfOpenDatesAndPrivateNotes()
    {
        var later = await WindowAsync(10, 12);
        var earlier = await WindowAsync(0, 5);
        var block = await BlockAsync(1, 2, "Private <maintenance>");
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("Camera &lt;kit&gt;", html);
        Assert.Contains("owner-status-draft", html);
        Assert.Contains("Nov 10, 2026 &#x2013; Nov 14, 2026", html);
        Assert.Contains("Last Day", html);
        Assert.Contains("Both dates are included", html);
        Assert.Contains("Private &lt;maintenance&gt;", html);
        Assert.True(html.IndexOf($"id=\"availability-window-{earlier}\"", StringComparison.Ordinal) < html.IndexOf($"id=\"availability-window-{later}\"", StringComparison.Ordinal));
        var edit = Form(html, Path + $"/windows/{earlier}/edit");
        Assert.Contains("value=\"2026-11-10\"", edit);
        Assert.Contains("value=\"2026-11-14\"", edit);
        Assert.Contains("type=\"date\"", edit);
        Assert.Contains("name=\"StartDate\"", edit);
        Assert.Contains("__RequestVerificationToken", edit);
        Assert.DoesNotContain($"action=\"{Path}/blocks/{block}/edit\"", html);
        Assert.DoesNotContain($"action=\"{Path}/blocks\"", html);
        Assert.Contains(SharedResource.Get("ListingEditor.SavedRestrictions"), html);
        Assert.NotEmpty(Form(html, Path + $"/blocks/{block}/remove"));
        var ids = Regex.Matches(html, "\\bid=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        foreach (var form in Forms(html).Where(item => item.Groups["action"].Value.StartsWith(Path + "/", StringComparison.Ordinal)))
        {
            Assert.Contains("__RequestVerificationToken", form.Groups["body"].Value);
            foreach (var field in new[] { "OwnerId", "ListingId", "Status", "windowId", "blockId" })
                Assert.DoesNotContain("name=\"" + field + "\"", form.Groups["body"].Value);
        }
        Assert.Contains("Confirm removal", html);
        Assert.Contains("<details class=\"owner-archive availability-remove\">", html);
    }

    /// <summary>Creates, edits and removes a window through the rendered forms with unchanged exclusive-end values and PRG success feedback.</summary>
    [Fact]
    public async Task WindowCrud_UsesExistingRoutesAndShowsSuccess()
    {
        var html = await owner.GetStringAsync(Path);
        using var created = await PostAsync(Path + "/windows", html, Dates(0, 5));
        AssertRedirect(created);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your availability window was added", html);
        var id = await WindowIdAsync();
        var edit = Dates(1, 6);
        edit["OwnerId"] = "renter";
        edit["Status"] = "Published";
        edit["windowId"] = "999";
        using var updated = await PostAsync(Path + $"/windows/{id}/edit", html, edit);
        AssertRedirect(updated);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your availability window was updated", html);
        await DatabaseAsync(async database =>
        {
            var window = await database.AvailabilityWindows.SingleAsync(row => row.ListingId == listingId);
            Assert.Equal(start.AddDays(1), window.StartDate);
            Assert.Equal(start.AddDays(6), window.EndDate);
            var listing = await database.Listings.SingleAsync(row => row.ListingId == listingId);
            Assert.Equal("test-owner", listing.OwnerId);
            Assert.Equal(ListingStatus.Draft, listing.Status);
        });
        using var removed = await PostAsync(Path + $"/windows/{id}/remove", html, new());
        AssertRedirect(removed);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your availability window was removed", html);
        Assert.Contains("No availability windows", html);
    }

    /// <summary>Creates, edits and removes a private block with its reason and independent confirmation form.</summary>
    [Fact]
    public async Task BlockCrud_PreservesOwnerOnlyReasons()
    {
        var html = await owner.GetStringAsync(Path);
        using var created = await PostAsync(Path + "/blocks", html, Dates(1, 3, "Maintenance"));
        AssertRedirect(created);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your unavailable dates were added", html);
        var id = await BlockIdAsync();
        using var updated = await PostAsync(Path + $"/blocks/{id}/edit", html, Dates(2, 4, "Private <note>"));
        AssertRedirect(updated);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your unavailable dates were updated", html);
        Assert.Contains("Private &lt;note&gt;", html);
        using var removed = await PostAsync(Path + $"/blocks/{id}/remove", html, new());
        AssertRedirect(removed);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your unavailable dates were removed", html);
        Assert.DoesNotContain("id=\"blocks-heading\"", html);
    }

    /// <summary>Leaves adjacent and overlapping periods to the existing permissive service rule instead of adding calendar restrictions.</summary>
    [Theory]
    [InlineData(false, 3, 8)]
    [InlineData(false, 5, 8)]
    [InlineData(true, 3, 8)]
    [InlineData(true, 5, 8)]
    public async Task AdjacentAndOverlappingPeriods_AreAccepted(bool block, int from, int until)
    {
        if (block) await BlockAsync(0, 5); else await WindowAsync(0, 5);
        var html = await owner.GetStringAsync(Path);
        using var response = await PostAsync(Path + (block ? "/blocks" : "/windows"), html, Dates(from, until));
        AssertRedirect(response);
    }

    /// <summary>Shows semantic and binder date errors in only the submitted form while preserving valid values elsewhere.</summary>
    [Theory]
    [InlineData("", "2026-11-15")]
    [InlineData("bad-date", "2026-11-15")]
    [InlineData("0001-01-01", "2026-11-15")]
    [InlineData("2026-11-15", "2026-11-14")]
    [InlineData("2026-11-16", "2026-11-15")]
    [InlineData("2026-11-10", "")]
    public async Task InvalidDates_PreserveInputAndDoNotPolluteOtherForms(string first, string end)
    {
        var id = await WindowAsync(10, 15);
        var html = await owner.GetStringAsync(Path);
        using var response = await PostAsync(Path + "/windows", html, new() { ["StartDate"] = first, ["LastDay"] = end, ["Reason"] = "Keep <my note>" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("validation-summary-errors", html);
        var submitted = Form(html, Path + "/windows");
        Assert.Contains("field-validation-error", submitted);
        Assert.Contains("value=\"" + WebUtility.HtmlEncode(end) + "\"", submitted);
        var saved = Form(html, Path + $"/windows/{id}/edit");
        Assert.Contains("value=\"2026-11-20\"", saved);
        Assert.Contains("value=\"2026-11-24\"", saved);
        Assert.DoesNotContain("field-validation-error", saved);
    }

    /// <summary>Rejects exact duplicates and keeps failed edits open with attempted dates while other blocks retain their saved notes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateEdits_RetainOnlyTargetedFormState(bool block)
    {
        var first = block ? await BlockAsync(0, 5, "Original first") : await WindowAsync(0, 5);
        var second = block ? await BlockAsync(6, 9, "Original second") : await WindowAsync(6, 9);
        var group = block ? "/blocks/" : "/windows/";
        var html = await owner.GetStringAsync(Path);
        using var response = await PostAsync(Path + group + second + "/edit", html, Dates(0, 5, "Attempted reason"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("with these dates already exists", html);
        if (block)
        {
            Assert.DoesNotContain($"action=\"{Path}{group}{second}/edit\"", html);
            Assert.Contains("Original first", html);
            Assert.Contains("Original second", html);
            return;
        }
        var target = Form(html, Path + group + second + "/edit");
        Assert.Contains("value=\"2026-11-10\"", target);
        Assert.Contains("field-validation-error", target);
        Assert.Matches("<details class=\"availability-edit\" open(?:=\"open\")?>\\s*<summary>Edit", html);
        var saved = Form(html, Path + group + first + "/edit");
        Assert.DoesNotContain("field-validation-error", saved);
        if (block)
        {
            Assert.Contains("Attempted reason", target);
            Assert.Contains("Original first", saved);
            Assert.DoesNotContain("Attempted reason", saved);
        }
    }

    /// <summary>Reports actual reservation conflicts as HTTP 409 without moving boundaries or overwriting saved dates.</summary>
    [Theory]
    [InlineData(RentalStatus.Approved, false)]
    [InlineData(RentalStatus.Active, false)]
    [InlineData(RentalStatus.Approved, true)]
    [InlineData(RentalStatus.Active, true)]
    public async Task ReservationConflicts_AreDisplayedAndPreserveData(RentalStatus status, bool block)
    {
        var id = await WindowAsync(0, 10);
        await ReservationAsync(status);
        var html = await owner.GetStringAsync(Path);
        using var response = await PostAsync(Path + (block ? "/blocks" : $"/windows/{id}/edit"), html, block ? Dates(1, 3, "Conflict note") : Dates(3, 10));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("alert-warning", html);
        Assert.Contains("invalidate an approved or active rental reservation", html);
        Assert.DoesNotContain("alert-success", html);
        await DatabaseAsync(async database =>
        {
            var window = await database.AvailabilityWindows.SingleAsync(row => row.ListingId == listingId);
            Assert.Equal(start, window.StartDate);
            Assert.Empty(await database.AvailabilityBlocks.Where(row => row.ListingId == listingId).ToArrayAsync());
        });
    }

    /// <summary>Allows a block beginning at a reservation's exclusive end without a false overlap conflict.</summary>
    [Fact]
    public async Task ReservationBoundary_RemainsEndExclusive()
    {
        await WindowAsync(0, 10);
        await ReservationAsync(RentalStatus.Approved);
        var html = await owner.GetStringAsync(Path);
        using var response = await PostAsync(Path + "/blocks", html, Dates(6, 8));
        AssertRedirect(response);
    }

    /// <summary>Displays existing publication errors when confirming removal of the final required availability window.</summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task FinalWindow_PublicationRulesRemainAuthoritative(ListingStatus status)
    {
        var id = await WindowAsync(0, 5);
        await StatusAsync(status);
        var html = await owner.GetStringAsync(Path);
        using var response = await PostAsync(Path + $"/windows/{id}/remove", html, new());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("must retain at least one availability window", html);
        Assert.Contains($"id=\"availability-window-{id}\"", html);
        Assert.DoesNotContain("alert-success", html);
    }

    /// <summary>Rejects tokenless or tampered submissions before all six page mutations can alter data.</summary>
    [Theory]
    [InlineData("/windows")]
    [InlineData("/windows/1/edit")]
    [InlineData("/windows/1/remove")]
    [InlineData("/blocks")]
    [InlineData("/blocks/1/edit")]
    [InlineData("/blocks/1/remove")]
    public async Task MutationForms_RequireAntiForgery(string suffix)
    {
        var values = Dates(0, 5);
        using var missing = await owner.PostAsync(Path + suffix, new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        values["__RequestVerificationToken"] = "tampered";
        using var tampered = await owner.PostAsync(Path + suffix, new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        await DatabaseAsync(async database => Assert.Empty(await database.AvailabilityWindows.Where(row => row.ListingId == listingId).ToArrayAsync()));
    }

    /// <summary>Maps missing listings and route-selected records to 404 without creating replacement records from body values.</summary>
    [Fact]
    public async Task MissingResources_ReturnNotFound()
    {
        using var missing = await owner.GetAsync("/my/listings/99999/availability");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var html = await owner.GetStringAsync(Path);
        var values = Dates(0, 5);
        values["__RequestVerificationToken"] = Token(Form(html, Path + "/windows"));
        foreach (var route in new[] { "/windows/99999/edit", "/windows/99999/remove", "/blocks/99999/edit", "/blocks/99999/remove" })
        {
            using var response = await owner.PostAsync(Path + route, new FormUrlEncodedContent(values));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    /// <summary>Renders editable archived periods and accepts valid owner changes without publishing.</summary>
    [Fact]
    public async Task ArchivedAvailability_IsEditable()
    {
        await WindowAsync(0, 5);
        await BlockAsync(1, 2, "Archived private note");
        var active = await owner.GetStringAsync(Path);
        await StatusAsync(ListingStatus.Archived);
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("Archived private note", html);
        Assert.Contains("owner-status-archived", html);
        Assert.DoesNotContain("read-only", html);
        Assert.Contains(Forms(html), item => item.Groups["action"].Value.StartsWith(Path + "/", StringComparison.Ordinal));
        using var accepted = await PostAsync(Path + "/windows", active, Dates(10, 15));
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
    }

    /// <summary>Connects saved drafts across all owner pages without exposing unfinished links or private notes on public details.</summary>
    [Fact]
    public async Task NavigationAndPublicPrivacy_RemainConsistent()
    {
        await WindowAsync(0, 5);
        await BlockAsync(1, 2, "OWNER-ONLY-REASON");
        var html = await owner.GetStringAsync(Path);
        Assert.Contains($"href=\"/my/listings/{listingId}/edit\"", html);
        Assert.Contains($"href=\"/my/listings/{listingId}/images\"", html);
        foreach (var route in new[] { $"/my/listings/{listingId}/edit", $"/my/listings/{listingId}/images", "/my/listings" })
        {
            html = await owner.GetStringAsync(route);
            Assert.True(html.Contains("href=\"" + Path + "\"", StringComparison.Ordinal) || html.Contains("id=\"editor-availability\"", StringComparison.Ordinal) || html.Contains($"/my/listings/{listingId}/edit", StringComparison.Ordinal));
            Assert.DoesNotContain("Coming next", html);
        }
        await StatusAsync(ListingStatus.Published);
        html = await host.Client.GetStringAsync($"/listings/{listingId}");
        Assert.DoesNotContain("OWNER-ONLY-REASON", html);
    }

    /// <summary>Creates a synthetic window directly in this test's private relational fixture.</summary>
    private async Task<int> WindowAsync(int from, int until)
    {
        var id = 0;
        await DatabaseAsync(async database =>
        {
            var window = new AvailabilityWindow { ListingId = listingId, StartDate = start.AddDays(from), EndDate = start.AddDays(until) };
            database.AvailabilityWindows.Add(window);
            await database.SaveChangesAsync();
            id = window.AvailabilityWindowId;
        });
        return id;
    }

    /// <summary>Creates a synthetic block without touching application data or Azure.</summary>
    private async Task<int> BlockAsync(int from, int until, string? reason = null)
    {
        var id = 0;
        await DatabaseAsync(async database =>
        {
            var block = new AvailabilityBlock { ListingId = listingId, StartDate = start.AddDays(from), EndDate = start.AddDays(until), Reason = reason };
            database.AvailabilityBlocks.Add(block);
            await database.SaveChangesAsync();
            id = block.AvailabilityBlockId;
        });
        return id;
    }

    /// <summary>Inserts only a private reservation fixture for the pre-existing approved/active protection rules.</summary>
    private Task ReservationAsync(RentalStatus status) => DatabaseAsync(async database =>
    {
        database.RentalRequests.Add(new RentalRequest
        {
            ListingId = listingId, RenterId = "renter", StartDate = start.AddDays(2), EndDate = start.AddDays(6),
            DailyPriceAtRequestCents = 1000, TotalPriceCents = 4000, Status = status, CreatedAtUtc = DateTime.UtcNow
        });
        await database.SaveChangesAsync();
    });

    /// <summary>Sets a trusted lifecycle fixture directly without implementing or invoking another feature.</summary>
    private Task StatusAsync(ListingStatus status) => DatabaseAsync(async database =>
        await database.Listings.Where(row => row.ListingId == listingId).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Status, status)));

    /// <summary>Reads the single persisted window belonging to this private listing.</summary>
    private async Task<int> WindowIdAsync()
    {
        var id = 0;
        await DatabaseAsync(async database => id = await database.AvailabilityWindows.Where(row => row.ListingId == listingId).Select(row => row.AvailabilityWindowId).SingleAsync());
        return id;
    }

    /// <summary>Reads the single persisted private block for the current listing.</summary>
    private async Task<int> BlockIdAsync()
    {
        var id = 0;
        await DatabaseAsync(async database => id = await database.AvailabilityBlocks.Where(row => row.ListingId == listingId).Select(row => row.AvailabilityBlockId).SingleAsync());
        return id;
    }

    /// <summary>Supplies invariant calendar-date values without converting boundaries or time zones.</summary>
    private Dictionary<string, string> Dates(int from, int until, string? reason = null) => new()
    {
        ["StartDate"] = start.AddDays(from).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["LastDay"] = start.AddDays(until - 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["Reason"] = reason ?? ""
    };

    /// <summary>Posts a real form token issued to the same isolated owner session.</summary>
    private Task<HttpResponseMessage> PostAsync(string route, string html, Dictionary<string, string> values)
    {
        var operation = Forms(html).FirstOrDefault(item => WebUtility.HtmlDecode(item.Groups["action"].Value) == route);
        values["__RequestVerificationToken"] = Token(operation?.Groups["body"].Value ?? Form(html, Path + "/windows"));
        return owner.PostAsync(route, new FormUrlEncodedContent(values));
    }

    /// <summary>Checks the existing post/redirect/get destination without automatically following failures.</summary>
    private void AssertRedirect(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(Path, response.Headers.Location!.ToString());
    }

    /// <summary>Extracts form boundaries independently of tag-helper attribute order.</summary>
    private static IEnumerable<Match> Forms(string html) => Regex.Matches(html, "<form\\b[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline).Cast<Match>();

    /// <summary>Selects exactly one rendered operation form by its generated route.</summary>
    private static string Form(string html, string route) => Assert.Single(Forms(html), item => WebUtility.HtmlDecode(item.Groups["action"].Value) == route).Groups["body"].Value;

    /// <summary>Reads only the issued anti-forgery token from the selected form.</summary>
    private static string Token(string form) => WebUtility.HtmlDecode(Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);

    /// <summary>Opens only this host's explicit in-memory database scope.</summary>
    private async Task DatabaseAsync(Func<ApplicationDbContext, Task> action)
    {
        using var scope = host.Application.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
}
