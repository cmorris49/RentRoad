using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;
using RentRoad.Controllers;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises owner MVC delegation, scalar-only form binding, lifecycle results, and failure-state preservation.
/// </summary>
public sealed class OwnerListingsMvcTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();
    private readonly OwnerListingServiceStub service = new();

    /// <summary>
    /// Supplies authentication and missing-resource outcomes for every service-backed owner operation.
    /// </summary>
    public static IEnumerable<object[]> TerminalCases => new[] { "Index", "Create", "Read", "Edit", "Publish", "Archive" }
        .SelectMany(action => new[] { ListingServiceStatus.Unauthenticated, ListingServiceStatus.Forbidden, ListingServiceStatus.NotFound }
            .Select(status => new object[] { action, status }));

    /// <summary>
    /// Releases only the in-memory MVC test services.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies owner retrieval includes all lifecycle statuses in service order without private entity data.
    /// </summary>
    [Fact]
    public async Task IndexAsync_MapsOwnerListingsIncludingDraftsAndArchivedHistory()
    {
        service.OwnerRows = Enum.GetValues<ListingStatus>().Select((status, index) => new Listing
        {
            ListingId = index + 1, Status = status, Title = "Item", OwnerId = "private-owner",
            Owner = new ApplicationUser { Email = "private-email", PasswordHash = "private-password" },
            DailyPriceCents = status == ListingStatus.Draft ? null : 1299,
            Images = new List<ListingImage> { new() { BlobName = "private-blob", ContainerName = "private-container" } }
        }).ToArray();
        var controller = mvc.Controller(service);

        var view = Assert.IsType<ViewResult>(await controller.IndexAsync());

        Assert.Equal("Index", view.ViewName);
        var model = Assert.IsType<OwnerListingManagementViewModel>(view.Model);
        Assert.Equal(Enum.GetValues<ListingStatus>(), model.Listings.Select(listing => listing.Status));
        Assert.Null(model.Listings[0].DailyPrice);
        Assert.Equal("CA$12.99", model.Listings[1].DailyPrice!.FormattedAmount);
        Assert.True(model.Listings.Single(listing => listing.Status == ListingStatus.Archived).CanEdit);
        Assert.Same(controller.User, service.Principal);
        Assert.Equal(new[] { "Index" }, service.Calls);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(model));
    }

    /// <summary>
    /// Verifies displaying the create form never creates a draft or invokes storage/service mutations.
    /// </summary>
    [Fact]
    public async Task CreateGet_DisplaysAnIncompleteFormWithoutSideEffects()
    {
        var view = Assert.IsType<ViewResult>(await mvc.Controller(service).CreateAsync());
        Assert.Equal("Create", view.ViewName);
        Assert.Null(Assert.IsType<ListingCreateViewModel>(view.Model).DailyPriceCents);
        Assert.Empty(service.Calls);
    }

    /// <summary>
    /// Verifies draft creation maps editable data once and redirects to the created draft's edit route.
    /// </summary>
    [Fact]
    public async Task CreatePost_UsesAtomicDraftCreationAndPostRedirectGet()
    {
        var input = new ListingCreateViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Tripod", DailyPriceCents = 0 };
        var controller = mvc.Controller(service);
        using var cancellation = new CancellationTokenSource();

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.CreateAsync(input, cancellation.Token));

        Assert.Equal("Edit", redirect.ActionName);
        Assert.Equal(17, redirect.RouteValues!["id"]);
        Assert.Equal(input.Title, service.SubmittedDetails!.Title);
        Assert.Equal(input.ToServiceUpdate().AvailabilityWindows, service.SubmittedDetails.AvailabilityWindows);
        Assert.Single(service.SubmittedDetails!.AvailabilityWindows!);
        Assert.Equal(new[] { "Create" }, service.Calls);
        Assert.Same(controller.User, service.Principal);
        Assert.Equal(cancellation.Token, service.OwnerCancellationToken);
    }

    /// <summary>
    /// Verifies service validation retains create fields without creating another draft or redirecting away from errors.
    /// </summary>
    [Fact]
    public async Task CreatePost_PreservesFieldsAndServiceValidationErrors()
    {
        var input = new ListingCreateViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Retained title", DailyPriceCents = -1 };
        service.CreateResult = Failure<Listing>(ListingServiceStatus.ValidationFailed, nameof(input.DailyPriceCents));
        var controller = mvc.Controller(service);

        var view = Assert.IsType<ViewResult>(await controller.CreateAsync(input));

        Assert.Equal(400, view.StatusCode);
        Assert.Same(input, view.Model);
        Assert.NotEmpty(controller.ModelState[nameof(input.DailyPriceCents)]!.Errors);
        Assert.Equal(new[] { "Create" }, service.Calls);
    }

    /// <summary>
    /// Verifies an existing owned draft is mapped for editing without publication validation or entity exposure.
    /// </summary>
    [Fact]
    public async Task EditGet_UsesOneOwnerScopedReadAndTrustedStatus()
    {
        service.Current.Status = ListingStatus.Archived;
        service.Current.Description = "Retained description";
        service.Current.CreatedAtUtc = DateTime.UnixEpoch;
        service.Current.PublishedAtUtc = DateTime.UnixEpoch.AddDays(1);

        var view = Assert.IsType<ViewResult>(await mvc.Controller(service).EditAsync(17));

        Assert.Equal("Edit", view.ViewName);
        var model = Assert.IsType<ListingEditViewModel>(view.Model);
        Assert.Equal("Retained description", model.Description);
        Assert.Equal(17, model.ListingId);
        Assert.Equal(service.Current.CreatedAtUtc, model.CreatedAtUtc);
        Assert.Equal(service.Current.PublishedAtUtc, model.PublishedAtUtc);
        Assert.Equal(ListingStatus.Archived, model.Publication.Status);
        Assert.True(model.Publication.CanEdit);
        Assert.Null(model.Publication.IsValid);
        Assert.Equal(new[] { "Read" }, service.Calls);
        Assert.DoesNotContain("server-owner", JsonSerializer.Serialize(model));
    }

    /// <summary>
    /// Verifies editing uses the route ID, principal, and explicit scalar mapping without clearing availability.
    /// </summary>
    [Fact]
    public async Task EditPost_UpdatesOnlyEditableFieldsAndRedirects()
    {
        var input = new ListingFormViewModel
        { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },
            Title = "Submitted", Description = null, Category = ListingCategory.Cameras, Condition = ItemCondition.Fair,
            DailyPriceCents = 1500, PickupArea = "Vancouver", Latitude = 49.28, Longitude = -123.12
        };
        var controller = mvc.Controller(service);

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.EditAsync(17, input));

        Assert.Equal("Edit", redirect.ActionName);
        Assert.Equal(17, service.SelectedId);
        Assert.Same(controller.User, service.Principal);
        Assert.Equal(input.Title, service.SubmittedDetails!.Title);
        Assert.Equal(input.ToServiceUpdate().AvailabilityWindows, service.SubmittedDetails.AvailabilityWindows);
        Assert.Single(service.SubmittedDetails!.AvailabilityWindows!);
        Assert.Equal(new[] { "Update" }, service.Calls);
    }

    /// <summary>
    /// Verifies parsed and raw submitted values survive MVC binding failures without invoking a write.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormBindingFailures_PreserveAttemptedValuesAndSkipWrites(bool edit)
    {
        var controller = mvc.Controller(service);
        var values = FormValues(new Dictionary<string, string> { ["Title"] = "Retained input", ["DailyPriceCents"] = "not-a-price" });
        ListingFormViewModel input = edit ? new ListingFormViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } } : new ListingCreateViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } };
        Assert.False(await controller.TryUpdateModelAsync(input, string.Empty, values));

        var view = Assert.IsType<ViewResult>(edit
            ? await controller.EditAsync(17, input)
            : await controller.CreateAsync((ListingCreateViewModel)input));

        Assert.Equal(400, view.StatusCode);
        Assert.Equal("not-a-price", controller.ModelState["DailyPriceCents"]!.AttemptedValue);
        Assert.Equal("Retained input", Assert.IsAssignableFrom<ListingFormViewModel>(view.Model).Title);
        Assert.Equal(edit ? new[] { "Read" } : Array.Empty<string>(), service.Calls);
    }

    /// <summary>
    /// Verifies service validation and state conflicts preserve edit values while reloading trusted display metadata.
    /// </summary>
    [Theory]
    [InlineData(ListingServiceStatus.ValidationFailed, 400)]
    [InlineData(ListingServiceStatus.Conflict, 409)]
    [InlineData(ListingServiceStatus.InvalidState, 409)]
    public async Task EditPost_RetainsSubmittedValuesOnFailure(ListingServiceStatus status, int code)
    {
        var input = new ListingFormViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Retained submitted title", DailyPriceCents = -1 };
        service.Current.Status = ListingStatus.Archived;
        service.UpdateResult = Failure<Listing>(status, nameof(input.DailyPriceCents));
        var controller = mvc.Controller(service);

        var view = Assert.IsType<ViewResult>(await controller.EditAsync(17, input));

        Assert.Equal(code, view.StatusCode);
        var model = Assert.IsType<ListingEditViewModel>(view.Model);
        Assert.Equal(input.Title, model.Title);
        Assert.Equal(input.DailyPriceCents, model.DailyPriceCents);
        Assert.Equal(ListingStatus.Archived, model.Publication.Status);
        Assert.NotEmpty(controller.ModelState[nameof(input.DailyPriceCents)]!.Errors);
        Assert.Equal(new[] { "Update", "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies the old publication shortcut opens review and never calls publication directly.
    /// </summary>
    [Fact]
    public async Task PublishPost_OpensOwnerReviewAndRedirects()
    {
        var redirect = Assert.IsType<RedirectToActionResult>(await mvc.Controller(service).PublishAsync(17));
        Assert.Equal("SavedReview", redirect.ActionName);
        Assert.Equal("ListingEditor", redirect.ControllerName);
        Assert.Equal(17, redirect.RouteValues!["id"]);
        Assert.Equal(new[] { "Read" }, service.Calls);
        Assert.Null(service.SubmittedDetails);
    }

    /// <summary>
    /// Verifies the publication shortcut cannot open a review for a missing or inaccessible listing.
    /// </summary>
    [Fact]
    public async Task PublishPost_RejectsMissingReviewListing()
    {
        service.ReadResult = ListingServiceResult<Listing>.Failure(ListingServiceStatus.NotFound);
        var result = await mvc.Controller(service).PublishAsync(17);
        Assert.IsType<NotFoundResult>(result);
        Assert.Equal(new[] { "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies archival redirects to management rather than permanently deleting the listing.
    /// </summary>
    [Fact]
    public async Task ArchivePost_UsesArchiveAndPostRedirectGet()
    {
        var redirect = Assert.IsType<RedirectToActionResult>(await mvc.Controller(service).ArchiveAsync(17));
        Assert.Equal("Index", redirect.ActionName);
        Assert.Equal(new[] { "Archive" }, service.Calls);
    }

    /// <summary>
    /// Verifies auth and missing-resource outcomes map consistently without displaying an unauthorized form.
    /// </summary>
    [Theory]
    [MemberData(nameof(TerminalCases))]
    public async Task OwnerActions_MapAuthenticationAuthorizationAndMissingResults(string action, ListingServiceStatus status)
    {
        service.CreateResult = service.ReadResult = service.UpdateResult = service.PublishResult = service.ArchiveResult = Failure<Listing>(status);
        service.OwnerResult = Failure<IReadOnlyList<Listing>>(status);

        var result = await InvokeAsync(mvc.Controller(service), action);

        if (status == ListingServiceStatus.Unauthenticated) Assert.IsType<ChallengeResult>(result);
        else if (status == ListingServiceStatus.Forbidden) Assert.IsType<ForbidResult>(result);
        else Assert.IsType<NotFoundResult>(result);
        Assert.Single(service.Calls);
    }

    /// <summary>
    /// Verifies malformed forms still require resource ownership before server-only edit data is redisplayed.
    /// </summary>
    [Fact]
    public async Task EditPost_DoesNotExposeAnotherOwnersListingWhenBindingFails()
    {
        service.ReadResult = Failure<Listing>(ListingServiceStatus.Forbidden);
        var controller = mvc.Controller(service);
        controller.ModelState.AddModelError("DailyPriceCents", "Invalid price.");
        Assert.IsType<ForbidResult>(await controller.EditAsync(17, new ListingFormViewModel { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } },  Title = "Submitted" }));
        Assert.Equal(new[] { "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies private diagnostic messages are not reflected when the service reports an unexpected server failure.
    /// </summary>
    [Fact]
    public async Task OwnerActions_ReturnSafeServerErrors()
    {
        service.CreateResult = ListingServiceResult<Listing>.Failure(ListingServiceStatus.PersistenceFailed,
            new ListingValidationError("", "private database diagnostics"));

        var problem = Assert.IsType<ObjectResult>(await mvc.Controller(service).CreateAsync(new ListingCreateViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } }));

        Assert.Equal(500, problem.StatusCode);
        Assert.DoesNotContain("private database", JsonSerializer.Serialize(problem.Value));
    }

    /// <summary>
    /// Verifies the input contract ignores submitted IDs, status, dates, image metadata, and availability.
    /// </summary>
    [Fact]
    public async Task FormBinding_ExcludesProtectedFieldsAndRelationshipChanges()
    {
        var controller = mvc.Controller(service);
        var input = new ListingFormViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } };
        var fields = new Dictionary<string, string>
        {
            ["Title"] = "Allowed title", ["DailyPriceCents"] = "1234", ["OwnerId"] = "attacker",
            ["ListingId"] = "999", ["id"] = "999", ["Status"] = "Published", ["CreatedAtUtc"] = "2000-01-01",
            ["Publication.Status"] = "Published", ["Images[0].BlobName"] = "another-blob",
            ["AvailabilityWindows[0].StartDate"] = "2026-12-01", ["AvailabilityWindows[0].EndDate"] = "2027-01-01"
        };
        Assert.True(await controller.TryUpdateModelAsync(input, string.Empty, FormValues(fields)));

        await controller.EditAsync(17, input);

        Assert.Equal(17, service.SelectedId);
        Assert.Equal("Allowed title", service.SubmittedDetails!.Title);
        Assert.Equal(1234, service.SubmittedDetails.DailyPriceCents);
        Assert.Single(service.SubmittedDetails.AvailabilityWindows!);
        Assert.Same(controller.User, service.Principal);
        Assert.DoesNotContain("attacker", JsonSerializer.Serialize(service.SubmittedDetails));
        Assert.DoesNotContain("another-blob", JsonSerializer.Serialize(service.SubmittedDetails));
    }

    /// <summary>
    /// Verifies request cancellation is forwarded to service calls and not converted into form validation.
    /// </summary>
    [Fact]
    public async Task OwnerActions_ForwardCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mvc.Controller(service).IndexAsync(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mvc.Controller(service).CreateAsync(new ListingCreateViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } }, cancellation.Token));
        Assert.Equal(cancellation.Token, service.OwnerCancellationToken);
    }

    /// <summary>
    /// Invokes an owner action for result-mapping tests.
    /// </summary>
    private static Task<IActionResult> InvokeAsync(MyListingsController controller, string action) => action switch
    {
        "Index" => controller.IndexAsync(), "Create" => controller.CreateAsync(new ListingCreateViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } }),
        "Read" => controller.EditAsync(17), "Edit" => controller.EditAsync(17, new ListingFormViewModel() { DateRanges = new() { new() { StartDate = new(2027,1,1), LastDay = new(2027,1,31) } } }),
        "Publish" => controller.PublishAsync(17), _ => controller.ArchiveAsync(17)
    };

    /// <summary>
    /// Produces deterministic service failures without exposing an entity value.
    /// </summary>
    private static ListingServiceResult<T> Failure<T>(ListingServiceStatus status, string field = "") =>
        ListingServiceResult<T>.Failure(status, new ListingValidationError(field, "The supplied operation is not valid."));

    /// <summary>
    /// Supplies real MVC form binding with explicit CAD numeric culture.
    /// </summary>
    private static FormValueProvider FormValues(Dictionary<string, string> values) => new(BindingSource.Form,
        new FormCollection(values.ToDictionary(pair => pair.Key, pair => new StringValues(pair.Value))), CultureInfo.GetCultureInfo("en-CA"));
}
