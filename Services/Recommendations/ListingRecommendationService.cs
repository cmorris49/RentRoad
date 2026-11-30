using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models.Enums;
using RentRoad.Models;
using RentRoad.Services.Listings;

namespace RentRoad.Services.Recommendations;

/// <summary>
/// Supplies the existing Home section with authorized, bounded public recommendation cards.
/// </summary>
public interface IListingRecommendationService
{
    /// <summary>
    /// Selects private personalized or non-personalized fallback recommendations for the current visitor.
    /// </summary>
    /// <param name="user">The server-authenticated principal or anonymous visitor.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The bounded public card selection.</returns>
    Task<IReadOnlyList<ListingSummary>> GetAsync(ClaimsPrincipal? user, CancellationToken cancellationToken = default);
}

/// <summary>
/// Ranks bounded public card candidates from a user's private evidence without changing normal search ordering.
/// </summary>
/// <param name="database">The existing scoped listing and activity context.</param>
/// <param name="model">The database-independent probabilistic model.</param>
/// <param name="clock">The deterministic UTC prediction clock.</param>
/// <param name="options">The private evidence rollout configuration.</param>
/// <param name="logger">The safe operational logger.</param>
public sealed class ListingRecommendationService(ApplicationDbContext database, NaiveBayesCategoryModel model,
    TimeProvider clock, IOptions<RecommendationOptions> options, ILogger<ListingRecommendationService> logger) : IListingRecommendationService
{
    /// <summary>
    /// Reads only the current account's bounded history, falls back safely, and excludes the viewer's listings.
    /// </summary>
    /// <param name="user">The authenticated principal or anonymous visitor.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>Up to ten public listing summaries with deterministic ordering and category diversity.</returns>
    public async Task<IReadOnlyList<ListingSummary>> GetAsync(ClaimsPrincipal? user,
        CancellationToken cancellationToken = default)
    {
        var id = RecommendationHistory.UserId(user);
        var now = clock.GetUtcNow().UtcDateTime;
        var evidence = Array.Empty<CategoryObservation>();

        if (options.Value.Enabled && id is not null)
        {
            try
            {
                evidence = await database.UserActivities.AsNoTracking().Where(item => item.UserId == id
                        && item.Category != null && item.CreatedAtUtc <= now
                        && item.CreatedAtUtc >= now.AddDays(-RecommendationPolicy.RETENTION_DAYS))
                    .OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.UserActivityId)
                    .Take(RecommendationPolicy.MAX_HISTORY)
                    .Select(item => new CategoryObservation(item.Category!.Value, item.ActivityType, item.CreatedAtUtc))
                    .ToArrayAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Recommendation history was unavailable ({FailureType}).", exception.GetType().Name);
            }
        }

        try
        {
            var eligible = database.Listings.AsNoTracking().Where(item => item.Status == ListingStatus.Published
                && item.DailyPriceCents.HasValue && (id == null || item.OwnerId != id));
            var ids = await CandidateIds(eligible).ToArrayAsync(cancellationToken);
            var cards = await ListingService.ProjectSummaries(eligible.Where(item => ids.Contains(item.ListingId)))
                .ToArrayAsync(cancellationToken);
            var prediction = model.Predict(evidence, now);
            return Rank(cards, prediction.Ranking);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Recommended listings were unavailable ({FailureType}).", exception.GetType().Name);
            return [];
        }
    }

    /// <summary>
    /// Builds one SQL union with at most ten recent identities per category, preventing rare categories from starving.
    /// </summary>
    /// <param name="eligible">The caller's published, non-owned public scope.</param>
    /// <returns>The provider-translatable identity query with at most sixty candidate rows.</returns>
    private static IQueryable<int> CandidateIds(IQueryable<Listing> eligible)
    {
        var candidates = eligible.Where(_ => false).Select(item => item.ListingId);

        foreach (var category in Enum.GetValues<ListingCategory>())
        {
            var selected = category;
            candidates = candidates.Concat(eligible.Where(item => item.Category == selected
                    || selected == ListingCategory.Other && item.Category == null)
                .OrderByDescending(item => item.PublishedAtUtc ?? item.CreatedAtUtc)
                .ThenByDescending(item => item.ListingId).Take(RecommendationPolicy.RESULT_LIMIT)
                .Select(item => item.ListingId));
        }

        return candidates;
    }

    /// <summary>
    /// Uses category scores with newest-first ties and a soft category cap, filling remaining slots if needed.
    /// </summary>
    /// <param name="cards">The bounded, eligible public candidates.</param>
    /// <param name="probabilities">The normalized conservative category distribution.</param>
    /// <returns>A stable diverse collection with no duplicate listing identities.</returns>
    public static IReadOnlyList<ListingSummary> Rank(IEnumerable<ListingSummary> cards,
        IReadOnlyDictionary<ListingCategory, double> probabilities)
    {
        var ordered = cards.DistinctBy(item => item.ListingId)
            .OrderByDescending(item => probabilities[item.Category ?? ListingCategory.Other])
            .ThenByDescending(item => item.PublishedAtUtc ?? item.CreatedAtUtc)
            .ThenByDescending(item => item.ListingId).ToArray();
        var selected = new List<ListingSummary>();
        var counts = new Dictionary<ListingCategory, int>();

        foreach (var card in ordered)
        {
            var category = card.Category ?? ListingCategory.Other;
            var count = counts.GetValueOrDefault(category);

            if (count < RecommendationPolicy.PER_CATEGORY_LIMIT && selected.Count < RecommendationPolicy.RESULT_LIMIT)
            {
                selected.Add(card);
                counts[category] = count + 1;
            }
        }

        foreach (var card in ordered)
        {
            if (selected.Count < RecommendationPolicy.RESULT_LIMIT && selected.All(item => item.ListingId != card.ListingId))
            {
                selected.Add(card);
            }
        }

        return selected;
    }
}
