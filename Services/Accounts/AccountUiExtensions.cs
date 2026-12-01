using Microsoft.AspNetCore.Mvc.RazorPages;

namespace RentRoad.Services.Accounts;

/// <summary>
/// Limits the packaged Identity interface to the account features supported by RentRoad.
/// </summary>
public static class AccountUiExtensions
{
    /// <summary>
    /// Removes unused two-factor page routes while preserving Identity stores and token infrastructure.
    /// </summary>
    /// <param name="services">The application's existing service collection.</param>
    /// <returns>The configured services.</returns>
    public static IServiceCollection AddRentRoadAccountUi(this IServiceCollection services)
    {
        services.Configure<RazorPagesOptions>(options =>
        {
            foreach (var page in new[]
            {
                "/Account/LoginWith2fa",
                "/Account/LoginWithRecoveryCode",
                "/Account/Manage/TwoFactorAuthentication",
                "/Account/Manage/EnableAuthenticator",
                "/Account/Manage/Disable2fa",
                "/Account/Manage/GenerateRecoveryCodes",
                "/Account/Manage/ShowRecoveryCodes",
                "/Account/Manage/ResetAuthenticator"
            })
            {
                options.Conventions.AddAreaPageRouteModelConvention("Identity", page, model => model.Selectors.Clear());
            }
        });

        return services;
    }
}
