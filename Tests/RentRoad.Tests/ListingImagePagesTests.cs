using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises compiled image-management views and actual image services using private SQLite and a fully substituted Azure SDK.</summary>
public sealed class ListingImagePagesTests : IAsyncLifetime
{
    private readonly ImageMvcBlobContainer container = new();
    private PublicPagesHost host = null!;
    private HttpClient owner = null!;
    private int listingId;
    private ListingImageServiceStub? imageOverride;
    private string Path => $"/my/listings/{listingId}/images";

    /// <summary>Starts isolated MVC, real storage validation and private browser cookies without application secrets or Azure clients.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            var settings = new BlobImageStorageOptions { MaxImageSizeBytes = 8 * 1024 * 1024 };
            services.AddSingleton<IOptions<BlobImageStorageOptions>>(Options.Create(settings));
            services.AddSingleton<IBlobImageStorageService>(new AzureBlobImageStorageService(container, Options.Create(settings)));
            services.AddScoped<ListingImageService>();
            services.AddScoped<IListingImageService>(provider => (IListingImageService?)imageOverride ?? provider.GetRequiredService<ListingImageService>());
        } };
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        await WithDatabaseAsync(async database =>
        {
            var listing = new Listing { OwnerId = "test-owner", Title = "Camera <kit>", DailyPriceCents = 1000, Description = "Camera with a lens", Category = ListingCategory.Cameras, Condition = ItemCondition.Good, PickupArea = "Vancouver", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
            database.Listings.Add(listing);
            await database.SaveChangesAsync();
            listingId = listing.ListingId;
        });
    }

    /// <summary>Releases only the isolated client, ephemeral security keys and private database.</summary>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
    }

    /// <summary>Requires authentication and rejects access to another owner's listing without exposing its title or images.</summary>
    [Fact]
    public async Task Management_EnforcesAuthenticationAndOwnerAuthorization()
    {
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = owner.BaseAddress };
        using var denied = await anonymous.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Identity/Account/Login", denied.Headers.Location!.ToString());
        await WithDatabaseAsync(async database =>
        {
            database.Users.Add(new ApplicationUser { Id = "other-owner", DisplayName = "Other" });
            var listing = new Listing { OwnerId = "other-owner", Title = "Secret other listing", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
            database.Listings.Add(listing);
            await database.SaveChangesAsync();
            listingId = listing.ListingId;
        });
        using var forbidden = await owner.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Redirect, forbidden.StatusCode);
        Assert.Contains("/Identity/Account/AccessDenied", forbidden.Headers.Location!.ToString());
        Assert.DoesNotContain("Secret other listing", await forbidden.Content.ReadAsStringAsync());
    }

    /// <summary>Renders title, draft status, actual configured limit, multipart upload fields and working Edit/Images navigation.</summary>
    [Fact]
    public async Task EmptyManagement_RendersUploadConfigurationAndNavigation()
    {
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("Camera &lt;kit&gt;", html);
        Assert.Contains("owner-status-draft", html);
        Assert.Contains("up to 8 MiB", html);
        Assert.Contains("JPEG, PNG or WebP", html);
        Assert.Contains("multipart/form-data", html);
        var form = Form(html, Path + "/upload");
        Assert.Contains("name=\"File\"", form);
        Assert.Contains("name=\"AltText\"", form);
        Assert.Contains("__RequestVerificationToken", form);
        Assert.Contains("Give your listing its first photo", html);
        Assert.Contains($"href=\"/my/listings/{listingId}/edit\"", html);
        foreach (var field in new[] { "OwnerId", "BlobName", "ContainerName", "Status" }) Assert.DoesNotContain("name=\"" + field + "\"", form);
        var edit = await owner.GetStringAsync($"/my/listings/{listingId}/edit");
        Assert.Contains("id=\"editor-photos\"", edit);
        Assert.Contains("data-editor-upload", edit);
        Assert.Contains("data-editor-period", edit);
        Assert.DoesNotContain("Image upload and management will be available", edit);
        Assert.Contains("id=\"editor-availability\"", edit);
    }

    /// <summary>Uploads actual multipart bytes through the real storage validator, follows PRG and renders safe image/primary metadata.</summary>
    [Fact]
    public async Task Upload_RendersSecureImagesAndSuccessFeedback()
    {
        await UploadAsync();
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("Your image was uploaded", html);
        Assert.Contains("Primary image", html);
        Assert.Contains("camera.png", html);
        Assert.Contains("data-listing-image", html);
        Assert.Contains("data-image-fallback", html);
        Assert.Contains("listing-images.js", html);
        Assert.Contains("listing-image-management.js", html);
        Assert.Contains("<details class=\"owner-archive image-delete-confirmation\">", html);
        Assert.Contains("Confirm delete", html);
        Assert.DoesNotContain("storage.invalid", html);
        Assert.DoesNotContain("BlobName", html);
        Assert.DoesNotContain("ContainerName", html);
        var id = await FirstImageAsync();
        Assert.Contains($"src=\"/listings/{listingId}/images/{id}\"", html);
        using var downloaded = await owner.GetAsync($"/listings/{listingId}/images/{id}");
        Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
        Assert.Equal(Png(), await downloaded.Content.ReadAsByteArrayAsync());
        using var anonymousImage = await host.Client.GetAsync($"/listings/{listingId}/images/{id}");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousImage.StatusCode);
    }

    /// <summary>Shows field-level upload validation and retains alt text without accepting invalid bytes or losing the configured limit.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-type")]
    [InlineData("wrong-bytes")]
    public async Task Upload_RejectsInvalidFilesWithRenderedErrors(string scenario)
    {
        var html = await owner.GetStringAsync(Path);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(Token(Form(html, Path + "/upload"))), "__RequestVerificationToken");
        form.Add(new StringContent("Retain <description>"), "AltText");
        if (scenario != "missing")
        {
            var file = new ByteArrayContent(scenario == "wrong-bytes" ? "not an image"u8.ToArray() : Png());
            file.Headers.ContentType = new MediaTypeHeaderValue(scenario == "wrong-type" ? "image/gif" : "image/png");
            form.Add(file, "File", "camera.png");
        }
        using var response = await owner.PostAsync(Path + "/upload", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("data-valmsg-for=\"File\"", html);
        Assert.Contains("field-validation-error", html);
        Assert.Contains("Retain &lt;description&gt;", html);
        Assert.Contains("up to 8 MiB", html);
        Assert.Empty(container.Blobs);
    }

    /// <summary>Selects a different primary, posts the full server-rendered move order, and deletes through an independently protected confirmation form.</summary>
    [Fact]
    public async Task PrimaryOrderingAndDelete_UseExistingFormsAndPersistChanges()
    {
        await UploadAsync();
        await UploadAsync();
        var ids = await ImageIdsAsync();
        var html = await owner.GetStringAsync(Path);
        using var primary = await PostAsync(Path + $"/{ids[1]}/primary", Form(html, Path + $"/{ids[1]}/primary"), new());
        Assert.Equal(HttpStatusCode.Redirect, primary.StatusCode);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your primary image has been updated", html);
        Assert.DoesNotContain($"action=\"{Path}/{ids[1]}/primary\"", html);
        var orderForm = Forms(html).First(form => form.Groups["action"].Value == Path + "/order").Groups["body"].Value;
        var ordered = Regex.Matches(orderForm, "name=\"ImageIds\" value=\"([0-9]+)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(ids.Reverse().Select(id => id.ToString()), ordered);
        var values = ordered.Select(id => new KeyValuePair<string, string>("ImageIds", id)).ToList();
        values.Add(new("__RequestVerificationToken", Token(orderForm)));
        using var moved = await owner.PostAsync(Path + "/order", new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.Redirect, moved.StatusCode);
        Assert.Equal(ids.Reverse(), await ImageIdsAsync());
        html = await owner.GetStringAsync(Path);
        Assert.Contains("Your image display order has been saved", html);
        using var deleted = await PostAsync(Path + $"/{ids[1]}/delete", Form(html, Path + $"/{ids[1]}/delete"), new());
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        html = await owner.GetStringAsync(Path);
        Assert.Contains("The image was removed from your listing and storage", html);
        Assert.Single(container.Blobs);
        await WithDatabaseAsync(async database => Assert.True((await database.ListingImages.AsNoTracking().SingleAsync(image => image.ListingId == listingId)).IsPrimary));
    }

    /// <summary>Rejects stale or duplicate orders and regenerates usable controls from refreshed server metadata.</summary>
    [Fact]
    public async Task InvalidOrder_ShowsErrorsWithoutReusingSubmittedIds()
    {
        await UploadAsync();
        await UploadAsync();
        var ids = await ImageIdsAsync();
        var html = await owner.GetStringAsync(Path);
        var form = Forms(html).First(item => item.Groups["action"].Value == Path + "/order").Groups["body"].Value;
        var values = new[] { new KeyValuePair<string, string>("ImageIds", ids[0].ToString()), new("ImageIds", ids[0].ToString()), new("__RequestVerificationToken", Token(form)) };
        using var response = await owner.PostAsync(Path + "/order", new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Supply every current image ID", html);
        Assert.Contains("data-valmsg-for=\"ImageIds\"", html);
        Assert.Equal(ids, await ImageIdsAsync());
        var refreshed = Forms(html).First(item => item.Groups["action"].Value == Path + "/order").Groups["body"].Value;
        Assert.Contains("name=\"ImageIds\" value=\"" + ids[1] + "\"", refreshed);
    }

    /// <summary>Hides invalid final-image deletion in the UI while the service independently rejects a forged request for live listing states.</summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Unavailable)]
    public async Task LastImage_RemainsRequiredForPublicAndUnavailableListings(ListingStatus status)
    {
        await UploadAsync();
        var id = await FirstImageAsync();
        await SetStatusAsync(status);
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("must keep at least one stored image", html);
        Assert.DoesNotContain("Confirm delete", html);
        using var response = await PostAsync(Path + $"/{id}/delete", Form(html, Path + "/upload"), new());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Single(container.Blobs);
        Assert.Contains("must retain at least one stored image", await response.Content.ReadAsStringAsync());
    }

    /// <summary>Displays committed metadata removal and pending physical cleanup honestly without a success alert or duplicate-delete instruction.</summary>
    [Fact]
    public async Task Delete_CleanupPendingRemainsAnExplicitWarning()
    {
        await UploadAsync();
        var id = await FirstImageAsync();
        var html = await owner.GetStringAsync(Path);
        container.DeleteFailures = 10;
        using var response = await PostAsync(Path + $"/{id}/delete", Form(html, Path + $"/{id}/delete"), new());
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Cleanup is pending", html);
        Assert.Contains("The image was removed from this listing", html);
        Assert.Contains("Do not repeat this deletion", html);
        Assert.DoesNotContain("alert-success", html);
        Assert.Single(container.Blobs);
        Assert.Empty(await ImageIdsAsync());
    }

    /// <summary>Renders upload cleanup and uncertain reconciliation as warnings, never claiming successful persistence or rollback.</summary>
    [Theory]
    [InlineData(ListingServiceStatus.CleanupPending, "A file may remain")]
    [InlineData(ListingServiceStatus.ReconciliationRequired, "final outcome could not be confirmed")]
    [InlineData(ListingServiceStatus.StorageFailed, "We couldn")]
    public async Task Upload_FailureOutcomesRemainExplicit(ListingServiceStatus status, string expected)
    {
        imageOverride = new ListingImageServiceStub
        {
            MutationResult = ListingServiceResult<ListingImage>.Failure(status, new ListingValidationError("Images", "The image operation needs review.")),
            MetadataResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Success(Array.Empty<ListingImage>())
        };
        var html = await owner.GetStringAsync(Path);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(Token(Form(html, Path + "/upload"))), "__RequestVerificationToken");
        var file = new ByteArrayContent(Png());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "File", "camera.png");
        using var response = await owner.PostAsync(Path + "/upload", form);
        Assert.Equal(status == ListingServiceStatus.StorageFailed ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Conflict, response.StatusCode);
        html = await response.Content.ReadAsStringAsync();
        Assert.Contains(expected, html);
        Assert.DoesNotContain("alert-success", html);
        Assert.DoesNotContain("The image was removed from this listing", html);
        Assert.Empty(container.Blobs);
    }

    /// <summary>Keeps archived image pages editable for their authenticated owner.</summary>
    [Fact]
    public async Task ArchivedImages_AreEditable()
    {
        await UploadAsync();
        await SetStatusAsync(ListingStatus.Archived);
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("owner-status-archived", html);
        Assert.DoesNotContain("cannot be changed", html);
        Assert.Contains("data-image-upload", html);
        Assert.Contains("Confirm delete", html);
        Assert.Contains("image-order-controls", html);
    }

    /// <summary>Rejects missing anti-forgery tokens on each image mutation before any storage operation.</summary>
    [Theory]
    [InlineData("/upload")]
    [InlineData("/1/delete")]
    [InlineData("/1/primary")]
    [InlineData("/order")]
    public async Task ImagePosts_RejectMissingTokens(string suffix)
    {
        using var response = await owner.PostAsync(Path + suffix, new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(container.Blobs);
    }

    /// <summary>Maps missing storage to the existing delivery response while keeping the management card and fallback available.</summary>
    [Fact]
    public async Task MissingImageStorage_DoesNotHideManagementControls()
    {
        await UploadAsync();
        var id = await FirstImageAsync();
        container.DownloadFailureStatus = 404;
        using var response = await owner.GetAsync($"/listings/{listingId}/images/{id}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var html = await owner.GetStringAsync(Path);
        Assert.Contains("Photo unavailable", html);
        Assert.Contains("Confirm delete", html);
        container.DownloadFailureStatus = 503;
        using var unavailable = await owner.GetAsync($"/listings/{listingId}/images/{id}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    }

    /// <summary>Uploads synthetic signature bytes to the in-memory storage substitute through a real multipart form.</summary>
    private async Task UploadAsync()
    {
        var html = await owner.GetStringAsync(Path);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(Token(Form(html, Path + "/upload"))), "__RequestVerificationToken");
        form.Add(new StringContent("Camera <photo>"), "AltText");
        var file = new ByteArrayContent(Png());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "File", "camera.png");
        using var response = await owner.PostAsync(Path + "/upload", form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(Path, response.Headers.Location!.ToString());
    }

    /// <summary>Posts a token rendered in the same owner's browser session.</summary>
    private Task<HttpResponseMessage> PostAsync(string route, string form, Dictionary<string, string> values)
    {
        values["__RequestVerificationToken"] = Token(form);
        return owner.PostAsync(route, new FormUrlEncodedContent(values));
    }

    /// <summary>Returns matching real form boundaries without relying on tag-helper attribute ordering.</summary>
    private static IEnumerable<Match> Forms(string html) => Regex.Matches(html, "<form\\b[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline).Cast<Match>();

    /// <summary>Selects a single rendered operation form by its route.</summary>
    private static string Form(string html, string route) => Assert.Single(Forms(html), form => WebUtility.HtmlDecode(form.Groups["action"].Value) == route).Groups["body"].Value;

    /// <summary>Reads only the rendered anti-forgery token for a private test request.</summary>
    private static string Token(string form) => WebUtility.HtmlDecode(Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);

    /// <summary>Reads this listing's current image IDs in persisted display order.</summary>
    private async Task<int[]> ImageIdsAsync()
    {
        var ids = Array.Empty<int>();
        await WithDatabaseAsync(async database => ids = await database.ListingImages.AsNoTracking().Where(image => image.ListingId == listingId).OrderBy(image => image.DisplayOrder).Select(image => image.ListingImageId).ToArrayAsync());
        return ids;
    }

    /// <summary>Reads the only or first image of the current isolated listing.</summary>
    private async Task<int> FirstImageAsync() => (await ImageIdsAsync())[0];

    /// <summary>Establishes a lifecycle state only in the private SQLite fixture to exercise existing service guards.</summary>
    private Task SetStatusAsync(ListingStatus status) => WithDatabaseAsync(async database =>
    {
        await database.Listings.Where(listing => listing.ListingId == listingId).ExecuteUpdateAsync(setters => setters.SetProperty(listing => listing.Status, status));
    });

    /// <summary>Opens only the host's explicit private database scope.</summary>
    private async Task WithDatabaseAsync(Func<ApplicationDbContext, Task> action)
    {
        using var scope = host.Application.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    /// <summary>Supplies signature-only synthetic test bytes accepted by the existing documented storage validator.</summary>
    private static byte[] Png() => new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
}
