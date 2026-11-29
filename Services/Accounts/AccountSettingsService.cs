using System.Data;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using RentRoad.Data;
using RentRoad.Models;

namespace RentRoad.Services.Accounts;

/// <summary>
/// Applies authenticated profile/security edits and token-authorized email changes through Identity APIs.
/// </summary>
public sealed class AccountSettingsService(
    ApplicationDbContext database,
    UserManager<ApplicationUser> users,
    ILogger<AccountSettingsService> logger)
{
    /// <summary>
    /// Changes a unique username and its public display name without changing the email login address.
    /// </summary>
    /// <param name="userId">The authenticated account identity.</param>
    /// <param name="username">The requested independent username.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Identity validation outcome.</returns>
    public Task<IdentityResult> ChangeUsernameAsync(
        string userId,
        string username,
        CancellationToken cancellationToken = default) => UpdateAsync(
        userId,
        async user =>
        {
            username = username.Trim();
            if (!Regex.IsMatch(username, AccountRegistrationService.USERNAME_PATTERN, RegexOptions.CultureInvariant))
        {
                return AccountRegistrationService.Error("Account.UsernameRules");
            }

            user.DisplayName = username;
            var result = await users.SetUserNameAsync(user, username);
            return result.Succeeded ? await users.UpdateSecurityStampAsync(user) : result;
        },
        cancellationToken);

    /// <summary>
    /// Verifies current password and replacement-address uniqueness without changing the stored address.
    /// </summary>
    /// <param name="user">The authenticated account.</param>
    /// <param name="email">The proposed email address.</param>
    /// <param name="password">The current local password.</param>
    /// <returns>The authorization/validation outcome before a change-email token is sent.</returns>
    public async Task<IdentityResult> ValidateEmailChangeAsync(ApplicationUser user, string email, string password)
    {
        if (!await users.HasPasswordAsync(user))
        {
            return AccountRegistrationService.Error("Account.PasswordlessHelp");
        }

        if (!await users.CheckPasswordAsync(user, password))
        {
            return AccountRegistrationService.Error("Identity.PasswordMismatch");
        }

        var duplicate = await users.FindByEmailAsync(email.Trim());
        if (duplicate is not null && duplicate.Id != user.Id)
        {
            return AccountRegistrationService.Error("Account.EmailUnavailable");
        }

        return IdentityResult.Success;
    }

    /// <summary>
    /// Applies a replacement email only after Identity validates its token, serializing uniqueness checks.
    /// </summary>
    /// <param name="userId">The account selected by the signed token request.</param>
    /// <param name="email">The replacement address bound into the token purpose.</param>
    /// <param name="token">The decoded Identity change-email token.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The confirmation result without changing the independent username.</returns>
    public Task<IdentityResult> ConfirmEmailChangeAsync(
        string userId,
        string email,
        string token,
        CancellationToken cancellationToken = default) => UpdateAsync(
        userId,
        async user =>
        {
            var duplicate = await users.FindByEmailAsync(email);
            if (duplicate is not null && duplicate.Id != user.Id)
            {
                return AccountRegistrationService.Error("Account.TokenInvalid");
            }

            return await users.ChangeEmailAsync(user, email, token);
        },
        cancellationToken);

    /// <summary>
    /// Changes a local password using existing Identity validation, hashing and security-stamp updates.
    /// </summary>
    /// <param name="userId">The authenticated account identity.</param>
    /// <param name="currentPassword">The current local password.</param>
    /// <param name="newPassword">The requested new password.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The Identity password validation outcome.</returns>
    public Task<IdentityResult> ChangePasswordAsync(
        string userId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default) => UpdateAsync(
        userId,
        async user =>
        {
            if (!await users.HasPasswordAsync(user))
            {
                return AccountRegistrationService.Error("Account.PasswordlessHelp");
            }

            return await users.ChangePasswordAsync(user, currentPassword, newPassword);
        },
        cancellationToken);

    /// <summary>
    /// Commits each account edit within a serializable Identity unit of work and returns safe failures.
    /// </summary>
    /// <param name="userId">The trusted target account identity.</param>
    /// <param name="operation">The Identity operation to perform on freshly read account state.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The committed validation outcome.</returns>
    private async Task<IdentityResult> UpdateAsync(
        string userId,
        Func<ApplicationUser, Task<IdentityResult>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await database.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                database.ChangeTracker.Clear();
                await using var transaction = await database.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    token);
                var user = await users.FindByIdAsync(userId);
                if (user is null)
                {
                    return AccountRegistrationService.Error("Account.UpdateFailed");
                }

                var result = await operation(user);
                if (result.Succeeded)
                {
                    await transaction.CommitAsync(token);
                }

                return result;
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Account update could not be confirmed ({FailureType}).", exception.GetType().Name);
            return AccountRegistrationService.Error("Account.UpdateFailed");
        }
    }
}
