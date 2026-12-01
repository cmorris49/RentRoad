namespace RentRoad.Services.Reviews;

/// <summary>
/// Registers the configurable review-only provider and concurrency-safe cache coordinator.
/// </summary>
public static class ReviewSummaryServiceCollectionExtensions
{
    /// <summary>
    /// Adds generation dependencies without requiring a key or making a provider request at startup.
    /// </summary>
    /// <param name="services">The application dependency registrations.</param>
    /// <param name="configuration">The server-side secure configuration.</param>
    /// <returns>The service collection for further registrations.</returns>
    public static IServiceCollection AddReviewSummaries(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GeminiReviewSummaryOptions>(configuration.GetSection("Gemini"));
        services.AddSingleton<ReviewSummaryGenerationGate>();
        services.AddScoped<IReviewSummaryService, ReviewSummaryService>();
        services.AddHttpClient<IGeminiReviewSummarizer, GeminiReviewSummarizer>(client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        return services;
    }
}
