using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RentRoad.Services.Listings;
using RentRoad.Services.Reviews;
using RentRoad.Services.Messaging;
using RentRoad.Services.Recommendations;
using RentRoad.ViewModels.Listings;

namespace RentRoad.Controllers;

/// <summary>
/// Presents public listing projections through read-only MVC actions.
/// </summary>
[Route("listings")]
public sealed class ListingsController : Controller
{
    private readonly IListingService listings;
    private readonly IMessagingService messaging;
    private readonly IReviewService? reviews;
    private readonly RecommendationHistory? recommendationHistory;
    private readonly IReviewSummaryService? reviewSummaries;

    /// <summary>
    /// Initializes public browsing with the existing listing service.
    /// </summary>
    /// <param name="listings">The service used to retrieve and manage listing information.</param>
    /// <param name="messaging">The service used to authorize and access conversations and messages.</param>
    /// <param name="reviews">The registered review eligibility service; optional for callers that do not request authenticated review eligibility.</param>
    /// <param name="reviewSummaries">The optional cache-only AI summary reader.</param>
    /// <param name="recommendationHistory">The optional private category interaction recorder.</param>
    public ListingsController(
        IListingService listings,
        IMessagingService messaging,
        IReviewService? reviews = null,
        IReviewSummaryService? reviewSummaries = null,
        RecommendationHistory? recommendationHistory = null)
    {
        this.listings = listings;
        this.recommendationHistory = recommendationHistory;
        this.messaging = messaging;
        this.reviews = reviews;
        this.reviewSummaries = reviewSummaries;
    }

    /// <summary>
    /// Browses or searches published listings, retaining inputs and field errors for the future Index view.
    /// </summary>
    /// <param name="input">The public search filters and pagination inputs.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [AllowAnonymous]
    [HttpGet("")]
    public async Task<IActionResult> IndexAsync(
        [FromQuery(Name = "")] ListingSearchInputViewModel? input = null,
        CancellationToken cancellationToken = default)
    {
        input ??= new ListingSearchInputViewModel();

        if (!ModelState.IsValid)
        {
            return InvalidSearch(input);
        }

        var result = await listings.SearchPublishedAsync(input.ToServiceParameters(), cancellationToken);

        if (result.Status == ListingServiceStatus.ValidationFailed)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(error.Field, error.Message);
            }

            return InvalidSearch(input);
        }

        if (!result.IsSuccess)
        {
            return Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: SharedResource.Get("Validation.ListingsUnavailable"));
        }

        if (recommendationHistory is not null && RecommendationHistory.IsNavigation(Request)
            && input.PageNumber == 1 && RecommendationHistory.SearchCategory(input.Category, input.SearchText) is { } category)
        {
            await recommendationHistory.RecordSearchAsync(User, category, cancellationToken);
        }

        return View("Index", new ListingSearchResultsViewModel(input, result.Value!));
    }

    /// <summary>
    /// Displays a published listing, returning the same not-found response for missing and nonpublic records.
    /// </summary>
    /// <param name="id">The identifier of the listing selected by the route.</param>
    /// <param name="cancellationToken">The token used to cancel the operation.</param>
    /// <param name="conversationId">The optional conversation identifier supplied by the request.</param>
    /// <returns>A task containing the MVC response for the operation.</returns>
    [AllowAnonymous]
    [HttpGet("{id:int}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DetailsAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken = default,
        [FromQuery] int? conversationId = null)
    {
        if (!ModelState.IsValid)
        {
            return ValidationProblem(modelStateDictionary: ModelState, title: SharedResource.Get("Validation.Summary"));
        }

        var result = await listings.GetPublishedDetailsAsync(id, cancellationToken);

        if (result.Status == ListingServiceStatus.NotFound)
        {
            return NotFound();
        }

        if (result.Status == ListingServiceStatus.ValidationFailed)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(nameof(id), error.Message);
            }

            return ValidationProblem(modelStateDictionary: ModelState, title: SharedResource.Get("Validation.Summary"));
        }

        if (!result.IsSuccess)
        {
            return Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: SharedResource.Get("ListingFeedback.TheListingCouldNotBeLoaded"));
        }

        int? returnConversationId = null;

        if (conversationId > 0 && User.Identity?.IsAuthenticated == true)
        {
            var conversation = await messaging.GetConversationAsync(conversationId.Value, User, cancellationToken);

            if (conversation.IsSuccess && conversation.Value?.ListingId == id)
            {
                returnConversationId = conversation.Value.ConversationId;
            }
        }

        if (recommendationHistory is not null && RecommendationHistory.IsNavigation(Request))
        {
            await recommendationHistory.RecordViewAsync(User, id, cancellationToken);
        }

        var similar = await listings.GetSimilarListingsAsync(id, cancellationToken);

        return View(
            "Details",
            ListingDetailsViewModel.FromResult(result.Value!) with
            {
                EligibleReviewRentals = reviews is null ? Array.Empty<ReviewRentalChoice>()
                    : await reviews.GetEligibleRentalsAsync(id, User, cancellationToken),
                AiReviewSummary = reviewSummaries is null ? null
                    : await reviewSummaries.GetSummaryAsync(id, cancellationToken),
                ReturnConversationId = returnConversationId,
                IsOwnedByViewer = await listings.IsOwnedByAsync(id, User, cancellationToken),
                SimilarListings = similar.Select(ListingSummaryViewModel.FromResult).ToArray()
            });
    }

    /// <summary>
    /// Returns invalid search inputs without querying listings or manufacturing a successful empty result page.
    /// </summary>
    /// <param name="input">The public search filters and pagination inputs.</param>
    /// <returns>The view response with its model and HTTP status.</returns>
    private ViewResult InvalidSearch(ListingSearchInputViewModel input)
    {
        var result = View("Index", new ListingSearchResultsViewModel(input));

        result.StatusCode = StatusCodes.Status400BadRequest;
        return result;
    }
}
