using System.Data;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using Microsoft.Extensions.Options;

namespace RentRoad.Services.Recommendations;

/// <summary>
/// Records only authenticated category signals with transactional daily deduplication and bounded retention.
/// </summary>
/// <param name="database">The existing scoped EF context used to create isolated tracking units of work.</param>
/// <param name="clock">The UTC event and retention clock.</param>
/// <param name="options">The explicit rollout configuration.</param>
/// <param name="logger">The metadata-only operational logger.</param>
public sealed class RecommendationHistory(ApplicationDbContext database, TimeProvider clock,
    IOptions<RecommendationOptions> options, ILogger<RecommendationHistory> logger)
{
    public bool Enabled => options.Value.Enabled;

    /// <summary>
    /// Reads identity only from an authenticated principal, never a submitted user identifier.
    /// </summary>
    /// <param name="user">The server-authenticated principal.</param>
    /// <returns>The authenticated identity, or null.</returns>
    public static string? UserId(ClaimsPrincipal? user)
    {
        var id = user?.Identities.FirstOrDefault(identity => identity.IsAuthenticated)
            ?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    /// <summary>
    /// Infers only exact unambiguous English category aliases; arbitrary search strings are never retained.
    /// </summary>
    /// <param name="category">The explicit category filter, when supplied.</param>
    /// <param name="text">The temporary validated search input.</param>
    /// <returns>A known category or no inferred signal.</returns>
    public static ListingCategory? SearchCategory(ListingCategory? category, string? text)
    {
        if (category.HasValue)
        {
            return Enum.IsDefined(category.Value) ? category : null;
        }

        return text?.Trim().ToLowerInvariant() switch
        {
            "tool" or "tools" => ListingCategory.Tools,
            "camera" or "cameras" => ListingCategory.Cameras,
            "electronics" => ListingCategory.Electronics,
            "camping gear" => ListingCategory.CampingGear,
            "sports equipment" => ListingCategory.SportsEquipment,
            _ => null
        };
    }

    /// <summary>
    /// Excludes identifiable prefetches, crawlers and cross-site requests from passive preference recording.
    /// </summary>
    /// <param name="request">The actual navigation request.</param>
    /// <returns>Whether an ordinary first-party document navigation may contribute a signal.</returns>
    public static bool IsNavigation(HttpRequest request)
    {
        var purpose = request.Headers["Purpose"].ToString() + request.Headers["Sec-Purpose"] + request.Headers["X-Moz"];
        var agent = request.Headers.UserAgent.ToString();
        var mode = request.Headers["Sec-Fetch-Mode"].ToString();
        var destination = request.Headers["Sec-Fetch-Dest"].ToString();
        return !purpose.Contains("prefetch", StringComparison.OrdinalIgnoreCase)
            && !purpose.Contains("prerender", StringComparison.OrdinalIgnoreCase)
            && !agent.Contains("bot", StringComparison.OrdinalIgnoreCase)
            && !agent.Contains("crawler", StringComparison.OrdinalIgnoreCase)
            && !agent.Contains("spider", StringComparison.OrdinalIgnoreCase)
            && request.Headers["Sec-Fetch-Site"] != "cross-site"
            && (mode.Length == 0 || mode == "navigate")
            && (destination.Length == 0 || destination == "document");
    }

    /// <summary>
    /// Revalidates a published non-owned listing and records its server-selected category, not its identity.
    /// </summary>
    /// <param name="user">The authenticated viewer.</param>
    /// <param name="listingId">The listing whose public details succeeded.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>Completion without affecting the listing read when tracking is unavailable.</returns>
    public Task RecordViewAsync(ClaimsPrincipal user, int listingId, CancellationToken cancellationToken) =>
        RecordAsync(user, null, listingId, UserActivityType.View, cancellationToken);

    /// <summary>
    /// Records a meaningful validated category search, without raw keywords, URLs or result records.
    /// </summary>
    /// <param name="user">The authenticated searcher.</param>
    /// <param name="category">The explicit or unambiguous inferred category.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>Completion without affecting the search when tracking is unavailable.</returns>
    public Task RecordSearchAsync(ClaimsPrincipal user, ListingCategory category, CancellationToken cancellationToken) =>
        RecordAsync(user, category, null, UserActivityType.Search, cancellationToken);

    /// <summary>
    /// Serializes category/day deduplication and cap enforcement in a separate retryable EF unit of work.
    /// </summary>
    /// <param name="user">The authenticated principal.</param>
    /// <param name="category">The validated search category, or null for a listing view.</param>
    /// <param name="listingId">The server-validated listing for a view, or null for a search.</param>
    /// <param name="type">The server-selected signal type.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>Completion of best-effort private interaction persistence.</returns>
    private async Task RecordAsync(ClaimsPrincipal user, ListingCategory? category, int? listingId,
        UserActivityType type, CancellationToken cancellationToken)
    {
        var userId = UserId(user);

        if (!Enabled || userId is null || category.HasValue && !Enum.IsDefined(category.Value))
        {
            return;
        }

        try
        {
            await database.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                await using var write = ListingOperationScope.CreateContext(database);
                await using var transaction = await write.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var now = clock.GetUtcNow().UtcDateTime;
                var selected = category;

                if (!await write.Users.AnyAsync(item => item.Id == userId, token))
                {
                    return;
                }

                if (listingId.HasValue)
                {
                    selected = await write.Listings.Where(item => item.ListingId == listingId
                            && item.Status == ListingStatus.Published && item.OwnerId != userId)
                        .Select(item => item.Category).SingleOrDefaultAsync(token);
                }

                if (!selected.HasValue || !Enum.IsDefined(selected.Value))
                {
                    return;
                }

                var history = write.UserActivities.Where(item => item.UserId == userId);
                await history.Where(item => item.CreatedAtUtc < now.AddDays(-RecommendationPolicy.RETENTION_DAYS))
                    .ExecuteDeleteAsync(token);
                var duplicate = await history.AnyAsync(item => item.Category == selected && item.ActivityType == type
                    && item.CreatedAtUtc >= now.Date && item.CreatedAtUtc < now.Date.AddDays(1), token);

                if (!duplicate)
                {
                    write.UserActivities.Add(new UserActivity
                    {
                        UserId = userId, Category = selected, ActivityType = type, CreatedAtUtc = now
                    });
                    await write.SaveChangesAsync(token);
                }

                await history.OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.UserActivityId)
                    .Skip(RecommendationPolicy.MAX_HISTORY).ExecuteDeleteAsync(token);
                await transaction.CommitAsync(token);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Recommendation interaction was unavailable ({FailureType}).", exception.GetType().Name);
        }
    }

    /// <summary>
    /// Clears only the authenticated account's category history when explicitly requested through protected settings.
    /// </summary>
    /// <param name="user">The authenticated account.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>Whether the reset completed.</returns>
    public async Task<bool> ResetAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var id = UserId(user);

        if (!Enabled || id is null)
        {
            return false;
        }

        try
        {
            await database.UserActivities.Where(item => item.UserId == id).ExecuteDeleteAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Recommendation reset was unavailable ({FailureType}).", exception.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Deletes at most five thousand expired category events per maintenance pass using an indexed timestamp.
    /// </summary>
    /// <param name="cancellationToken">The worker shutdown token.</param>
    /// <returns>Completion of bounded retention cleanup.</returns>
    public async Task CleanupAsync(CancellationToken cancellationToken)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-RecommendationPolicy.RETENTION_DAYS);

        if (!Enabled)
        {
            return;
        }

        for (var batch = 0; batch < 10; batch++)
        {
            var count = await database.UserActivities.Where(item => item.CreatedAtUtc < cutoff)
                .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.UserActivityId).Take(500)
                .ExecuteDeleteAsync(cancellationToken);

            if (count < 500)
            {
                break;
            }
        }
    }
}
