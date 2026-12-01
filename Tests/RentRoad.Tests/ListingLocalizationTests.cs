using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Renders localized listing UI using private SQLite, synthetic Identity and fake Blob Storage only.</summary>
public sealed class ListingLocalizationTests : IAsyncLifetime
{
    private PublicPagesHost host = null!;
    private HttpClient owner = null!;

    /// <summary>Marks selected resource results so rendering tests cannot pass against unchanged hardcoded English.</summary>
    public async Task InitializeAsync()
    {
        host = new PublicPagesHost { ConfigureServices = services =>
        {
            services.AddSingleton<IStringLocalizer<SharedResource>>(provider =>
                new MarkedText(provider.GetRequiredService<IStringLocalizerFactory>().Create(typeof(SharedResource))));
            var options = new BlobImageStorageOptions { MaxImageSizeBytes = 8 * 1024 * 1024 };
            services.AddSingleton<IOptions<BlobImageStorageOptions>>(Options.Create(options));
            services.AddSingleton<IBlobImageStorageService>(new AzureBlobImageStorageService(new ImageMvcBlobContainer(), Options.Create(options)));
            services.AddScoped<IListingImageService, ListingImageService>();
        } };
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        database.ListingImages.Add(new ListingImage
        {
            ListingId = 1, ContainerName = "private-container", BlobName = "localization-second-photo", OriginalFileName = "My <camera>.png",
            ContentType = "image/png", SizeBytes = 2048, DisplayOrder = 1, CreatedAtUtc = DateTime.UnixEpoch
        });
        database.AvailabilityBlocks.Add(new AvailabilityBlock
        {
            ListingId = 1, StartDate = new DateOnly(2026, 12, 5), EndDate = new DateOnly(2026, 12, 6), Reason = "Private <owner> note"
        });
        await database.SaveChangesAsync();
    }

    /// <summary>Releases only the isolated test client and host.</summary>
    public async Task DisposeAsync() { owner.Dispose(); await host.DisposeAsync(); }

    /// <summary>Checks translated Details interface labels without translating or exposing user-generated/private data.</summary>
    [Fact]
    public async Task Details_UsesResourcesAndPreservesPublicData()
    {
        var html = await host.Client.GetStringAsync("/listings/1");
        foreach (var label in new[] { "About this item", "Shared by", "Available Dates", "Request to Rent" })
            Assert.Contains("[resource] " + label, html);
        Assert.Contains("Camera &lt;b&gt;one&lt;/b&gt;", html);
        Assert.Contains("Test Owner", html);
        Assert.DoesNotContain("Private &lt;owner&gt; note", html);
        Assert.Contains("Dec 4, 2026", html);
        Assert.Contains("Dec 6, 2026", html);
        Assert.DoesNotContain(">Dec 5, 2026<", html);
        Assert.DoesNotContain("ListingDetails.Description", html);
    }

    /// <summary>Displays owner states through translated labels while retaining CSS and route status identifiers.</summary>
    [Fact]
    public async Task OwnerIndex_UsesResourcesAndPreservesStatusTokens()
    {
        var html = await owner.GetStringAsync("/my/listings");
        Assert.Contains("[resource] Your corner of RentRoad", html);
        Assert.Contains("[resource] Archive listing", html);
        Assert.Contains("[resource] Confirm archive", html);
        foreach (var status in Enum.GetValues<ListingStatus>())
        {
            Assert.Contains($"owner-status-{status.ToString().ToLowerInvariant()}\">{ListingDisplayText.Status(status)}", html);
        }
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
        Assert.Contains("/my/listings/5/edit", html);
    }

