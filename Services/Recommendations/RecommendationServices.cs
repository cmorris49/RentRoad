using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace RentRoad.Services.Recommendations;

/// <summary>
/// Registers the local probabilistic model and separately enabled private interaction lifecycle.
/// </summary>
public static class RecommendationServices
{
    /// <summary>
    /// Adds scoped EF integrations, the stateless model and lightweight hourly retention maintenance.
    /// </summary>
    /// <param name="services">The application's existing service collection.</param>
    /// <param name="configuration">The configuration containing the opt-in rollout flag.</param>
    /// <returns>The configured service collection.</returns>
    public static IServiceCollection AddListingRecommendations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RecommendationOptions>(configuration.GetSection("Recommendations"));
        services.AddSingleton<NaiveBayesCategoryModel>();
        services.AddScoped<RecommendationHistory>();
        services.AddScoped<ListingRecommendationService>();
        services.AddScoped<IListingRecommendationService>(provider => provider.GetRequiredService<ListingRecommendationService>());
        services.AddHostedService<RecommendationRetentionWorker>();
        services.AddRateLimiter(options => options.AddPolicy("recommendation-reset", new ResetRatePolicy()));
        return services;
    }

    /// <summary>
    /// Bounds explicit resets per authenticated account without changing rejection behavior on unrelated routes.
    /// </summary>
    private sealed class ResetRatePolicy : IRateLimiterPolicy<string>
    {
        public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => async (context, token) =>
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.HttpContext.Response.WriteAsync(SharedResource.Get("Recommendations.TryLater"), token);
        };

        /// <inheritdoc />
        public RateLimitPartition<string> GetPartition(HttpContext context) =>
            RateLimitPartition.GetFixedWindowLimiter(RecommendationHistory.UserId(context.User) ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
                });
    }

}

/// <summary>
/// Cleans expired interaction metadata hourly only after the feature is explicitly enabled.
/// </summary>
/// <param name="scopes">The factory providing an independent context for each maintenance pass.</param>
/// <param name="options">The explicit feature rollout configuration.</param>
/// <param name="logger">The safe maintenance logger.</param>
internal sealed class RecommendationRetentionWorker(IServiceScopeFactory scopes,
    IOptions<RecommendationOptions> options, ILogger<RecommendationRetentionWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));

        do
        {
            if (options.Value.Enabled)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<RecommendationHistory>().CleanupAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogWarning("Recommendation retention was unavailable ({FailureType}).", exception.GetType().Name);
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
