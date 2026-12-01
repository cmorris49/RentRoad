using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using RentRoad.Controllers;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Checks MVC adaptation independently of the existing authoritative lifecycle service tests.</summary>
public sealed class RentalManagementMvcTests
{
    /// <summary>All transition adapters forward only the route ID, current principal and cancellation, distinguishing repeats.</summary>
    [Theory]
    [InlineData("approve", false)] [InlineData("approve", true)]
    [InlineData("decline", false)] [InlineData("decline", true)]
    [InlineData("cancel", false)] [InlineData("cancel", true)]
    [InlineData("activate", false)] [InlineData("activate", true)]
    [InlineData("complete", false)] [InlineData("complete", true)]
    public async Task Transitions_DelegateAndReturnToHistory(string action, bool repeated)
    {
        using var mvc = new OwnerMvcTestContext(); var stub = new RentalManagementStub { Result = Success(repeated) };
        var controller = mvc.ConfigureController(new RentalsController(stub, stub), "Rentals");
        using var cancellation = new CancellationTokenSource();
        var result = Assert.IsType<RedirectToActionResult>(await Invoke(controller, action, 17, cancellation.Token));
        Assert.Equal("Transactions", result.ActionName); Assert.Equal(action == "cancel" ? "renting" : "incoming", result.RouteValues!["tab"]); Assert.Null(result.ControllerName);
        Assert.Equal(1, result.RouteValues!["pageNumber"]); Assert.Equal(20, result.RouteValues["pageSize"]);
        Assert.Equal(action, stub.Operation); Assert.Equal(17, stub.Id); Assert.Same(controller.User, stub.Principal); Assert.Equal(cancellation.Token, stub.Token);
        var key = "RentalManagement." + char.ToUpperInvariant(action[0]) + action[1..] + (repeated ? "Repeated" : "Succeeded");
        Assert.Equal(SharedResource.Get(key), controller.TempData["RentalManagementFeedback"]); Assert.NotEqual(key, controller.TempData["RentalManagementFeedback"]);
    }

    /// <summary>Service failures preserve terminal privacy results and redirect other outcomes with one-time error feedback.</summary>
    [Theory]
    [InlineData(RentalRequestServiceStatus.Unauthenticated, 401)]
    [InlineData(RentalRequestServiceStatus.Forbidden, 403)]
    [InlineData(RentalRequestServiceStatus.NotFound, 404)]
    [InlineData(RentalRequestServiceStatus.ValidationFailed, 400)]
    [InlineData(RentalRequestServiceStatus.Conflict, 409)]
    [InlineData(RentalRequestServiceStatus.ConcurrencyFailed, 409)]
    [InlineData(RentalRequestServiceStatus.PersistenceFailed, 503)]
    public async Task Transitions_MapFailuresToSafeFeedback(RentalRequestServiceStatus status, int expected)
    {
        using var mvc = new OwnerMvcTestContext();
        foreach (var action in new[] { "approve", "decline", "cancel", "activate", "complete" })
        {
            var stub = new RentalManagementStub { Result = new(status, null, false, new[] { new RentalRequestError("Status", "RentalRequest.InvalidTransition") }) };
            var controller = mvc.ConfigureController(new RentalsController(stub, stub), "Rentals");
            var result = await Invoke(controller, action, 17);
            if (expected == 401) Assert.IsType<ChallengeResult>(result);
            else if (expected == 403) Assert.IsType<ForbidResult>(result);
            else if (expected == 404) Assert.IsType<NotFoundResult>(result);
            else
            {
                var redirect = Assert.IsType<RedirectToActionResult>(result);
                Assert.Equal("Transactions", redirect.ActionName); Assert.Equal(action == "cancel" ? "renting" : "incoming", redirect.RouteValues!["tab"]);
                Assert.Equal(SharedResource.Get("RentalRequest.InvalidTransition"), controller.TempData["RentalManagementError"]);
                Assert.False(controller.TempData.ContainsKey("RentalManagementFeedback"));
            }
            if (expected is 401 or 403 or 404) Assert.Empty(controller.TempData);
        }
    }

