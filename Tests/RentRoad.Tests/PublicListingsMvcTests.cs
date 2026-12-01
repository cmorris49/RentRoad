using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using RentRoad.Controllers;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Tests public MVC actions, real model binding, and presentation contracts without starting the application or rendering views.
/// </summary>
public sealed class PublicListingsMvcTests : IDisposable
{
    private readonly PublicListingServiceStub service = new();
    private readonly ServiceProvider mvc = CreateMvcServices();

    /// <summary>
    /// Releases only the isolated MVC service provider.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies browsing delegates exactly once with existing defaults and returns a successful empty page.
    /// </summary>
    [Fact]
    public async Task IndexAsync_BrowsesWithServiceDefaults()
    {
        var controller = Controller();

        var view = Assert.IsType<ViewResult>(await controller.IndexAsync());

        Assert.Equal("Index", view.ViewName);
        Assert.Null(view.StatusCode);
        var model = Assert.IsType<ListingSearchResultsViewModel>(view.Model);
        Assert.Empty(model.Listings);
        Assert.True(model.HasValidSearch);
        Assert.Equal(0, model.Pagination!.TotalCount);
        Assert.Equal(0, model.Pagination.TotalPages);
        Assert.False(model.Pagination.HasPreviousPage);
        Assert.False(model.Pagination.HasNextPage);
        Assert.Equal(new ListingSearchParameters(), service.SearchParameters);
        Assert.Equal(1, service.SearchCalls);
        Assert.Equal(0, service.DetailsCalls);
    }

    /// <summary>
    /// Verifies every filter and sort reaches the existing service unchanged, including 64-bit prices and maximum page size.
    /// </summary>
    [Theory]
    [InlineData(ListingSortOrder.NewestFirst)]
    [InlineData(ListingSortOrder.PriceLowToHigh)]
    [InlineData(ListingSortOrder.PriceHighToLow)]
    public async Task IndexAsync_ForwardsFiltersSortAndPagination(ListingSortOrder sortOrder)
    {
        var input = SearchInput();
        input.SortOrder = sortOrder;
        service.SearchResult = ListingServiceResult<ListingSearchPage>.Success(new ListingSearchPage(
            new[] { Summary(9), Summary(3) }, 305, input.PageNumber, input.PageSize));
        using var cancellation = new CancellationTokenSource();

        var view = Assert.IsType<ViewResult>(await Controller().IndexAsync(input, cancellation.Token));

        Assert.Equal(input.ToServiceParameters(), service.SearchParameters);
        Assert.Equal(cancellation.Token, service.LastCancellationToken);
        var model = Assert.IsType<ListingSearchResultsViewModel>(view.Model);
        Assert.Equal(new[] { 9, 3 }, model.Listings.Select(listing => listing.ListingId));
        Assert.Equal(input.ToServiceParameters(), model.ToServiceParameters());
        Assert.Equal(4, model.Pagination!.TotalPages);
        Assert.Equal(1, model.Pagination.PreviousPageNumber);
        Assert.Equal(3, model.Pagination.NextPageNumber);
        Assert.Equal(1999, model.Listings[0].DailyPrice.Cents);
        Assert.Equal("CA$19.99", model.Listings[0].DailyPrice.FormattedAmount);
        input.SearchText = "Changed after mapping";
        Assert.Equal("camera & lens", model.SearchText);
    }

    /// <summary>
    /// Verifies the controller preserves service field errors and invalid values without treating them as successful empty results.
    /// </summary>
    [Fact]
    public async Task IndexAsync_MapsServiceValidationErrorsToModelState()
    {
        var input = SearchInput();
        input.PageNumber = 0;
        input.MinimumDailyPriceCents = -1;
        service.SearchResult = ListingServiceResult<ListingSearchPage>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError(nameof(input.PageNumber), "Page number must be at least 1."),
            new ListingValidationError(nameof(input.MinimumDailyPriceCents), "Minimum price cannot be negative."));
        var controller = Controller();

        var view = Assert.IsType<ViewResult>(await controller.IndexAsync(input));