    /// <summary>Renders both unified forms and private previews from resources without changing field names or workflow hooks.</summary>
    [Theory]
    [InlineData("/my/listings/create")]
    [InlineData("/my/listings/5/edit")]
    public async Task Editor_UsesResourcesAndPreservesProtectedContracts(string path)
    {
        var html = await owner.GetStringAsync(path);
        foreach (var label in new[] { "Listing title", "Description", "Drop photos here or choose files", "Browse Card Preview", "Listing Details Preview", "First Day", "Last Day", "Confirm &amp; publish", "About this item", "Save Draft" })
            Assert.Contains("[resource] " + label, html);
        Assert.Contains("[resource] 4. Preview &amp; finish", html);
        foreach (var name in new[] { "Title", "Description", "Category", "Condition", "DailyPriceCad", "PickupArea", "StartDate", "LastDay" })
            Assert.Contains($"name=\"{name}\"", html);
        foreach (var hook in new[] { "data-editor-fields", "data-photo-template", "data-period-template", "data-editor-dialog", "data-editor-confirm", "data-editor-review", "data-editor-save" })
            Assert.Contains(hook, html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
        Assert.DoesNotContain("name=\"OwnerId\"", html);
        Assert.DoesNotContain("name=\"Status\"", html);
    }

    /// <summary>Renders an archived listing with editable controls while retaining its private status identifier.</summary>
    [Fact]
    public async Task ArchivedEditor_PreservesEditablePrivateState()
    {
        var html = await owner.GetStringAsync("/my/listings/6/edit");
        Assert.Contains("[resource] Edit listing", html);
        Assert.Contains("[resource] This listing is archived and private.", html);
        Assert.Contains("data-listing-status=\"Archived\"", html);
        Assert.DoesNotContain("<fieldset disabled=\"disabled\">", html);
        Assert.Contains("data-editor-review", html);
    }

    /// <summary>Renders legacy owner image controls, units and dynamic references without exposing Blob Storage identifiers.</summary>
    [Fact]
    public async Task Images_UsesResourcesForActionsAndDynamicValues()
    {
        var html = await owner.GetStringAsync("/my/listings/1/images");
        foreach (var label in new[] { "Listing images", "Choose an image", "Primary image", "Set as primary", "Move up", "Move down", "Confirm delete", "Image 2", "JPEG, PNG or WebP · up to 8 MiB." })
            Assert.Contains("[resource] " + label, WebUtility.HtmlDecode(html));
        Assert.Contains("[resource] Delete image 2? A remaining photo becomes primary if needed.", html);
        Assert.Contains("aria-label=\"[resource] Display order for image 2\"", html);
        Assert.Contains("My &lt;camera&gt;.png", html);
        Assert.DoesNotContain("localization-second-photo", html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
    }

    /// <summary>Localizes date forms and confirms inclusive display and owner-only reason encoding remain intact.</summary>
    [Fact]
    public async Task Availability_UsesResourcesAndInclusiveDates()
    {
        var html = await owner.GetStringAsync("/my/listings/1/availability");
        foreach (var label in new[] { "Listing availability", "First Day", "Last Day", "Save dates", "Edit window", "Confirm removal", "Private reason:" })
            Assert.Contains("[resource] " + label, html);
        Assert.Contains("Dec 1, 2026", html);
        Assert.Contains("Dec 31, 2026", html);
        Assert.Contains("value=\"2026-12-31\"", html);
        Assert.Contains("name=\"LastDay\"", html);
        Assert.DoesNotContain("name=\"EndDate\"", html);
        Assert.Contains("Private &lt;owner&gt; note", html);
        Assert.Contains("[resource] Keep saved restriction", WebUtility.HtmlDecode(html));
    }

    /// <summary>Renders the saved-listing review with localized interface text and its existing explicit confirmation form.</summary>
    [Fact]
    public async Task SavedReview_LocalizesPresentationWithoutPublishing()
    {
        var html = await owner.GetStringAsync("/my/listings/1/review");
        Assert.Contains("[resource] Review your listing", html);
        Assert.Contains("[resource] Nothing is published until you confirm.", html);
        Assert.Contains("[resource] Category / condition", html);
        Assert.Contains("[resource] Confirm &amp; publish", html);
        Assert.Contains("Camera &lt;b&gt;one&lt;/b&gt;", html);
        Assert.Contains("Cameras / Good", html);
        Assert.Contains("name=\"nonce\"", html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
    }

    /// <summary>Direct annotations and inclusive conversion resolve English resources without requiring an MVC service provider.</summary>
    [Fact]
    public void ViewModelAnnotations_ResolveTextAndPreserveDateConversion()
    {
        var empty = new ListingAvailabilityWindowInputViewModel();
        var errors = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(empty, new ValidationContext(empty), errors, true));
        Assert.Contains(errors, error => error.ErrorMessage == "Choose a First Day.");
        Assert.Contains(errors, error => error.ErrorMessage == "Choose a Last Day.");
        var period = new ListingAvailabilityWindowInputViewModel { StartDate = new DateOnly(2026, 12, 31), LastDay = new DateOnly(2026, 12, 31) };
        Assert.Equal(new DateOnly(2027, 1, 1), period.ToServicePeriod().EndDate);
        Assert.Equal("Dec 31, 2026", new ListingAvailabilityViewModel(period.StartDate.Value, period.ToServicePeriod().EndDate).DisplayRange);
        var upload = new ListingImageUploadViewModel();
        errors.Clear();
        Assert.False(Validator.TryValidateObject(upload, new ValidationContext(upload), errors, true));
        Assert.Equal("Choose an image to upload.", Assert.Single(errors).ErrorMessage);
    }

    /// <summary>Review display labels are translated independently of invariant editor field strings and JSON contracts.</summary>
    [Fact]
    public void ReviewLabels_KeepWireValuesUnchanged()
    {
        var fields = ListingEditorFieldsViewModel.FromUpdate(new ListingUpdate { Category = ListingCategory.CampingGear, Condition = ItemCondition.LikeNew });
        Assert.Equal("Camping gear", fields.CategoryLabel);
        Assert.Equal("Like new", fields.ConditionLabel);
        Assert.Equal("CampingGear", fields.Category);
        Assert.Equal("LikeNew", fields.Condition);
        Assert.DoesNotContain("CategoryLabel", JsonSerializer.Serialize(fields));
        Assert.DoesNotContain("ConditionLabel", JsonSerializer.Serialize(fields));
    }

    /// <summary>Localized pages continue to require authentication and state-changing posts continue to reject absent anti-forgery tokens.</summary>
    [Theory]
    [InlineData("/my/listings/5/edit", "/my/listings/5/edit")]
    [InlineData("/my/listings/1/images", "/my/listings/1/images/order")]
    [InlineData("/my/listings/1/availability", "/my/listings/1/availability/windows")]
    public async Task Security_ContractsRemainIntact(string getPath, string postPath)
    {
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = owner.BaseAddress };
        using var get = await anonymous.GetAsync(getPath);
        Assert.Equal(HttpStatusCode.Redirect, get.StatusCode);
        using var post = await owner.PostAsync(postPath, new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
    }

    /// <summary>Prefixes Razor resource results while preserving the real catalogue and formatting rules.</summary>
    private sealed class MarkedText : IStringLocalizer<SharedResource>
    {
        private readonly IStringLocalizer inner;
        /// <summary>Retains the real embedded-resource localizer.</summary>
        public MarkedText(IStringLocalizer inner) => this.inner = inner;
        public LocalizedString this[string name] => new(name, "[resource] " + inner[name].Value, inner[name].ResourceNotFound);
        public LocalizedString this[string name, params object[] arguments] => new(name, "[resource] " + inner[name, arguments].Value, inner[name, arguments].ResourceNotFound);
        /// <summary>Retains client resource delivery so only Razor lookup is marked by this test double.</summary>
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => inner.GetAllStrings(includeParentCultures);
    }
}
