using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises the compiled Home showcase with isolated public projections and no Azure configuration.
/// </summary>
public sealed class HomeShowcaseTests
{
    /// <summary>
    /// Reuses one Home selection for both sections and supports bounded, empty and small collections.
    /// </summary>
    /// <param name="count">The number of safe summaries supplied by the isolated service.</param>
    /// <returns>A task representing the rendered Home checks.</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(12)]
    public async Task Home_ReusesOnePublicSelectionAsync(int count)
    {
        var service = new PublicListingServiceStub
        {
            PopularListings = Enumerable.Range(1, count).Select(Summary).ToArray()
        };
        var host = new PublicPagesHost
        {
            ConfigureServices = services => services.AddSingleton<IListingService>(service)
        };
        await host.InitializeAsync();

        try
        {
            var html = await host.Client.GetStringAsync("/");
            var showcase = Regex.Match(html, "<section[^>]*data-hero-showcase.*?</section>", RegexOptions.Singleline).Value;
            var cards = Regex.Matches(showcase, "<a[^>]*data-showcase-card[^>]*>.*?</a>", RegexOptions.Singleline);

            Assert.Equal(1, service.PopularCalls);
            Assert.Equal(0, service.SearchCalls);
            Assert.Equal(Math.Min(10, count), cards.Count);
            Assert.Equal(4, Regex.Matches(html, "class=\"listing-card listing-card-link\"").Count);
            Assert.DoesNotContain("hero-art", html);
            Assert.DoesNotContain("rental-illustration", html);
            Assert.Contains("hero-listing-showcase.js", html);
            Assert.Contains("hero-listing-showcase.css", html);
            Assert.Equal(count >= 3, showcase.Contains("data-showcase-toggle"));
            Assert.Equal(Math.Min(3, count), cards.Count(card => !Regex.IsMatch(card.Value, "<a[^>]*hidden=\"hidden\"")));

            for (var index = 1; index <= Math.Min(10, count); index++)
            {
                var card = cards[index - 1].Value;

                Assert.Contains($"href=\"/listings/{index}\"", card);
                Assert.Contains($"Rental &lt;b&gt;{index}&lt;/b&gt;", card);
                Assert.Contains("CA$12.34", card);

                if (index % 2 == 0)
                {
                    Assert.Contains("No photos available", card);
                }
                else
                {
                    Assert.Contains($"data-showcase-src=\"/listings/{index}/images/{index}\"", card);
                    Assert.Equal(index <= 2 || index == Math.Min(count, 10), Regex.IsMatch(card, "<img[^>]* src="));
                }
            }

            if (count == 0)
            {
                Assert.Contains("hero-showcase-empty", showcase);
                Assert.Contains("Browse all rentals", showcase);
            }

            Assert.DoesNotContain("private-container", html);
            Assert.DoesNotContain("private-blob", html);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>
    /// Supplies safe service projections with hostile titles and alternating missing photos.
    /// </summary>
    /// <param name="id">The synthetic public listing identifier.</param>
    /// <returns>The configured public summary.</returns>
    private static ListingSummary Summary(int id)
    {
        return new ListingSummary(
            id,
            $"Rental <b>{id}</b>",
            ListingCategory.Tools,
            ItemCondition.Good,
            1234,
            "Vancouver",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            id % 2 == 0 ? null : new ListingImageInfo(id, "private-container", "private-blob", "image/jpeg", null, 0, true));
    }
}
