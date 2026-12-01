using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises the unified workflow through real MVC, private SQLite, and a fully substituted Blob SDK.</summary>
public sealed class ListingEditorTests : IAsyncLifetime
{
    private PublicPagesHost host = null!;
    private HttpClient owner = null!;
    private readonly ImageMvcBlobContainer blobs = new();
    private string csrf = null!;
    private bool uncertainCreation;
    private int creationAttempts;

    /// <summary>Starts only isolated infrastructure with production services, ephemeral keys and no production startup.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            var options = Options.Create(new BlobImageStorageOptions());
            services.AddSingleton<IOptions<BlobImageStorageOptions>>(options);
            services.AddSingleton<IBlobImageStorageService>(new AzureBlobImageStorageService(blobs, options));
            services.AddScoped<IListingImageService, ListingImageService>();
            services.AddScoped<ListingService>();
            services.AddScoped<IListingService>(provider => uncertainCreation
                ? new AmbiguousCreateStub(provider.GetRequiredService<ListingService>(), () => creationAttempts++)
                : provider.GetRequiredService<ListingService>());
        } };
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        owner.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var html = await owner.GetStringAsync("/my/listings/create");
        csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        Assert.NotEmpty(csrf);
    }

    /// <summary>Releases the private browser, SQLite database and fake storage.</summary>
    public async Task DisposeAsync() { owner.Dispose(); await host.DisposeAsync(); }

    /// <summary>Opening Create and editor metadata creates no empty listings and exposes only private presentation data.</summary>
    [Fact]
    public async Task OpeningCreate_DoesNotCreateDrafts()
    {
        var before = await ListingCountAsync();
        var html = await owner.GetStringAsync("/my/listings/create");
        Assert.Contains("data-editor-upload", html);
        Assert.Contains("data-editor-period", html);
        Assert.Contains("Browse Card Preview", html);
        Assert.Contains("Listing Details Preview", html);
        Assert.Contains("Upload Listing", html);
        Assert.DoesNotContain("Save draft at any stage", html);
        Assert.DoesNotContain("Give your item a clear, descriptive name", html);
        var opened = await OpenAsync();
        Assert.Null(opened["state"]!["listingId"]);
        Assert.Equal(before, await ListingCountAsync());
        Assert.DoesNotContain("private-email", opened.ToJsonString());
    }

    /// <summary>Repeated and concurrent saves on one editor receipt allocate exactly one unfinished draft.</summary>
    [Fact]
    public async Task IntentionalSaves_AvoidDuplicateDraftsAndResumeLostResponses()
    {
        var before = await ListingCountAsync();
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        var responses = await Task.WhenAll(PostAsync($"/my/listings/editor/{token}/save", new() { ["Title"] = "Camera" }), PostAsync($"/my/listings/editor/{token}/save", new() { ["Title"] = "Camera" }));
        Assert.Equal(responses[0]["state"]!["listingId"]!.GetValue<int>(), responses[1]["state"]!["listingId"]!.GetValue<int>());
        Assert.Equal(before + 1, await ListingCountAsync());
        var resumed = await OpenAsync(token: token);
        Assert.Equal("Camera", resumed["state"]!["fields"]!["title"]!.GetValue<string>());
        Assert.Equal("Draft", resumed["state"]!["status"]!.GetValue<string>());
    }

    /// <summary>Expired receipts fail closed instead of silently creating a second listing.</summary>
    [Fact]
    public async Task ExpiredEditor_DoesNotAllocateAnotherDraft()
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        await PostAsync($"/my/listings/editor/{token}/save", new() { ["Title"] = "Saved draft" });
        var before = await ListingCountAsync();
        host.Application.Services.GetRequiredService<IMemoryCache>().Remove("listing-editor:" + token);
        var failure = await PostAsync($"/my/listings/editor/{token}/save", new() { ["Title"] = "Retry" }, 409);
        Assert.Contains("expired", failure.ToJsonString());
        Assert.Equal(before, await ListingCountAsync());
    }

    /// <summary>
    /// Renews only metadata after a stale receipt and preserves every existing saved draft.
    /// </summary>
    /// <returns>A task representing read-only recovery verification.</returns>
    [Fact]
    public async Task ExpiredMetadata_FreshOpeningDoesNotCreateOrOverwriteDrafts()
    {
        var (token, id) = await DraftAsync();
        var before = await ListingCountAsync();
        host.Application.Services.GetRequiredService<IMemoryCache>().Remove("listing-editor:" + token);
        using var expired = await owner.GetAsync("/my/listings/editor/session?token=" + token);
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        var fresh = await OpenAsync();
        Assert.Null(fresh["state"]!["listingId"]);
        Assert.NotEqual(token, fresh["state"]!["token"]!.GetValue<string>());
        Assert.Equal(before, await ListingCountAsync());
        var saved = await OpenAsync(id: id);
        Assert.Equal(id, saved["state"]!["listingId"]!.GetValue<int>());
    }

    /// <summary>Rejects another account's listing or editor token using real ownership checks and server-side receipts.</summary>
    [Fact]
    public async Task EditorReceipts_AreBoundToTheirAuthenticatedOwner()
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        await DatabaseAsync(async db => { db.Users.Add(new ApplicationUser { Id = "different-owner", DisplayName = "Other owner" }); await db.SaveChangesAsync(); });
        using var scope = host.Application.Services.CreateScope();
        var editor = scope.ServiceProvider.GetRequiredService<ListingEditorService>();
        var other = OwnerMvcTestContext.Principal("different-owner");
        Assert.Equal(ListingServiceStatus.Forbidden, (await editor.OpenAsync(other, 1, null)).Status);
        Assert.Equal(ListingServiceStatus.Conflict, (await editor.SaveAsync(token, other, new ListingUpdate())).Status);
        Assert.Equal(7, await ListingCountAsync());
    }

    /// <summary>An ambiguous committed first save is never repeated, even when no listing ID reached the client.</summary>
    [Fact]
    public async Task AmbiguousInitialCommit_BlocksCreationRetries()
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        var before = await ListingCountAsync();
        uncertainCreation = true;
        var first = await PostAsync($"/my/listings/editor/{token}/save", new() { ["Title"] = "Committed before disconnect" }, 409);
        Assert.Equal("ReconciliationRequired", first["status"]!.GetValue<string>());
        await PostAsync($"/my/listings/editor/{token}/save", new() { ["Title"] = "Retry" }, 409);
        Assert.Equal(1, creationAttempts);
        Assert.Equal(before + 1, await ListingCountAsync());
    }

    /// <summary>Allows inline photo and availability operations after internal creation without requiring a separate Edit visit.</summary>
    [Fact]
    public async Task InlineTools_UseExistingServicesAndSafeJson()
    {
        var (token, id) = await DraftAsync();
        using var upload = new MultipartFormDataContent();
        upload.Add(new StringContent(csrf), "__RequestVerificationToken");
        upload.Add(new StringContent("Camera <photo>"), "AltText");
        var bytes = new ByteArrayContent(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a });
        bytes.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        upload.Add(bytes, "File", "camera.png");
        using var response = await owner.PostAsync($"/my/listings/{id}/images/upload", upload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Success", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["status"]!.GetValue<string>());
        await PostAsync($"/my/listings/{id}/availability/windows", new() { ["StartDate"] = "2027-01-01", ["LastDay"] = "2027-01-31" }, 400);
        await PostAsync($"/my/listings/{id}/availability/blocks", new() { ["StartDate"] = "2027-01-10", ["LastDay"] = "2027-01-11", ["Reason"] = "Owner only" });
        var state = (await OpenAsync(token: token))["state"]!;
        Assert.Single(state["images"]!.AsArray());
        Assert.Single(state["windows"]!.AsArray());
        Assert.Equal("Jan 1, 2027 – Jan 31, 2027", state["windows"]![0]!["displayRange"]!.GetValue<string>());
        Assert.DoesNotContain("BlobName", state.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ContainerName", state.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-email", state.ToJsonString());
        Assert.Single(blobs.Blobs);
    }

    /// <summary>Preserves earlier uploads across a rejected file and persists a complete reordered set without changing primary.</summary>
    [Fact]
    public async Task SequentialImageEndpoints_PreservePartialSuccessAndPrimaryAfterReordering()
    {
        var (token, id) = await DraftAsync();
        await UploadFileAsync(id, "first.png", true, HttpStatusCode.OK);
        await UploadFileAsync(id, "invalid.png", false, HttpStatusCode.BadRequest);
        await UploadFileAsync(id, "second.png", true, HttpStatusCode.OK);
        await UploadFileAsync(id, "third.png", true, HttpStatusCode.OK);
        var images = (await OpenAsync(token: token))["state"]!["images"]!.AsArray();
        Assert.Equal(3, images.Count);
        var ids = images.Select(image => image!["id"]!.GetValue<int>()).ToArray();
        await PostAsync($"/my/listings/{id}/images/{ids[1]}/primary", new());
        using var order = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", csrf),
            new("ImageIds", ids[2].ToString()), new("ImageIds", ids[0].ToString()), new("ImageIds", ids[1].ToString())
        });
        using var response = await owner.PostAsync($"/my/listings/{id}/images/order", order);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var persisted = (await OpenAsync(id: id))["state"]!["images"]!.AsArray();
        Assert.Equal(new[] { ids[2], ids[0], ids[1] }, persisted.Select(image => image!["id"]!.GetValue<int>()));
        Assert.Equal(ids[1], Assert.Single(persisted, image => image!["isPrimary"]!.GetValue<bool>())!["id"]!.GetValue<int>());
        Assert.Equal(3, blobs.Blobs.Count);
        var html = await owner.GetStringAsync($"/my/listings/{id}/edit");
        Assert.Contains("multiple", html);
        Assert.Contains("data-upload-drop", html);
        Assert.Contains("data-editor-photos", html);
        Assert.DoesNotContain("data-upload-queue", html);
        Assert.DoesNotContain("data-order-handle", html);
        Assert.Contains("data-order-surface", html);
        Assert.Contains("data-photo-action=\"up\"", html);
        Assert.Contains("listing-upload-queue.js", html);
    }

    /// <summary>Posts one synthetic image through the actual validation, compensation and metadata services.</summary>
    private async Task UploadFileAsync(int id, string name, bool valid, HttpStatusCode expected)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(csrf), "__RequestVerificationToken");
        var bytes = new ByteArrayContent(valid ? new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a } : new byte[] { 1, 2, 3 });
        bytes.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        content.Add(bytes, "File", name);
        using var response = await owner.PostAsync($"/my/listings/{id}/images/upload", content);
        Assert.Equal(expected, response.StatusCode);
        var result = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("BlobName", result, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Shows authoritative missing requirements without publishing incomplete data or issuing a confirmation nonce.</summary>
    [Fact]
    public async Task IncompleteReview_CannotPublish()
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        var review = await PostAsync($"/my/listings/editor/{token}/review", new() { ["Title"] = "Only a title" });
        Assert.Null(review["review"]!["nonce"]);
        Assert.Contains("Images", review.ToJsonString());
        Assert.DoesNotContain("AvailabilityWindows", review["review"]!["errors"]!.ToJsonString());
        await PostAsync($"/my/listings/editor/{token}/confirm", new() { ["nonce"] = "unreviewed" }, 409);
        Assert.Equal("Draft", (await OpenAsync(token: token))["state"]!["status"]!.GetValue<string>());
    }

    /// <summary>Reviews unsaved changes without overwriting an existing listing, then publishes only the confirmed server snapshot.</summary>
    [Theory]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Archived)]
    public async Task ReviewAndConfirm_PreserveActualFieldsAndRequireConfirmation(ListingStatus originalStatus)
    {
        var (token, id) = await DraftAsync();
        await CompleteAsync(id);
        await DatabaseAsync(async db => await db.Listings.Where(item => item.ListingId == id).ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, originalStatus)));
        await PostAsync($"/my/listings/editor/{token}/confirm", new() { ["nonce"] = "unreviewed" }, 409);
        var proposed = CompleteFields();
        proposed["Title"] = "Reviewed <title>";
        var result = await PostAsync($"/my/listings/editor/{token}/review", proposed);
        var review = result["review"]!;
        var nonce = review["nonce"]!.GetValue<string>();
        Assert.Equal("Reviewed <title>", review["state"]!["fields"]!["title"]!.GetValue<string>());
        await DatabaseAsync(async db => Assert.Equal("Camera", (await db.Listings.SingleAsync(item => item.ListingId == id)).Title));
        await PostAsync($"/my/listings/editor/{token}/confirm", new() { ["nonce"] = nonce });
        await DatabaseAsync(async db =>
        {
            var listing = await db.Listings.SingleAsync(item => item.ListingId == id);
            Assert.Equal("Reviewed <title>", listing.Title);
            Assert.Equal(ListingStatus.Published, listing.Status);
            Assert.Equal(2599, listing.DailyPriceCents);
        });
        await PostAsync($"/my/listings/editor/{token}/confirm", new() { ["nonce"] = nonce });
        Assert.Equal(8, await ListingCountAsync());
        var publicPage = await host.Client.GetStringAsync($"/listings/{id}");
        Assert.Contains("Reviewed &lt;title&gt;", publicPage);
        Assert.DoesNotContain("Owner only", publicPage);
    }

    /// <summary>Invalidates a review when another operation changes photos, dates or saved fields.</summary>
    [Fact]
    public async Task StaleReview_RequiresAnotherReview()
    {
        var (token, id) = await DraftAsync();
        await CompleteAsync(id);
        var review = (await PostAsync($"/my/listings/editor/{token}/review", CompleteFields()))["review"]!;
        await PostAsync($"/my/listings/{id}/availability/blocks", new() { ["StartDate"] = "2027-01-05", ["LastDay"] = "2027-01-05" });
        var rejected = await PostAsync($"/my/listings/editor/{token}/confirm", new() { ["nonce"] = review["nonce"]!.GetValue<string>() }, 409);
        Assert.Contains("changed", rejected.ToJsonString());
        Assert.Equal("Draft", (await OpenAsync(token: token))["state"]!["status"]!.GetValue<string>());
    }

    /// <summary>Preserves fractional-cent validation and ignores submitted ownership or status.</summary>
    [Fact]
    public async Task InvalidFieldsAndOverposting_KeepExistingContracts()
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        var before = await ListingCountAsync();
        await PostAsync($"/my/listings/editor/{token}/save", new() { ["DailyPriceCad"] = "1.001" }, 400);
        Assert.Equal(before, await ListingCountAsync());
        var input = CompleteFields();
        input["OwnerId"] = "renter";
        input["Status"] = "Published";
        input["ListingId"] = "1";
        var saved = await PostAsync($"/my/listings/editor/{token}/save", input);
        var id = saved["state"]!["listingId"]!.GetValue<int>();
        await DatabaseAsync(async db =>
        {
            var listing = await db.Listings.SingleAsync(item => item.ListingId == id);
            Assert.Equal("test-owner", listing.OwnerId);
            Assert.Equal(ListingStatus.Draft, listing.Status);
        });
    }

    /// <summary>Requires authentication, ownership and genuine anti-forgery tokens on every new editor mutation.</summary>
    [Theory]
    [InlineData("save")]
    [InlineData("review")]
    [InlineData("confirm")]
    public async Task EditorSecurity_RejectsUnauthorizedAndTokenlessWrites(string operation)
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = owner.BaseAddress };
        using var denied = await anonymous.GetAsync("/my/listings/editor/session");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        using var missing = await owner.PostAsync($"/my/listings/editor/{token}/{operation}", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        var before = await ListingCountAsync();
        await PostAsync($"/my/listings/editor/{Guid.NewGuid():N}/{operation}", new() { ["nonce"] = "foreign" }, 409);
        Assert.Equal(before, await ListingCountAsync());
    }

    /// <summary>Routes the old publish shortcut through actual review rather than immediately changing status.</summary>
    [Fact]
    public async Task LegacyPublicationShortcut_OpensReviewOnly()
    {
        var (_, id) = await DraftAsync();
        await CompleteAsync(id);
        using var response = await owner.PostAsync($"/my/listings/{id}/publish", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = csrf }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/my/listings/{id}/review", response.Headers.Location!.ToString());
        var html = await owner.GetStringAsync(response.Headers.Location);
        Assert.Contains("Confirm &amp; publish", html);
        Assert.Contains($"/listings/{id}/images/", html);
        await DatabaseAsync(async db => Assert.Equal(ListingStatus.Draft, (await db.Listings.SingleAsync(item => item.ListingId == id)).Status));
    }

    /// <summary>Returns a new owner-bound receipt without allocating a draft.</summary>
    private async Task<JsonNode> OpenAsync(int? id = null, string? token = null)
    {
        var query = id.HasValue ? "listingId=" + id : token is null ? "" : "token=" + token;
        return JsonNode.Parse(await owner.GetStringAsync("/my/listings/editor/session?" + query))!;
    }

    /// <summary>Performs the internal save used by inline tools, without navigating to another page.</summary>
    private async Task<(string Token, int Id)> DraftAsync()
    {
        var token = (await OpenAsync())["state"]!["token"]!.GetValue<string>();
        var result = await PostAsync($"/my/listings/editor/{token}/save", CompleteFields());
        return (token, result["state"]!["listingId"]!.GetValue<int>());
    }

    /// <summary>Supplies realistic scalar values using the existing narrow CAD form contract.</summary>
    private static Dictionary<string, string> CompleteFields() => new() { ["Title"] = "Camera", ["Description"] = "Camera and lens", ["Category"] = "Cameras", ["Condition"] = "Good", ["DailyPriceCad"] = "25.99", ["PickupArea"] = "Vancouver" };

    /// <summary>Supplies existing valid metadata and availability only in this private fixture.</summary>
    private Task CompleteAsync(int id) => DatabaseAsync(async db =>
    {
        db.ListingImages.Add(new ListingImage { ListingId = id, ContainerName = "test-container", BlobName = "test.png", ContentType = "image/png", SizeBytes = 8, IsPrimary = true, CreatedAtUtc = DateTime.UtcNow });
        if (!await db.AvailabilityWindows.AnyAsync(window => window.ListingId == id))
            db.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = id, StartDate = new(2027, 1, 1), EndDate = new(2027, 2, 1) });
        await db.SaveChangesAsync();
    });

    /// <summary>Posts issued tokens and checks real HTTP outcomes without following redirects.</summary>
    private async Task<JsonNode> PostAsync(string route, Dictionary<string, string> input, int code = 200)
    {
        if (route.EndsWith("/save") || route.EndsWith("/review"))
        {
            input.TryAdd("DateRanges[0].StartDate", "2027-01-01");
            input.TryAdd("DateRanges[0].LastDay", "2027-01-31");
        }
        input["__RequestVerificationToken"] = csrf;
        using var response = await owner.PostAsync(route, new FormUrlEncodedContent(input));
        Assert.Equal(code, (int)response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    /// <summary>Counts private fixture listings to detect accidental or duplicate creation.</summary>
    private async Task<int> ListingCountAsync()
    {
        var count = 0;
        await DatabaseAsync(async db => count = await db.Listings.CountAsync());
        return count;
    }

    /// <summary>Uses only the explicit private database registered by PublicPagesHost.</summary>
    private async Task DatabaseAsync(Func<ApplicationDbContext, Task> action)
    {
        using var scope = host.Application.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
}

/// <summary>Simulates a lost response after a successful first commit without accessing external infrastructure.</summary>
internal sealed class AmbiguousCreateStub(IListingService actual, Action attempted) : PublicListingServiceStub
{
    /// <summary>Commits one real private draft before raising an ambiguous persistence error.</summary>
    public override async Task<ListingServiceResult<Listing>> CreateDraftAsync(ClaimsPrincipal? user, ListingUpdate? details, CancellationToken cancellationToken = default)
    {
        attempted();
        await actual.CreateDraftAsync(user, details, cancellationToken);
        throw new InvalidOperationException("Simulated lost commit acknowledgement.");
    }
}
