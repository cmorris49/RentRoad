using RentRoad.Models.Enums;
using RentRoad.Services.Recommendations;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies the documented assumed multinomial model independently of HTTP and database infrastructure.
/// </summary>
public sealed class NaiveBayesRecommendationTests
{
    private readonly NaiveBayesCategoryModel model = new();
    private static readonly DateTime now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Checks the uniform smoothed prior and the complete normalized likelihood vocabulary for every class.</summary>
    [Theory]
    [InlineData(ListingCategory.Tools)]
    [InlineData(ListingCategory.Cameras)]
    [InlineData(ListingCategory.Electronics)]
    [InlineData(ListingCategory.CampingGear)]
    [InlineData(ListingCategory.SportsEquipment)]
    [InlineData(ListingCategory.Other)]
    public void PriorAndConditionalRows_ArePositiveAndNormalized(ListingCategory category)
    {
        Assert.Equal(1d / 6, model.Prior(), 12);
        var row = Enum.GetValues<ListingCategory>().SelectMany(observed => Enum.GetValues<UserActivityType>()
            .Select(type => model.Likelihood(category, observed, type))).ToArray();
        Assert.All(row, value => Assert.InRange(value, double.Epsilon, 1));
        Assert.Equal(1, row.Sum(), 12);
        Assert.Equal(9d / 34, model.Likelihood(category, category, UserActivityType.Search), 12);
        Assert.Equal(5d / 34, model.Likelihood(category, category, UserActivityType.View), 12);
        var other = Enum.GetValues<ListingCategory>().First(value => value != category);
        Assert.Equal(2d / 34, model.Likelihood(category, other, UserActivityType.View), 12);
    }

    /// <summary>Verifies a hand-computed one-token posterior and conservative sparse-history blending.</summary>
    [Theory]
    [InlineData(UserActivityType.View, 1d / 3)]
    [InlineData(UserActivityType.Search, 9d / 19)]
    public void SingleObservation_MatchesBayesCalculation(UserActivityType type, double expected)
    {
        var prediction = model.Predict([new(ListingCategory.Cameras, type, now)], now);
        Assert.Equal(expected, prediction.Posterior[ListingCategory.Cameras], 12);
        Assert.Equal(1, prediction.Posterior.Values.Sum(), 12);
        Assert.Equal(1, prediction.Ranking.Values.Sum(), 12);
        Assert.Equal(0.2 * expected + 0.8 / 6, prediction.Ranking[ListingCategory.Cameras], 12);
        Assert.Equal(1, prediction.EffectiveEvidence);
    }

    /// <summary>Matches the complete worked example without substituting category frequencies for likelihoods.</summary>
    [Fact]
    public void MultipleTokens_MatchWorkedExample()
    {
        var result = model.Predict([new(ListingCategory.Cameras, UserActivityType.View, now),
            new(ListingCategory.Cameras, UserActivityType.Search, now),
            new(ListingCategory.Tools, UserActivityType.View, now)], now);
        Assert.Equal(90d / 142, result.Posterior[ListingCategory.Cameras], 12);
        Assert.Equal(20d / 142, result.Posterior[ListingCategory.Tools], 12);
        Assert.Equal(8d / 142, result.Posterior[ListingCategory.Other], 12);
        Assert.Equal(3d / 7 * 90 / 142 + 4d / 7 / 6, result.Ranking[ListingCategory.Cameras], 12);
    }

    /// <summary>Missing evidence gives an explicit neutral fallback rather than invented negative examples.</summary>
    [Fact]
    public void NoHistory_IsUniform()
    {
        var result = model.Predict([], now);
        Assert.All(result.Ranking.Values, value => Assert.Equal(1d / 6, value, 12));
        Assert.Equal(0, result.EffectiveEvidence);
    }

    /// <summary>Validates the documented seven-day half-life without changing the unobserved classes' assumed counts.</summary>
    [Fact]
    public void Evidence_DecaysByHalfAfterSevenDays()
    {
        var recent = model.Predict([new(ListingCategory.Tools, UserActivityType.Search, now)], now);
        var old = model.Predict([new(ListingCategory.Tools, UserActivityType.Search, now.AddDays(-7))], now);
        Assert.Equal(0.5, old.EffectiveEvidence, 12);
        Assert.True(recent.Ranking[ListingCategory.Tools] > old.Ranking[ListingCategory.Tools]);
        var ratio = old.Posterior[ListingCategory.Tools] / old.Posterior[ListingCategory.Cameras];
        Assert.Equal(Math.Sqrt(4.5), ratio, 12);
    }

