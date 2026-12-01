using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using RentRoad.Controllers;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Checks request adapters, inclusive input mapping and presentation with controlled services and ephemeral MVC state.</summary>
public sealed class RentalRequestMvcTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();
    private readonly PublicListingServiceStub listings = new() { DetailsResult = ListingServiceResult<ListingDetails>.Success(PublicListing()) };
    private readonly RentalCreationStub rentals = new();

    /// <summary>Releases only the in-memory MVC services.</summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Creates unreviewed public display data containing storage metadata that must never reach the form.
    /// </summary>
    /// <param name="price">The daily rental price in integer CAD cents.</param>
    /// <returns>The public listing fixture used by request-form tests.</returns>
    internal static ListingDetails PublicListing(long price = 1250) => new(17, "Public camera", "Description", null, null, price, "Vancouver", null, null,
        DateTime.UnixEpoch, DateTime.UnixEpoch, DateTime.UnixEpoch, "Public owner", new[] {
            new ListingImageInfo(10, "private-container", "secret-blob", "image/png", "Other photo", 0, false),
            new ListingImageInfo(11, "private-container", "primary-blob", "image/jpeg", "Primary photo", 1, true) },
        new[] { new ListingAvailabilityPeriod(new(2026, 12, 1), new(2027, 1, 1)) },
        new[] { new ListingAvailabilityPeriod(new(2026, 12, 20), new(2026, 12, 21)) },
        Reviews: Array.Empty<ListingReview>());

    /// <summary>Creates a valid inclusive three-day period.</summary>
    internal static RentalRequestInputViewModel Input() => new() { FirstDay = new(2026, 12, 10), LastDay = new(2026, 12, 12),
        PickupTime = new(9, 30), ReturnTime = new(17, 45) };

    /// <summary>Provides a controller with the trusted principal and nonpersistent TempData.</summary>
    private RentalRequestsController Controller() => mvc.ConfigureController(new RentalRequestsController(listings, rentals), "RentalRequests", OwnerMvcTestContext.Principal("server-renter"));

    /// <summary>Simulates MVC's annotation validation for direct action invocation.</summary>
    private static void Validate(RentalRequestsController controller, RentalRequestInputViewModel input)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), results, true);
        foreach (var result in results)
        foreach (var field in result.MemberNames.DefaultIfEmpty(string.Empty)) controller.ModelState.AddModelError(field, result.ErrorMessage!);
    }

    /// <summary>GET maps only public display fields and never submits a rental request.</summary>
    [Fact]
    public async Task Get_PreparesSafeFormWithoutWrites()
    {
        var view = Assert.IsType<ViewResult>(await Controller().CreateAsync(17));
        Assert.Equal("Create", view.ViewName); Assert.Equal(200, view.StatusCode);
        var model = Assert.IsType<RentalRequestFormViewModel>(view.Model);
        Assert.Equal(17, model.Listing.ListingId); Assert.Equal("Public camera", model.Listing.Title);
        Assert.Equal(11, model.Listing.PrimaryImage!.ListingImageId);
        Assert.Equal("CA$12.50", model.Listing.DailyPrice.FormattedAmount);
        Assert.Equal("Vancouver", model.Listing.PickupArea);
        Assert.Equal(new DateOnly(2026, 12, 31), Assert.Single(model.Listing.AvailabilityWindows).LastIncludedDate);
        Assert.Null(model.FirstDay); Assert.Null(model.EstimatedTotal);
        Assert.Equal(0, rentals.Calls);
        var json = JsonSerializer.Serialize(model);
        Assert.DoesNotContain("private-container", json); Assert.DoesNotContain("secret-blob", json); Assert.DoesNotContain("OwnerId", json);
    }

    /// <summary>Both newly created and existing pending requests redirect to public Details with accurate localized feedback.</summary>
    [Theory]
    [InlineData(false, "RentalRequest.Submitted")]
    [InlineData(true, "RentalRequest.AlreadyPending")]
    public async Task Post_UsesServiceAndRedirectsWithoutClaimingReservation(bool repeat, string key)
    {
        rentals.Result = new(RentalRequestServiceStatus.Success, new RentalRequest { RentalRequestId = 81, RenterId = "private-renter" }, repeat, Array.Empty<RentalRequestError>());
        var controller = Controller(); var input = Input(); using var cancellation = new CancellationTokenSource();
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.CreateAsync(17, input, cancellation.Token));
        Assert.Equal("Details", redirect.ActionName); Assert.Equal("Listings", redirect.ControllerName); Assert.Equal(17, redirect.RouteValues!["id"]);
        Assert.Equal(SharedResource.Get(key), controller.TempData["RentalRequestFeedback"]);
        Assert.Equal("server-renter", rentals.Principal!.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        Assert.Equal(17, rentals.Input!.ListingId); Assert.Equal(new DateOnly(2026, 12, 13), rentals.Input.EndDate);
        Assert.Equal(input.PickupTime, rentals.Input.PickupTime); Assert.Equal(cancellation.Token, rentals.Token);
        Assert.Equal(1, rentals.Calls);
    }

    /// <summary>Calendar arithmetic handles one-day, month/year and leap-day periods with exact integer-cent display totals.</summary>
    [Theory]
    [InlineData(2026, 12, 10, 2026, 12, 10, 2026, 12, 11, 1)]
    [InlineData(2026, 11, 30, 2026, 12, 1, 2026, 12, 2, 2)]
    [InlineData(2026, 12, 31, 2027, 1, 1, 2027, 1, 2, 2)]
    [InlineData(2028, 2, 28, 2028, 2, 29, 2028, 3, 1, 2)]
    [InlineData(9999, 12, 30, 9999, 12, 30, 9999, 12, 31, 1)]
    public void Input_ConvertsInclusiveDatesAndFormatsEstimates(int sy, int sm, int sd, int ly, int lm, int ld, int ey, int em, int ed, int days)
    {
        var input = new RentalRequestInputViewModel { FirstDay = new(sy, sm, sd), LastDay = new(ly, lm, ld) };
        var mapped = input.ToServiceRequest(17); var form = new RentalRequestFormViewModel(PublicListing(), input);
        Assert.Equal(new DateOnly(ey, em, ed), mapped.EndDate); Assert.Equal(input.FirstDay, mapped.StartDate);
        Assert.Equal(days, form.RentalDays); Assert.Equal(days * 1250L, form.EstimatedTotal!.Cents);
        Assert.Equal(SharedResource.Get(days == 1 ? "RentalRequest.DurationOne" : "RentalRequest.DurationMany", days), form.DurationText);
        Assert.Equal(TimeOnly.MinValue, mapped.PickupTime); Assert.Null(form.EstimateError);
    }

    /// <summary>Invalid/unrepresentable dates remain in the form and do not invoke request creation.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("reverse")]
    [InlineData("minimum")]
    [InlineData("maximum")]
    public async Task Post_PreservesInvalidDateInputs(string scenario)
    {
        var input = scenario switch { "missing" => new RentalRequestInputViewModel(), "reverse" => Input(), "minimum" => Input(), _ => Input() };
        if (scenario == "reverse") input.LastDay = new(2026, 12, 9);
        if (scenario == "minimum") input.FirstDay = DateOnly.MinValue;
        if (scenario == "maximum") input.LastDay = DateOnly.MaxValue;
        var controller = Controller(); Validate(controller, input);
        var view = Assert.IsType<ViewResult>(await controller.CreateAsync(17, input));
        var model = Assert.IsType<RentalRequestFormViewModel>(view.Model);
        Assert.Equal(400, view.StatusCode); Assert.Equal(input.FirstDay, model.FirstDay); Assert.Equal(input.LastDay, model.LastDay);
        Assert.False(controller.ModelState.IsValid); Assert.Equal(0, rentals.Calls); Assert.Null(model.EstimatedTotal);
        Assert.Throws<InvalidOperationException>(() => input.ToServiceRequest(17));
    }

    /// <summary>All field/summary service failures retain entered values and status while resolving the shared resources at the MVC boundary.</summary>
    [Theory]
    [InlineData(RentalRequestServiceStatus.ValidationFailed, "StartDate", "RentalRequest.FutureStartRequired", "FirstDay", 400)]
    [InlineData(RentalRequestServiceStatus.ValidationFailed, "EndDate", "RentalRequest.PriceOverflow", "LastDay", 400)]
    [InlineData(RentalRequestServiceStatus.Conflict, "EndDate", "RentalRequest.OutsideAvailability", "LastDay", 409)]
    [InlineData(RentalRequestServiceStatus.Conflict, "EndDate", "RentalRequest.BlockedDates", "LastDay", 409)]
    [InlineData(RentalRequestServiceStatus.Conflict, "EndDate", "RentalRequest.ReservedDates", "LastDay", 409)]
    [InlineData(RentalRequestServiceStatus.Conflict, "DailyPriceCents", "RentalRequest.InvalidPrice", "", 409)]
    [InlineData(RentalRequestServiceStatus.PersistenceFailed, "", "RentalRequest.PersistenceUnconfirmed", "", 503)]
    [InlineData(RentalRequestServiceStatus.ConcurrencyFailed, "Status", "RentalRequest.ConcurrentChange", "", 409)]
    public async Task Post_MapsStructuredServiceErrors(RentalRequestServiceStatus status, string field, string key, string formField, int code)
    {
        rentals.Result = new(status, null, false, new[] { new RentalRequestError(field, key) });
        var controller = Controller(); var input = Input();
        var view = Assert.IsType<ViewResult>(await controller.CreateAsync(17, input));
        var model = Assert.IsType<RentalRequestFormViewModel>(view.Model);
        Assert.Equal(code, view.StatusCode); Assert.Equal(status, model.SubmissionStatus);
        Assert.Equal(input.FirstDay, model.FirstDay); Assert.Equal(input.LastDay, model.LastDay); Assert.Equal(input.ReturnTime, model.ReturnTime);
        Assert.Equal(SharedResource.Get(key), Assert.Single(controller.ModelState[formField]!.Errors).ErrorMessage);
    }

    /// <summary>Auth/self-rental and missing/nonpublic results return terminal responses without rendering private request information.</summary>
    [Theory]
    [InlineData(RentalRequestServiceStatus.Unauthenticated, "RentalRequest.SignInRequired", typeof(ChallengeResult))]
    [InlineData(RentalRequestServiceStatus.Forbidden, "RentalRequest.SelfRentalForbidden", typeof(ForbidResult))]
    [InlineData(RentalRequestServiceStatus.NotFound, "RentalRequest.ListingNotFound", typeof(NotFoundResult))]
    [InlineData(RentalRequestServiceStatus.Conflict, "RentalRequest.ListingNotPublished", typeof(NotFoundResult))]
    public async Task Post_HandlesTerminalResults(RentalRequestServiceStatus status, string key, Type expected)
    {
        rentals.Result = new(status, null, false, new[] { new RentalRequestError("ListingId", key) });
        Assert.IsType(expected, await Controller().CreateAsync(17, Input()));
    }

    /// <summary>Missing and unpublished projections are indistinguishable; invalid route IDs cannot submit requests.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    public async Task MissingListings_DoNotSubmit(int id)
    {
        listings.DetailsResult = ListingServiceResult<ListingDetails>.Failure(ListingServiceStatus.NotFound);
        Assert.IsType<NotFoundResult>(await Controller().CreateAsync(id));
        Assert.IsType<NotFoundResult>(await Controller().CreateAsync(id, Input()));
        Assert.Equal(0, rentals.Calls);
    }

    /// <summary>The maximum one-day integer-cent price remains representable without rounding.</summary>
    [Fact]
    public void Estimate_AllowsMaximumValidOneDayTotal()
    {
        var input = Input(); input.LastDay = input.FirstDay;
        var model = new RentalRequestFormViewModel(PublicListing(long.MaxValue), input);
        Assert.Equal(long.MaxValue, model.EstimatedTotal!.Cents);
        Assert.Null(model.EstimateError);
    }

    /// <summary>Missing public image metadata produces an optional fallback without inventing an image or exposing storage data.</summary>
    [Fact]
    public async Task Get_HandlesMissingImages()
    {
        listings.DetailsResult = ListingServiceResult<ListingDetails>.Success(PublicListing() with { Images = Array.Empty<ListingImageInfo>() });
        var form = Assert.IsType<RentalRequestFormViewModel>(Assert.IsType<ViewResult>(await Controller().CreateAsync(17)).Model);
        Assert.Null(form.Listing.PrimaryImage);
    }

    /// <summary>Read failures return localized dependency feedback without submitting a request.</summary>
    [Fact]
    public async Task Get_HandlesDependencyFailure()
    {
        listings.DetailsResult = ListingServiceResult<ListingDetails>.Failure(ListingServiceStatus.PersistenceFailed);
        var response = Assert.IsType<ObjectResult>(await Controller().CreateAsync(17));
        Assert.Equal(503, response.StatusCode);
        Assert.Equal(SharedResource.Get("RentalRequest.FormUnavailable"), Assert.IsType<ProblemDetails>(response.Value).Title);
        Assert.Equal(0, rentals.Calls);
    }

    /// <summary>Estimates tolerate overflow and invalid public price data without trusting or modifying financial terms.</summary>
    [Theory]
    [InlineData(long.MaxValue, "RentalRequest.PriceOverflow")]
    [InlineData(0L, "RentalRequest.InvalidPrice")]
    [InlineData(-1L, "RentalRequest.InvalidPrice")]
    public void Estimates_AreSafeAndResourceBacked(long price, string key)
    {
        var model = new RentalRequestFormViewModel(PublicListing(price), Input());
        Assert.Null(model.EstimatedTotal); Assert.Equal(key, model.EstimateErrorResourceKey); Assert.Equal(SharedResource.Get(key), model.EstimateError);
    }
}

