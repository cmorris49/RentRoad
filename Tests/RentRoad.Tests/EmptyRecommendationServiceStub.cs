using System.Security.Claims;
using RentRoad.Services.Listings;
using RentRoad.Services.Recommendations;

namespace RentRoad.Tests;

/// <summary>Supplies no cards to tests that intentionally host MVC without a listing database.</summary>
public sealed class EmptyRecommendationServiceStub : IListingRecommendationService
{
    /// <inheritdoc />
    public Task<IReadOnlyList<ListingSummary>> GetAsync(ClaimsPrincipal? user, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ListingSummary>>([]);
}
