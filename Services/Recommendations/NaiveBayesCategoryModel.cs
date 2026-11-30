using RentRoad.Models.Enums;

namespace RentRoad.Services.Recommendations;

/// <summary>
/// Represents category evidence without listing identifiers, search text or account data.
/// </summary>
/// <param name="Category">The observed category.</param>
/// <param name="Type">The search or view token type.</param>
/// <param name="AtUtc">The event time used for decay.</param>
public sealed record CategoryObservation(ListingCategory Category, UserActivityType Type, DateTime AtUtc);

/// <summary>
/// Contains normalized category posteriors and conservative ranking probabilities for sparse evidence.
/// </summary>
/// <param name="Posterior">The normalized weighted Naïve Bayes posterior.</param>
/// <param name="Ranking">The posterior blended toward the uniform cold-start distribution.</param>
/// <param name="EffectiveEvidence">The total recent evidence weight.</param>
public sealed record CategoryPrediction(IReadOnlyDictionary<ListingCategory, double> Posterior,
    IReadOnlyDictionary<ListingCategory, double> Ranking, double EffectiveEvidence);

/// <summary>
/// Implements a weighted multinomial Naïve Bayes model with transparent assumed likelihood pseudocounts.
/// </summary>
public sealed class NaiveBayesCategoryModel
{
    private const double ALPHA = 1;
    private const double MATCHED_SEARCH_COUNT = 8;
    private const double MATCHED_VIEW_COUNT = 4;
    private const double OTHER_TOKEN_COUNT = 1;
    private static readonly ListingCategory[] categories = Enum.GetValues<ListingCategory>();

    /// <summary>
    /// Uses equal smoothed class pseudocounts because labelled user preferences do not exist.
    /// </summary>
    /// <returns>The uniform, strictly positive class prior.</returns>
    public double Prior() => ALPHA / (categories.Length * ALPHA);

    /// <summary>
    /// Normalizes assumed token counts with Laplace smoothing over the complete search/view-category vocabulary.
    /// </summary>
    /// <param name="preferred">The hypothesized preferred category class.</param>
    /// <param name="observed">The observed token category.</param>
    /// <param name="type">The observed token type.</param>
    /// <returns>The strictly positive conditional token likelihood.</returns>
    public double Likelihood(ListingCategory preferred, ListingCategory observed, UserActivityType type)
    {
        if (!Enum.IsDefined(preferred) || !Enum.IsDefined(observed) || !Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(observed));
        }

        var count = preferred == observed
            ? type == UserActivityType.Search ? MATCHED_SEARCH_COUNT : MATCHED_VIEW_COUNT
            : OTHER_TOKEN_COUNT;
        var rowTotal = MATCHED_SEARCH_COUNT + MATCHED_VIEW_COUNT + 2 * (categories.Length - 1) * OTHER_TOKEN_COUNT;
        return (count + ALPHA) / (rowTotal + 2 * categories.Length * ALPHA);
    }

    /// <summary>
    /// Calculates decayed log likelihoods, normalizes with log-sum-exp and blends sparse evidence toward the prior.
    /// </summary>
    /// <param name="observations">Structured observations; duplicates and old/future events are ignored.</param>
    /// <param name="nowUtc">The deterministic prediction time.</param>
    /// <returns>The category posterior and conservatively blended ranking distribution.</returns>
    public CategoryPrediction Predict(IEnumerable<CategoryObservation> observations, DateTime nowUtc)
    {
        var recent = observations.Where(item => Enum.IsDefined(item.Category) && Enum.IsDefined(item.Type)
                && item.AtUtc <= nowUtc && item.AtUtc >= nowUtc.AddDays(-RecommendationPolicy.RETENTION_DAYS))
            .GroupBy(item => (item.Category, item.Type, item.AtUtc.Date))
            .Select(group => group.OrderByDescending(item => item.AtUtc).First())
            .OrderByDescending(item => item.AtUtc).ThenBy(item => item.Category).ThenBy(item => item.Type)
            .Take(RecommendationPolicy.MAX_HISTORY).ToArray();
        var scores = categories.ToDictionary(category => category, _ => Math.Log(Prior()));
        var effective = 0d;

        foreach (var item in recent)
        {
            var weight = Math.Pow(0.5, (nowUtc - item.AtUtc).TotalDays / RecommendationPolicy.HALF_LIFE_DAYS);
            effective += weight;

            foreach (var category in categories)
            {
                scores[category] += weight * Math.Log(Likelihood(category, item.Category, item.Type));
            }
        }

        var maximum = scores.Values.Max();
        var exponentials = scores.ToDictionary(pair => pair.Key, pair => Math.Exp(pair.Value - maximum));
        var denominator = exponentials.Values.Sum();
        var posterior = exponentials.ToDictionary(pair => pair.Key, pair => pair.Value / denominator);
        var blend = effective / (effective + RecommendationPolicy.BLEND_STRENGTH);
        var ranking = posterior.ToDictionary(pair => pair.Key, pair => blend * pair.Value + (1 - blend) * Prior());
        return new(posterior, ranking, effective);
    }
}
