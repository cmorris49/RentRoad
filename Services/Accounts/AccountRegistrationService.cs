using System.Data;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using RentRoad.Data;
using RentRoad.Models;

namespace RentRoad.Services.Accounts;

/// <summary>
/// Atomically creates a unique account and its new-account confirmation requirement using existing Identity tables.
/// </summary>
public sealed class AccountRegistrationService(
    ApplicationDbContext database,
    UserManager<ApplicationUser> users,
    ILogger<AccountRegistrationService> logger)
{
    public const string USERNAME_PATTERN = "^[a-zA-Z0-9_.-]{3,30}$";

    /// <summary>
    /// Creates the new account and confirmation claim together, recognizing a committed provider retry by identity.
    /// </summary>
    /// <param name="username">The independent public username.</param>
    /// <param name="email">The login and verification address.</param>
    /// <param name="password">The password accepted under the existing Identity rules.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The created account and safe validation result.</returns>
    public async Task<(ApplicationUser? User, IdentityResult Result)> CreateAsync(
        string username,
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        username = username.Trim();
        email = email.Trim();
        if (!Regex.IsMatch(username, USERNAME_PATTERN, RegexOptions.CultureInvariant))
        {
            return (null, Error("Account.UsernameRules"));
        }

        var id = Guid.NewGuid().ToString();
        try
        {
            return await database.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                database.ChangeTracker.Clear();
                await using var transaction = await database.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    token);
                var committed = await users.FindByIdAsync(id);
                if (committed is not null)
                {
                    return (committed, IdentityResult.Success);
                }

                if (await users.FindByEmailAsync(email) is not null)
                {
                    return ((ApplicationUser?)null, Error("Account.DetailsUnavailable"));
                }

                var user = new ApplicationUser
                {
                    Id = id,
                    UserName = username,
                    DisplayName = username,
                    Email = email
                };
                var result = await users.CreateAsync(user, password);
                if (result.Succeeded)
                {
                    result = await users.AddClaimAsync(
                        user,
                        new Claim(
                            LegacyAccountConfirmation.REQUIRED_CLAIM,
                            "true"));
                }

                if (!result.Succeeded)
                {
                    return ((ApplicationUser?)null, result.Errors.Any(error => error.Code == "DuplicateEmail")
                        ? Error("Account.DetailsUnavailable")
                        : result);
                }

                await transaction.CommitAsync(token);
                return ((ApplicationUser?)user, IdentityResult.Success);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Account creation could not be confirmed ({FailureType}).", exception.GetType().Name);
            return (null, Error("Account.DetailsUnavailable"));
        }
    }

    /// <summary>
    /// Creates one resource-backed account error without sensitive diagnostic details.
    /// </summary>
    /// <param name="resource">The localized error key.</param>
    /// <returns>The safe Identity validation failure.</returns>
    internal static IdentityResult Error(string resource) => IdentityResult.Failed(new IdentityError
        {
            Code = resource,
            Description = SharedResource.Get(resource)
        });
}