        Assert.Equal(StatusCodes.Status400BadRequest, view.StatusCode);
        Assert.Equal(2, controller.ModelState.ErrorCount);
        Assert.Equal("Page number must be at least 1.", Assert.Single(controller.ModelState[nameof(input.PageNumber)]!.Errors).ErrorMessage);
        var model = Assert.IsType<ListingSearchResultsViewModel>(view.Model);
        Assert.False(model.HasValidSearch);
        Assert.Null(model.Pagination);
        Assert.Equal(input.ToServiceParameters(), model.ToServiceParameters());
        Assert.Equal(1, service.SearchCalls);
    }

    /// <summary>
    /// Verifies real service validation reaches MVC field errors before any query against an uninitialized private database.
    /// </summary>
    [Theory]
    [InlineData("Size", nameof(ListingSearchInputViewModel.PageSize))]
    [InlineData("Price", nameof(ListingSearchInputViewModel.MaximumDailyPriceCents))]
    [InlineData("Offset", nameof(ListingSearchInputViewModel.PageNumber))]
    [InlineData("Terms", nameof(ListingSearchInputViewModel.SearchText))]
    [InlineData("Text", nameof(ListingSearchInputViewModel.SearchText))]
    public async Task IndexAsync_UsesExistingServiceValidationWithoutQuerying(string invalid, string field)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var database = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        var input = new ListingSearchInputViewModel();
        switch (invalid)
        {
            case "Size": input.PageSize = ListingSearchParameters.MAX_PAGE_SIZE + 1; break;
            case "Price": input.MinimumDailyPriceCents = 2000; input.MaximumDailyPriceCents = 1000; break;
            case "Offset": input.PageNumber = int.MaxValue; input.PageSize = ListingSearchParameters.MAX_PAGE_SIZE; break;
            case "Terms": input.SearchText = string.Join(' ', Enumerable.Range(0, ListingSearchParameters.MAX_SEARCH_TERMS + 1)); break;
            default: input.SearchText = new string('a', ListingSearchParameters.MAX_SEARCH_TEXT_LENGTH + 1); break;
        }
        var controller = Controller(new ListingService(database, TimeProvider.System));

        var view = Assert.IsType<ViewResult>(await controller.IndexAsync(input));

        Assert.Equal(StatusCodes.Status400BadRequest, view.StatusCode);
        Assert.NotEmpty(controller.ModelState[field]!.Errors);
        Assert.False(Assert.IsType<ListingSearchResultsViewModel>(view.Model).HasValidSearch);
    }

    /// <summary>
    /// Verifies actual MVC bind failures retain attempted values, skip the service, and return HTTP 400.
    /// </summary>
    [Theory]
    [InlineData("PageNumber", "not-a-number")]
    [InlineData("PageSize", "999999999999999999999")]
    [InlineData("MinimumDailyPriceCents", "9223372036854775808")]
    [InlineData("Category", "not-a-category")]
    [InlineData("Condition", "999")]
    [InlineData("SortOrder", "unknown")]
    public async Task IndexAsync_RejectsModelBindingErrors(string field, string value)
    {
        var controller = Controller();
        var input = new ListingSearchInputViewModel();
        var provider = QueryProvider(new Dictionary<string, string> { [field] = value, [nameof(input.SearchText)] = "retained" });
        Assert.False(await controller.TryUpdateModelAsync(input, string.Empty, provider));

        var view = Assert.IsType<ViewResult>(await controller.IndexAsync(input));

        Assert.Equal(StatusCodes.Status400BadRequest, view.StatusCode);
        Assert.Equal(value, controller.ModelState[field]!.AttemptedValue);
        Assert.Equal("retained", Assert.IsType<ListingSearchResultsViewModel>(view.Model).SearchText);
        Assert.Equal(0, service.SearchCalls);
    }

    /// <summary>
    /// Verifies page-link query values survive encoding and real MVC binding while preserving every filter.
    /// </summary>
    [Fact]
    public async Task Pagination_RoundTripsAllFiltersThroughEncodedQueryValues()
    {
        var input = SearchInput();
        input.PickupArea = "Mount Pleasant & Cambie / Main + east";
        var routeValues = input.GetPageRouteValues(3);
        var url = QueryHelpers.AddQueryString("/listings", routeValues.ToDictionary(pair => pair.Key, pair => (string?)pair.Value));
        var query = QueryHelpers.ParseQuery(url[url.IndexOf('?')..]);
        var rebound = new ListingSearchInputViewModel();
        var controller = Controller();
        var provider = new QueryStringValueProvider(BindingSource.Query, new QueryCollection(query), CultureInfo.InvariantCulture);

        Assert.True(await controller.TryUpdateModelAsync(rebound, string.Empty, provider));

        Assert.Equal(input.ToServiceParameters() with { PageNumber = 3 }, rebound.ToServiceParameters());
        Assert.Equal(2, input.PageNumber);
        Assert.Equal(9, routeValues.Count);
        Assert.DoesNotContain("OwnerId", routeValues.Keys);
    }

    /// <summary>
    /// Verifies out-of-range result pages remain successful and retain the requested page and filters.
    /// </summary>
    [Fact]
    public async Task IndexAsync_PreservesAnEmptyPageBeyondTheResultSet()
    {
        var input = new ListingSearchInputViewModel { PageNumber = 8, SearchText = "camera" };
        service.SearchResult = ListingServiceResult<ListingSearchPage>.Success(new ListingSearchPage(Array.Empty<ListingSummary>(), 3, 8, 20));

        var view = Assert.IsType<ViewResult>(await Controller().IndexAsync(input));

        var model = Assert.IsType<ListingSearchResultsViewModel>(view.Model);
        Assert.True(model.HasValidSearch);
        Assert.Empty(model.Listings);
        Assert.Equal(8, model.Pagination!.PageNumber);
        Assert.Equal(1, model.Pagination.TotalPages);
        Assert.Equal(7, model.Pagination.PreviousPageNumber);
        Assert.Null(model.Pagination.NextPageNumber);
        Assert.Equal("camera", model.GetPageRouteValues(7)[nameof(input.SearchText)]);
    }

    /// <summary>
    /// Verifies service detail fields, image order, owner display name, and half-open dates map into a narrow ViewModel.
    /// </summary>
    [Fact]
    public async Task DetailsAsync_MapsPublicDetailsWithoutStorageLocations()
    {
        service.DetailsResult = ListingServiceResult<ListingDetails>.Success(Details());
        using var cancellation = new CancellationTokenSource();

        var view = Assert.IsType<ViewResult>(await Controller().DetailsAsync(17, cancellation.Token));

        Assert.Equal("Details", view.ViewName);
        var model = Assert.IsType<ListingDetailsViewModel>(view.Model);
        Assert.Equal(17, model.ListingId);
        Assert.Equal("Public Owner", model.OwnerDisplayName);
        Assert.Equal("Camera with lens", model.Description);
        Assert.Equal("Vancouver", model.PickupArea);
        Assert.Equal(1999, model.DailyPrice.Cents);
        Assert.Equal(new[] { 8, 2 }, model.Images.Select(image => image.ListingImageId));
        Assert.Equal(new[] { 0, 3 }, model.Images.Select(image => image.DisplayOrder));
        Assert.True(model.Images[1].IsPrimary);
        Assert.Equal(new DateOnly(2026, 12, 1), Assert.Single(model.AvailabilityWindows).StartDate);
        Assert.Equal(new DateOnly(2027, 1, 1), model.AvailabilityWindows[0].EndDate);
        Assert.Equal(new DateOnly(2026, 12, 10), Assert.Single(model.AvailabilityBlocks).StartDate);
        Assert.Empty(model.Reviews);
        Assert.Null(model.AverageRating);
        Assert.Equal(17, service.DetailsId);
        Assert.Equal(cancellation.Token, service.LastCancellationToken);
        Assert.Equal(0, service.SearchCalls);
        var serialized = JsonSerializer.Serialize(model);
        Assert.DoesNotContain("private-storage", serialized);
        Assert.DoesNotContain("ContainerName", serialized);
        Assert.DoesNotContain("BlobName", serialized);
        Assert.DoesNotContain("OriginalFileName", serialized);
        Assert.DoesNotContain("OwnerId", serialized);
        Assert.DoesNotContain("Reason", serialized);
    }

    /// <summary>
    /// Verifies absent and unpublished results are handled identically as HTTP 404.
    /// </summary>
    [Fact]
    public async Task DetailsAsync_ReturnsNotFoundForMissingOrNonpublicResults()
    {
        Assert.IsType<NotFoundResult>(await Controller().DetailsAsync(987));
        Assert.Equal(987, service.DetailsId);
    }

    /// <summary>
    /// Verifies invalid detail IDs use service validation and map to a client error rather than a missing view.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task DetailsAsync_ReturnsValidationProblemForInvalidIds(int id)
    {
        service.DetailsResult = ListingServiceResult<ListingDetails>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError("ListingId", "Listing ID must be positive."));

        var result = Assert.IsType<BadRequestObjectResult>(await Controller().DetailsAsync(id));

        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
        Assert.Equal("Listing ID must be positive.", Assert.Single(Assert.IsType<ValidationProblemDetails>(result.Value).Errors["id"]));
        Assert.Equal(id, service.DetailsId);
    }

    /// <summary>
    /// Verifies unexpected result statuses do not masquerade as empty search pages or expose private service diagnostics.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicActions_ReportUnexpectedServiceFailuresSafely(bool details)
    {
        service.SearchResult = ListingServiceResult<ListingSearchPage>.Failure(ListingServiceStatus.PersistenceFailed,
            new ListingValidationError("", "private diagnostic details"));
        service.DetailsResult = ListingServiceResult<ListingDetails>.Failure(ListingServiceStatus.PersistenceFailed,
            new ListingValidationError("", "private diagnostic details"));
        var controller = Controller();

        var result = Assert.IsType<ObjectResult>(details ? await controller.DetailsAsync(17) : await controller.IndexAsync());

        Assert.Equal(StatusCodes.Status500InternalServerError, result.StatusCode);
        Assert.DoesNotContain("private diagnostic", JsonSerializer.Serialize(result.Value));
    }

    /// <summary>
    /// Verifies cancellation and unexpected exceptions propagate to existing application error handling.
    /// </summary>
    [Fact]
    public async Task PublicActions_PreserveCancellationAndExceptionHandling()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Controller().IndexAsync(cancellationToken: cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Controller().DetailsAsync(17, cancellation.Token));
        service.SearchException = new InvalidOperationException("Synthetic failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Controller().IndexAsync());
    }

    /// <summary>
    /// Verifies real service projections enforce visibility through the controller using a private SQLite database.
    /// </summary>
    [Theory]
    [InlineData(ListingStatus.Published)]
    [InlineData(ListingStatus.Draft)]
    [InlineData(ListingStatus.Unavailable)]
    [InlineData(ListingStatus.Archived)]
    public async Task PublicActions_RespectVisibilityThroughTheExistingService(ListingStatus status)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        await using var database = new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await database.Database.EnsureCreatedAsync();
        var listing = new Listing
        {
            OwnerId = "private-owner", Owner = new ApplicationUser
                { Id = "private-owner", DisplayName = "Public Owner", Email = "private-email@example.test", PasswordHash = "private-password" },
            Title = "Camera", Description = "Camera with lens", Category = ListingCategory.Cameras, Condition = ItemCondition.Good,
            DailyPriceCents = 1999, PickupArea = "Vancouver", Status = status,
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        };
        listing.Images.Add(new ListingImage
        {
            ContainerName = "private-storage-container", BlobName = "private-storage-blob", OriginalFileName = "private-upload.png",
            ContentType = "image/png", SizeBytes = 8, CreatedAtUtc = DateTime.UtcNow
        });
        listing.AvailabilityWindows.Add(new AvailabilityWindow { StartDate = new DateOnly(2026, 12, 1), EndDate = new DateOnly(2027, 1, 1) });
        listing.AvailabilityBlocks.Add(new AvailabilityBlock
            { StartDate = new DateOnly(2026, 12, 10), EndDate = new DateOnly(2026, 12, 11), Reason = "private-maintenance" });
        database.Listings.Add(listing);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var controller = Controller(new ListingService(database, TimeProvider.System));

        var index = Assert.IsType<ListingSearchResultsViewModel>(Assert.IsType<ViewResult>(await controller.IndexAsync()).Model);
        var details = await controller.DetailsAsync(listing.ListingId);

        if (status == ListingStatus.Published)
        {
            Assert.Equal(listing.ListingId, Assert.Single(index.Listings).ListingId);
            var model = Assert.IsType<ListingDetailsViewModel>(Assert.IsType<ViewResult>(details).Model);
            Assert.Equal("Public Owner", model.OwnerDisplayName);
            var serialized = JsonSerializer.Serialize(model);
            foreach (var privateValue in new[] { "private-owner", "private-email", "private-password", "private-storage", "private-upload", "private-maintenance" })
            {
                Assert.DoesNotContain(privateValue, serialized);
            }
        }
        else
        {
            Assert.Empty(index.Listings);
            Assert.IsType<NotFoundResult>(details);
        }
        Assert.Empty(database.ChangeTracker.Entries());
    }

    /// <summary>
    /// Verifies anonymous GET-only routes and flat query binding are explicitly declared.
    /// </summary>
    [Fact]
    public void PublicRoutes_AreAnonymousGetActionsWithFlatQueryInputs()
    {
        var actions = mvc.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>().Where(action => action.ControllerTypeInfo.AsType() == typeof(ListingsController)).ToArray();
        Assert.Equal(2, actions.Length);
        var index = Assert.Single(actions, action => action.ActionName == "Index");
        var details = Assert.Single(actions, action => action.ActionName == "Details");
        Assert.Equal("listings", index.AttributeRouteInfo!.Template);
        Assert.Equal("listings/{id:int}", details.AttributeRouteInfo!.Template);
        foreach (var action in actions)
        {
            Assert.Single(action.EndpointMetadata.OfType<AllowAnonymousAttribute>());
            Assert.Equal("GET", Assert.Single(Assert.Single(action.ActionConstraints!.OfType<HttpMethodActionConstraint>()).HttpMethods));
        }
        var input = Assert.Single(index.Parameters, parameter => parameter.Name == "input");
        Assert.Equal("", input.BindingInfo!.BinderModelName);
        Assert.Equal(BindingSource.Query, input.BindingInfo.BindingSource);
        Assert.Equal(BindingSource.Path, Assert.Single(details.Parameters, parameter => parameter.Name == "id").BindingInfo!.BindingSource);
    }

    /// <summary>
    /// Constructs the controller without starting Program or loading application configuration.
    /// </summary>
    private ListingsController Controller(IListingService? implementation = null)
    {
        var httpContext = new DefaultHttpContext { RequestServices = mvc };
        return new ListingsController(implementation ?? service, new MessagingMvcStub())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new EmptyTempDataProvider())
        };
    }

    /// <summary>
    /// Provides only framework MVC binding and error factories, without web hosting or Azure dependencies.
    /// </summary>
    private static ServiceProvider CreateMvcServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddApplicationPart(typeof(ListingsController).Assembly);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Supplies query values to the real MVC model binder using invariant query-string conversion.
    /// </summary>
    private static QueryStringValueProvider QueryProvider(Dictionary<string, string> values) => new(BindingSource.Query,
        new QueryCollection(values.ToDictionary(pair => pair.Key, pair => new StringValues(pair.Value))), CultureInfo.InvariantCulture);

    /// <summary>
    /// Supplies all supported search filters with exact integer-cent bounds.
    /// </summary>
    private static ListingSearchInputViewModel SearchInput() => new()
    {
        SearchText = "camera & lens", Category = ListingCategory.Cameras, Condition = ItemCondition.Good,
        MinimumDailyPriceCents = 1000, MaximumDailyPriceCents = long.MaxValue, PickupArea = "Vancouver",
        SortOrder = ListingSortOrder.PriceLowToHigh, PageNumber = 2, PageSize = ListingSearchParameters.MAX_PAGE_SIZE
    };

    /// <summary>
    /// Supplies a narrow service summary without any entity or Identity dependency.
    /// </summary>
    private static ListingSummary Summary(int id) => new(id, "Camera", ListingCategory.Cameras, ItemCondition.Good,
        1999, "Vancouver", DateTime.UnixEpoch, DateTime.UnixEpoch,
        new ListingImageInfo(8, "private-storage-container", "private-storage-blob", "image/png", "Camera", 0, true));

    /// <summary>
    /// Supplies intentionally distinct image order and primary selection to verify lossless mapping.
    /// </summary>
    /// <returns>The public listing fixture without submitted reviews.</returns>
    private static ListingDetails Details() => new(17, "Camera", "Camera with lens", ListingCategory.Cameras, ItemCondition.Good,
        1999, "Vancouver", 49.28, -123.12, DateTime.UnixEpoch, DateTime.UnixEpoch.AddDays(1), DateTime.UnixEpoch,
        "Public Owner", new[]
        {
            new ListingImageInfo(8, "private-storage-container", "private-storage-blob-8", "image/png", "Front", 0, false),
            new ListingImageInfo(2, "private-storage-container", "private-storage-blob-2", "image/webp", "Back", 3, true)
        }, new[] { new ListingAvailabilityPeriod(new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 1)) },
        new[] { new ListingAvailabilityPeriod(new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 11)) },
        Reviews: Array.Empty<ListingReview>());

    /// <summary>
    /// Supplies unused TempData state for unit-tested ViewResults without cookies, Razor rendering, or data-protection keys.
    /// </summary>
    private sealed class EmptyTempDataProvider : ITempDataProvider
    {
        /// <summary>
        /// Supplies empty state without reading request cookies.
        /// </summary>
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        /// <summary>
        /// Leaves persistence unused because tests inspect results without executing views.
        /// </summary>
        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }
}