    /// <summary>Bad route IDs cannot reach a lifecycle operation.</summary>
    [Theory]
    [InlineData("approve")] [InlineData("decline")] [InlineData("cancel")] [InlineData("activate")] [InlineData("complete")]
    public async Task InvalidId_DoesNotCallService(string action)
    {
        using var mvc = new OwnerMvcTestContext(); var stub = new RentalManagementStub();
        var controller = mvc.ConfigureController(new RentalsController(stub, stub), "Rentals");
        Assert.Equal(400, Assert.IsType<ObjectResult>(await Invoke(controller, action, 0)).StatusCode); Assert.Null(stub.Operation);
    }

    /// <summary>History views map safe service pages, keep page context and reuse snapshot prices and localized labels.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Reads_MapFutureViewsAndPagination(bool incoming)
    {
        using var mvc = new OwnerMvcTestContext(); var stub = new RentalManagementStub();
        var controller = mvc.ConfigureController(new RentalsController(stub, stub), "Rentals");
        using var cancellation = new CancellationTokenSource();
        var view = Assert.IsType<ViewResult>(incoming ? await controller.IncomingAsync(2, 3, cancellation.Token) : await controller.MineAsync(2, 3, cancellation.Token));
        Assert.Equal("Transactions", view.ViewName);
        var model = Assert.IsType<RentalManagementViewModel>(view.Model);
        Assert.Equal(incoming, model.IsIncoming); Assert.Equal(2, model.PageNumber); Assert.Equal(3, model.PageSize); Assert.Equal(4, model.TotalPages);
        Assert.True(model.HasPreviousPage); Assert.True(model.HasNextPage);
        Assert.Equal(new RentalHistoryParameters(2, 3), stub.Parameters); Assert.Same(controller.User, stub.Principal); Assert.Equal(cancellation.Token, stub.Token);
        var item = Assert.Single(model.Rentals);
        Assert.Equal(new DateOnly(2026, 12, 10), item.FirstDay); Assert.Equal(item.FirstDay, item.LastDay); Assert.Equal(1, item.RentalDays);
        Assert.Equal("CA$12.50", item.DailyPrice.FormattedAmount); Assert.Equal("CA$12.50", item.TotalPrice.FormattedAmount);
        Assert.Equal("1 rental day", item.DurationText); Assert.NotEqual("RentalManagement.Mine", model.Heading);
        Assert.Equal(DateTime.UnixEpoch, item.CreatedAtUtc); Assert.Equal(DateTime.UnixEpoch, item.DecisionAtUtc); Assert.Null(item.CompletedAtUtc);
        Assert.Null(item.ReviewRating);
        Assert.Null(item.ReviewComment);
        Assert.False(item.CanReview);
    }

    /// <summary>Query-binding errors are rejected instead of treating malformed pagination as defaults.</summary>
    [Fact]
    public async Task InvalidQueryBinding_DoesNotReadHistory()
    {
        using var mvc = new OwnerMvcTestContext(); var stub = new RentalManagementStub();
        var controller = mvc.ConfigureController(new RentalsController(stub, stub), "Rentals"); controller.ModelState.AddModelError("pageNumber", "invalid");
        Assert.Equal(400, Assert.IsType<ObjectResult>(await controller.MineAsync()).StatusCode);
        Assert.Equal(400, Assert.IsType<ObjectResult>(await controller.IncomingAsync()).StatusCode); Assert.Null(stub.Operation);
    }

    /// <summary>Every persisted status has a shared localized display label.</summary>
    [Theory]
    [InlineData(RentalStatus.Pending)] [InlineData(RentalStatus.Approved)] [InlineData(RentalStatus.Declined)]
    [InlineData(RentalStatus.Active)] [InlineData(RentalStatus.Completed)] [InlineData(RentalStatus.Cancelled)]
    public void StatusLabels_AreResourceBacked(RentalStatus status)
    {
        var item = RentalManagementStub.Item() with { Status = status, ListingTitle = null };
        var model = new RentalManagementItemViewModel(item);
        Assert.Equal(SharedResource.Get("RentalStatus." + status), model.StatusText); Assert.NotEqual("RentalStatus." + status, model.StatusText);
        Assert.Equal(SharedResource.Get("MyListings.Untitled"), model.ListingTitle);
    }

