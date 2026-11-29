using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using RentRoad.Models;
using RentRoad.Services.Accounts;

namespace RentRoad.Services.Email;

/// <summary>
/// Registers configured SMTP, legacy-compatible Identity confirmation and the separately enabled rental outbox.
/// </summary>
public static class EmailServiceExtensions
{
    /// <summary>
    /// Shares production registration with isolated account and notification test hosts.
    /// </summary>
    /// <param name="services">The application services.</param>
    /// <param name="configuration">The server-side configuration without committed credentials.</param>
    /// <returns>The configured service collection.</returns>
    public static IServiceCollection AddRentRoadEmail(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OutboundEmailOptions>(configuration.GetSection(OutboundEmailOptions.SECTION_NAME));
        services.Configure<IdentityOptions>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.SignIn.RequireConfirmedAccount = true;
        });
        services.AddScoped<IUserConfirmation<ApplicationUser>, LegacyAccountConfirmation>();
        services.AddScoped<PublicAppLinks>();
        services.AddScoped<IOutboundEmailSender, SmtpEmailSender>();
        services.AddScoped<IEmailSender<ApplicationUser>, IdentityEmailSender>();
        services.AddScoped<AccountEmailService>();
        services.AddScoped<AccountRegistrationService>();
        services.AddScoped<AccountSettingsService>();
        services.AddScoped<RentalEmailDispatcher>();
        services.AddHostedService<RentalEmailWorker>();
        services.AddRateLimiter(options =>
        {
            options.AddPolicy("account-email", new AccountRatePolicy(3, false));
            options.AddPolicy("account-sensitive", new AccountRatePolicy(5, true));
        });
        return services;
    }

    /// <summary>
    /// Limits only account routes without changing existing rental, messaging or Gemini rejection behavior.
    /// </summary>
    /// <param name="limit">The allowed number of submissions per minute.</param>
    /// <param name="authenticated">Whether to partition primarily by the authenticated account.</param>
    private sealed class AccountRatePolicy(int limit, bool authenticated) : IRateLimiterPolicy<string>
    {
        public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => async (context, token) =>
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.HttpContext.Response.WriteAsync(SharedResource.Get("Account.TryLater"), token);
        };

        /// <inheritdoc />
        public RateLimitPartition<string> GetPartition(HttpContext httpContext)
        {
            if (httpContext.Request.Method != "POST")
            {
                return RateLimitPartition.GetNoLimiter("account-read");
            }

            var key = authenticated
                ? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous"
                : httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
        }
    }
}
