using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Rentals;

namespace RentRoad.Controllers;

/// <summary>
/// Adapts scoped rental histories and authoritative lifecycle operations to authenticated MVC.
/// </summary>
[Authorize]
[Route("rentals")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RentalsController : Controller
{
    private readonly IRentalManagementReadService history;
    private readonly IRentalRequestService rentals;

    /// <summary>
    /// Initializes participant-scoped reads and existing transactional lifecycle operations.
    /// </summary>
    /// <param name="history">The service used to retrieve participant-scoped rental histories.</param>
    /// <param name="rentals">The service used to submit requests and perform rental lifecycle operations.</param>
    public RentalsController(IRentalManagementReadService history, IRentalRequestService rentals)
    {
        this.history = history;
        this.rentals = rentals;
    }

    /// <summary>
    /// Displays one participant-scoped rental tab using bookmarkable MVC navigation.
    /// </summary>
    /// <param name="tab">The requested tab; unknown values select My Rentals.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="requestId">The optional rental to focus after participant authorization.</param>
    /// <returns>The unified page containing only the selected tab's authorized history.</returns>
    [HttpGet("transactions")]
    public Task<IActionResult> TransactionsAsync(
        [FromQuery] string? tab = null,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        CancellationToken cancellationToken = default,
        [FromQuery] int? requestId = null)
    {
        return string.Equals(tab, "incoming", StringComparison.OrdinalIgnoreCase)
            ? IncomingAsync(pageNumber, pageSize, cancellationToken, requestId)
            : MineAsync(pageNumber, pageSize, cancellationToken, requestId);
    }

    /// <summary>
    /// Preserves the legacy My Rentals route using the unified page and current renter's history.
    /// </summary>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="requestId">The optional rental to focus after participant authorization.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpGet("mine")]
    public async Task<IActionResult> MineAsync(
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        CancellationToken cancellationToken = default,
        [FromQuery] int? requestId = null) =>
        !ModelState.IsValid
            ? InvalidPagination()
            : HistoryView(await history.GetMineAsync(User, new(pageNumber, pageSize) { RequestId = requestId }, cancellationToken), false, requestId);

    /// <summary>
    /// Preserves the legacy Incoming Requests route using the unified page and current owner's history.
    /// </summary>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="requestId">The optional rental to focus after participant authorization.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpGet("incoming")]
    public async Task<IActionResult> IncomingAsync(
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        CancellationToken cancellationToken = default,
        [FromQuery] int? requestId = null) =>
        !ModelState.IsValid
            ? InvalidPagination()
            : HistoryView(await history.GetIncomingAsync(User, new(pageNumber, pageSize) { RequestId = requestId }, cancellationToken), true, requestId);

    /// <summary>
    /// Delegates owner approval, including transactional availability revalidation, to the existing service.
    /// </summary>
    /// <param name="id">The identifier of the rental request selected by the route.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="focus">Whether to retain a single authorized rental as the navigation context.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpPost("{id:int}/approve")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> ApproveAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken = default,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        [FromQuery] bool focus = false) =>
        TransitionAsync(id, rentals.ApproveAsync, "Approve", true, pageNumber, pageSize, focus, cancellationToken);

    /// <summary>
    /// Delegates owner decline without changing other pending requests.
    /// </summary>
    /// <param name="id">The identifier of the rental request selected by the route.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="focus">Whether to retain a single authorized rental as the navigation context.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpPost("{id:int}/decline")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> DeclineAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken = default,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        [FromQuery] bool focus = false) =>
        TransitionAsync(id, rentals.DeclineAsync, "Decline", true, pageNumber, pageSize, focus, cancellationToken);

    /// <summary>
    /// Delegates renter cancellation and its UTC-date cutoff to the existing service.
    /// </summary>
    /// <param name="id">The identifier of the rental request selected by the route.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="focus">Whether to retain a single authorized rental as the navigation context.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpPost("{id:int}/cancel")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> CancelAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken = default,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        [FromQuery] bool focus = false) =>
        TransitionAsync(id, rentals.CancelAsync, "Cancel", false, pageNumber, pageSize, focus, cancellationToken);

    /// <summary>
    /// Delegates owner activation, preserving overdue handling and the existing listing lock.
    /// </summary>
    /// <param name="id">The identifier of the rental request selected by the route.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="focus">Whether to retain a single authorized rental as the navigation context.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpPost("{id:int}/activate")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> ActivateAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken = default,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        [FromQuery] bool focus = false) =>
        TransitionAsync(id, rentals.ActivateAsync, "Activate", true, pageNumber, pageSize, focus, cancellationToken);

    /// <summary>
    /// Delegates owner completion without altering stored rental terms.
    /// </summary>
    /// <param name="id">The identifier of the rental request selected by the route.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="focus">Whether to retain a single authorized rental as the navigation context.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [HttpPost("{id:int}/complete")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> CompleteAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken = default,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = RentalHistoryParameters.DEFAULT_PAGE_SIZE,
        [FromQuery] bool focus = false) =>
        TransitionAsync(id, rentals.CompleteAsync, "Complete", true, pageNumber, pageSize, focus, cancellationToken);

    /// <summary>
    /// Delegates route identifiers and the principal, then redirects with one-time feedback and bounded page context.
    /// </summary>
    /// <param name="id">The identifier of the rental request selected by the route.</param>
    /// <param name="operation">The rental lifecycle service operation to execute.</param>
    /// <param name="action">The rental action name used to select localized success feedback.</param>
    /// <param name="incoming">Whether the response belongs to owner incoming requests rather than renter history.</param>
    /// <param name="pageNumber">The requested one-based page number.</param>
    /// <param name="pageSize">The requested number of records per page.</param>
    /// <param name="focus">Whether to retain the authorized route rental in the resulting tab.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    private async Task<IActionResult> TransitionAsync(
        int id,
        Func<int, System.Security.Claims.ClaimsPrincipal?, CancellationToken, Task<RentalRequestServiceResult>> operation,
        string action,
        bool incoming,
        int pageNumber,
        int pageSize,
        bool focus,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || id <= 0)
        {
            return Failure(
                RentalRequestServiceStatus.ValidationFailed,
                new[] { new RentalRequestError(string.Empty, "RentalRequest.InvalidRequestId") });
        }

        TempData.Remove("RentalManagementFeedback");
        TempData.Remove("RentalManagementError");
        var result = await operation(id, User, cancellationToken);

        if (result.Status is RentalRequestServiceStatus.Unauthenticated
            or RentalRequestServiceStatus.Forbidden or RentalRequestServiceStatus.NotFound)
        {
            return Failure(result.Status, result.Errors);
        }

        if (result.IsSuccess)
        {
            TempData["RentalManagementFeedback"] =
                SharedResource.Get($"RentalManagement.{action}{(result.AlreadyApplied ? "Repeated" : "Succeeded")}");
        }
        else
        {
            TempData["RentalManagementError"] = result.Errors.Count == 0
                ? SharedResource.Get("RentalRequest.DecisionUnconfirmed")
                : string.Join(" ", result.Errors.Select(error => error.Message));
        }

        var validContext = pageNumber > 0 && pageSize > 0 && pageSize <= RentalHistoryParameters.MAX_PAGE_SIZE
            && ((long)pageNumber - 1) * pageSize <= int.MaxValue;

        return RedirectToAction(
            "Transactions",
            null,
            new
            {
                tab = incoming ? "incoming" : "renting",
                pageNumber = validContext ? pageNumber : 1,
                pageSize = validContext ? pageSize : RentalHistoryParameters.DEFAULT_PAGE_SIZE,
                requestId = focus ? (int?)id : null
            },
            $"rental-{id}");
    }

    /// <summary>
    /// Renders scoped histories or safe read failures without mistaking dependency errors for an empty result.
    /// </summary>
    /// <param name="result">The service result to translate into a response.</param>
    /// <param name="incoming">Whether the response belongs to owner incoming requests rather than renter history.</param>
    /// <param name="requestId">The optional participant-authorized rental to highlight.</param>
    /// <returns>The MVC response for the operation's outcome.</returns>
    private IActionResult HistoryView(RentalHistoryResult result, bool incoming, int? requestId)
    {
        if (result.Status is RentalRequestServiceStatus.Unauthenticated
            or RentalRequestServiceStatus.Forbidden or RentalRequestServiceStatus.NotFound)
        {
            return Failure(result.Status, result.Errors);
        }

        var model = new RentalManagementViewModel(
            result.Value,
            incoming,
            result.Errors.Select(error => error.Message).ToArray())
        {
            FocusedRequestId = requestId
        };

        ViewData["Title"] = model.PageTitle;
        var view = View("Transactions", model);

        if (!result.IsSuccess)
        {
            view.StatusCode = result.Status == RentalRequestServiceStatus.ValidationFailed
                ? StatusCodes.Status400BadRequest
                : StatusCodes.Status503ServiceUnavailable;
        }

        return view;
    }

    /// <summary>
    /// Returns localized pagination feedback without accepting malformed query values as defaults.
    /// </summary>
    /// <returns>The MVC response for the operation's outcome.</returns>
    private IActionResult InvalidPagination() =>
        Failure(
            RentalRequestServiceStatus.ValidationFailed,
            new[] { new RentalRequestError(string.Empty, "RentalManagement.InvalidPagination") });

    /// <summary>
    /// Preserves opaque missing/unauthorized results and safe HTTP feedback without exposing entities or diagnostics.
    /// </summary>
    /// <param name="status">The service outcome to translate into an MVC response.</param>
    /// <param name="errors">The validation or operation errors returned by the service.</param>
    /// <returns>The MVC response for the operation's outcome.</returns>
    private IActionResult Failure(RentalRequestServiceStatus status, IReadOnlyList<RentalRequestError> errors)
    {
        if (status == RentalRequestServiceStatus.Unauthenticated)
        {
            return Challenge();
        }

        if (status == RentalRequestServiceStatus.Forbidden)
        {
            return Forbid();
        }

        if (status == RentalRequestServiceStatus.NotFound)
        {
            return NotFound();
        }

        var statusCode = status switch
        {
            RentalRequestServiceStatus.ValidationFailed => StatusCodes.Status400BadRequest,
            RentalRequestServiceStatus.Conflict or RentalRequestServiceStatus.ConcurrencyFailed =>
                StatusCodes.Status409Conflict,
            _ => StatusCodes.Status503ServiceUnavailable
        };

        return Problem(
            statusCode: statusCode,
            title: SharedResource.Get("Common.ActionFailed"),
            detail: errors.Count == 0
                ? SharedResource.Get("RentalManagement.ReadUnavailable")
                : string.Join(" ", errors.Select(error => error.Message)));
    }
}