    /// <summary>New category evidence overtakes substantially older activity.</summary>
    [Fact]
    public void ChangingInterests_AdaptsThroughRecency()
    {
        var observations = Enumerable.Range(30, 10).Select(age => new CategoryObservation(
            ListingCategory.Cameras, UserActivityType.View, now.AddDays(-age))).ToList();
        var before = model.Predict(observations, now);
        observations.AddRange(Enumerable.Range(0, 3).Select(age => new CategoryObservation(
            ListingCategory.Tools, UserActivityType.Search, now.AddDays(-age))));
        var after = model.Predict(observations, now);
        Assert.True(before.Ranking[ListingCategory.Cameras] > before.Ranking[ListingCategory.Tools]);
        Assert.True(after.Ranking[ListingCategory.Tools] > after.Ranking[ListingCategory.Cameras]);
    }

    /// <summary>Refresh duplicates cannot amplify a daily signal; unrelated categories retain equal positive mass.</summary>
    [Fact]
    public void DuplicateClicks_AreOneDailySignal()
    {
        var item = new CategoryObservation(ListingCategory.Tools, UserActivityType.View, now);
        var one = model.Predict([item], now);
        var repeated = model.Predict(Enumerable.Repeat(item, 10000), now);
        Assert.Equal(one.Posterior, repeated.Posterior);
        Assert.Equal(1, repeated.EffectiveEvidence);
        Assert.Equal(repeated.Posterior[ListingCategory.Cameras], repeated.Posterior[ListingCategory.Other]);
    }

    /// <summary>Filtering and bounding maintain finite probabilities and deterministic results for long shuffled histories.</summary>
    [Fact]
    public void LongHistory_IsBoundedFiniteAndDeterministic()
    {
        var observations = Enumerable.Range(0, 5000).Select(index => new CategoryObservation(
            (ListingCategory)(index % 6), (UserActivityType)(index % 2), now.AddHours(-index))).ToArray();
        var first = model.Predict(observations, now);
        var second = model.Predict(observations.Reverse(), now);
        Assert.Equal(first.Posterior, second.Posterior);
        Assert.InRange(first.EffectiveEvidence, 0, RecommendationPolicy.MAX_HISTORY);
        Assert.All(first.Posterior.Values, value => Assert.True(double.IsFinite(value) && value > 0));
        Assert.Equal(1, first.Posterior.Values.Sum(), 10);
    }

    /// <summary>Future, expired and invalid tokens do not contribute evidence.</summary>
    [Fact]
    public void InvalidObservations_AreIgnored()
    {
        var result = model.Predict([new((ListingCategory)123, UserActivityType.Search, now),
            new(ListingCategory.Tools, (UserActivityType)4, now),
            new(ListingCategory.Tools, UserActivityType.View, now.AddDays(1)),
            new(ListingCategory.Tools, UserActivityType.View, now.AddDays(-61))], now);
        Assert.Equal(0, result.EffectiveEvidence);
    }

    /// <summary>Exact search aliases are conservative and explicit filters override inferred words.</summary>
    [Theory]
    [InlineData("camera", ListingCategory.Cameras)]
    [InlineData(" CAMERAS ", ListingCategory.Cameras)]
    [InlineData("tools", ListingCategory.Tools)]
    [InlineData("camping gear", ListingCategory.CampingGear)]
    [InlineData("camera person near me", null)]
    [InlineData("other", null)]
    public void SearchInference_UsesOnlyClearCategoryAliases(string query, ListingCategory? expected)
    {
        Assert.Equal(expected, RecommendationHistory.SearchCategory(null, query));
        Assert.Equal(ListingCategory.Tools, RecommendationHistory.SearchCategory(ListingCategory.Tools, query));
        Assert.Null(RecommendationHistory.SearchCategory((ListingCategory)123, query));
    }
}