/// <summary>Captures only rental creation, rejecting any accidental management/lifecycle call from this MVC task.</summary>
internal sealed class RentalCreationStub : IRentalRequestService
{
    public int Calls { get; private set; }
    public ClaimsPrincipal? Principal { get; private set; }
    public RentalRequestCreate? Input { get; private set; }
    public CancellationToken Token { get; private set; }
    public RentalRequestServiceResult Result { get; set; } = new(RentalRequestServiceStatus.Success, new RentalRequest(), false, Array.Empty<RentalRequestError>());
    /// <summary>Records the trusted principal and narrow date/time contract.</summary>
    public Task<RentalRequestServiceResult> CreateAsync(ClaimsPrincipal? user, RentalRequestCreate? details, CancellationToken cancellationToken = default)
    {
        Calls++; Principal = user; Input = details; Token = cancellationToken; return Task.FromResult(Result);
    }
    /// <summary>Rejects out-of-scope owner decisions.</summary>
    public Task<RentalRequestServiceResult> ApproveAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    /// <summary>Rejects out-of-scope owner decisions.</summary>
    public Task<RentalRequestServiceResult> DeclineAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    /// <summary>Rejects out-of-scope renter cancellation.</summary>
    public Task<RentalRequestServiceResult> CancelAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    /// <summary>Rejects out-of-scope owner handoff.</summary>
    public Task<RentalRequestServiceResult> ActivateAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    /// <summary>Rejects out-of-scope owner completion.</summary>
    public Task<RentalRequestServiceResult> CompleteAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
