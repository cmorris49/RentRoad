using Microsoft.AspNetCore.Identity;
using RentRoad.Models;

namespace RentRoad.Services.Accounts;

/// <summary>
/// Requires verification for explicitly marked new accounts while preserving existing account eligibility.
/// </summary>
public sealed class LegacyAccountConfirmation : IUserConfirmation<ApplicationUser>
{
    public const string REQUIRED_CLAIM = "rentroad:email-confirmation-required";
    /// <inheritdoc />
    public async Task<bool> IsConfirmedAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
    {
        return user.EmailConfirmed || !(await manager.GetClaimsAsync(user)).Any(claim => claim.Type == REQUIRED_CLAIM);
    }
}
