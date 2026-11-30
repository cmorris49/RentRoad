namespace RentRoad.Services.Recommendations;

/// <summary>
/// Defines bounded category evidence and selection rules shared by tracking, prediction and maintenance.
/// </summary>
public static class RecommendationPolicy
{
    public const int RETENTION_DAYS = 60;
    public const int MAX_HISTORY = 120;
    public const int RESULT_LIMIT = 10;
    public const int PER_CATEGORY_LIMIT = 3;
    public const double HALF_LIFE_DAYS = 7;
    public const double BLEND_STRENGTH = 4;
}

/// <summary>
/// Keeps interaction writes and retention disabled until the reviewed migration and privacy rollout are approved.
/// </summary>
public sealed class RecommendationOptions
{
    public bool Enabled { get; set; }
}
