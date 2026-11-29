using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace RentRoad.Services.Email;

/// <summary>
/// Builds account and rental links from a configured origin, never an incoming Host header.
/// </summary>
public sealed class PublicAppLinks(IOptions<OutboundEmailOptions> options, IHostEnvironment environment)
{
    /// <summary>
    /// Validates the configured deployment origin, allowing HTTP only for local development loopback.
    /// </summary>
    /// <returns>The trusted origin or null when configuration is unavailable.</returns>
    public Uri? Origin()
    {
        if (!Uri.TryCreate(
            options.Value.PublicOrigin,
            UriKind.Absolute,
            out var origin)
            || origin.UserInfo.Length > 0
            || origin.AbsolutePath != "/"
            || origin.Query.Length > 0
            || origin.Fragment.Length > 0
            || origin.Scheme != "https"
            && !(environment.IsDevelopment()
            && origin.IsLoopback
            && origin.Scheme == "http"))
        {
            return null;
        }

        return origin;
    }

    /// <summary>
    /// Constructs one server-selected local route and its encoded parameters.
    /// </summary>
    /// <param name="path">The application-relative route.</param>
    /// <param name="query">The optional token and identity parameters.</param>
    /// <returns>An absolute link or null if no trusted origin is configured.</returns>
    public string? Build(string path, IDictionary<string, string?>? query = null)
    {
        var origin = Origin();
        if (origin is null || !path.StartsWith('/') || path.StartsWith("//") || path.Contains('\\'))
        {
            return null;
        }

        var url = new Uri(origin, path).AbsoluteUri;
        return query is null ? url : QueryHelpers.AddQueryString(url, query);
    }
}