    /// <summary>Invokes the real MVC action selected by the test without using a client-supplied target state.</summary>
    internal static Task<IActionResult> Invoke(RentalsController controller, string action, int id, CancellationToken token = default) => action switch
    {
        "approve" => controller.ApproveAsync(id, token), "decline" => controller.DeclineAsync(id, token), "cancel" => controller.CancelAsync(id, token),
        "activate" => controller.ActivateAsync(id, token), "complete" => controller.CompleteAsync(id, token), _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    /// <summary>Supplies a confirmed result whose entity must never become an MVC response payload.</summary>
    internal static RentalRequestServiceResult Success(bool repeated = false) => new(RentalRequestServiceStatus.Success,
        new RentalRequest { RentalRequestId = 17, RenterId = "secret-id" }, false, Array.Empty<RentalRequestError>()) { AlreadyApplied = repeated };
}

/// <summary>Captures only contracts and returns safe pages for isolated adapter and HTTP tests.</summary>
internal sealed class RentalManagementStub : IRentalRequestService, IRentalManagementReadService
{
    public string? Operation { get; private set; }
    public int Id { get; private set; }
    public ClaimsPrincipal? Principal { get; private set; }
    public CancellationToken Token { get; private set; }
    public RentalHistoryParameters? Parameters { get; private set; }
    public RentalRequestServiceResult Result { get; set; } = RentalManagementMvcTests.Success();
    public RentalHistoryResult? HistoryResult { get; set; }

    /// <summary>
    /// Provides an approved, unreviewed rental with one-day immutable price snapshots.
    /// </summary>
    /// <returns>The public history fixture with no review eligibility.</returns>
    internal static RentalHistoryItem Item() => new(17, 1, "Public rental title", new(11, "Public alt"), "Public display name", 1250, 1250,
        new(2026, 12, 10), new(2026, 12, 11), new(9, 30), new(17, 45), RentalStatus.Approved,
        DateTime.UnixEpoch, DateTime.UnixEpoch, null, ReviewRating: null, ReviewComment: null,
        Actions: new(true, false, false, false, false)) { IsListingPublic = true, CanReview = false };
    /// <summary>Records a transition's trusted arguments.</summary>
    private Task<RentalRequestServiceResult> Capture(string action, int id, ClaimsPrincipal? principal, CancellationToken token)
    { Operation = action; Id = id; Principal = principal; Token = token; return Task.FromResult(Result); }
    /// <summary>Records scoped history arguments without interpreting participant identifiers.</summary>
    private Task<RentalHistoryResult> Read(string action, ClaimsPrincipal? principal, RentalHistoryParameters parameters, CancellationToken token)
    {
        Operation = action; Principal = principal; Parameters = parameters; Token = token;
        return Task.FromResult(HistoryResult ?? new(RentalRequestServiceStatus.Success, new(new[] { Item() }, 10, parameters.PageNumber, parameters.PageSize), Array.Empty<RentalRequestError>()));
    }
    /// <summary>Supplies a renter history page.</summary>
    public Task<RentalHistoryResult> GetMineAsync(ClaimsPrincipal? user, RentalHistoryParameters parameters, CancellationToken cancellationToken = default) => Read("mine", user, parameters, cancellationToken);
    /// <summary>Supplies an owner history page.</summary>
    public Task<RentalHistoryResult> GetIncomingAsync(ClaimsPrincipal? user, RentalHistoryParameters parameters, CancellationToken cancellationToken = default) => Read("incoming", user, parameters, cancellationToken);
    /// <summary>Captures approval.</summary>
    public Task<RentalRequestServiceResult> ApproveAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => Capture("approve", requestId, user, cancellationToken);
    /// <summary>Captures decline.</summary>
    public Task<RentalRequestServiceResult> DeclineAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => Capture("decline", requestId, user, cancellationToken);
    /// <summary>Captures cancellation.</summary>
    public Task<RentalRequestServiceResult> CancelAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => Capture("cancel", requestId, user, cancellationToken);
    /// <summary>Captures activation.</summary>
    public Task<RentalRequestServiceResult> ActivateAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => Capture("activate", requestId, user, cancellationToken);
    /// <summary>Captures completion.</summary>
    public Task<RentalRequestServiceResult> CompleteAsync(int requestId, ClaimsPrincipal? user, CancellationToken cancellationToken = default) => Capture("complete", requestId, user, cancellationToken);
    /// <summary>Fails if management accidentally invokes request creation.</summary>
    public Task<RentalRequestServiceResult> CreateAsync(ClaimsPrincipal? user, RentalRequestCreate? details, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
