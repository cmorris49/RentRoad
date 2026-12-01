using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using RentRoad.Models;
using RentRoad.Services.Email;

namespace RentRoad.Services.Accounts;

/// <summary>
/// Generates Identity tokens and configured-origin links without logging addresses, tokens or message content.
/// </summary>
public sealed class AccountEmailService(
    UserManager<ApplicationUser> users,
    IOutboundEmailSender sender,
    PublicAppLinks links,
    IMemoryCache cache,
    TimeProvider clock,
    ILogger<AccountEmailService> logger)
{
    private static readonly object resendGate = new();

    /// <summary>
    /// Limits repeated confirmation mail for an account without changing public enumeration responses.
    /// </summary>
    /// <param name="userId">The trusted account identity.</param>
    /// <returns>Whether a new email attempt is permitted.</returns>
    public bool AllowResend(string userId)
    {
        lock (resendGate)
        {
            var key = "account-confirmation:" + userId;
            if (cache.TryGetValue<DateTimeOffset>(key, out var until) && until > clock.GetUtcNow())
            {
                return false;
            }

            cache.Set(key, clock.GetUtcNow().AddMinutes(1), TimeSpan.FromMinutes(2));
            return true;
        }
    }

    /// <summary>
    /// Sends verification for the account's current address or a proposed replacement address.
    /// </summary>
    /// <param name="user">The trusted Identity user.</param>
    /// <param name="newEmail">The optional uncommitted replacement address.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The safe delivery result.</returns>
    public async Task<EmailSendResult> ConfirmAsync(
        ApplicationUser user,
        string? newEmail = null,
        CancellationToken cancellationToken = default)
    {
        var changing = newEmail is not null;
        var token = changing
            ? await users.GenerateChangeEmailTokenAsync(
            user,
            newEmail!)
            : await users.GenerateEmailConfirmationTokenAsync(user);
        var url = links.Build(
            changing
            ? "/Identity/Account/ConfirmEmailChange"
            : "/Identity/Account/ConfirmEmail",
            new Dictionary<string, string?>
            {
                ["userId"] = user.Id,
                ["email"] = newEmail,
                ["code"] = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token))
            });
        if (url is null)
        {
            logger.LogWarning("Account email was not sent: Stage=Configuration; InvalidSetting=Email:PublicOrigin.");
            return EmailSendResult.NotConfigured;
        }

        return await sender.SendAsync(
            new OutboundEmail
            {
                Recipient = newEmail ?? user.Email!,
                Subject = SharedResource.Get(changing
                    ? "Email.ChangeSubject"
                    : "Email.ConfirmSubject"),
                Text = SharedResource.Get(changing
                    ? "Email.ChangeBody"
                    : "Email.ConfirmBody") + "\n\n" + url
            },
            cancellationToken);
    }

    /// <summary>
    /// Sends an existing password-reset flow through a configured-origin link only for verified addresses.
    /// </summary>
    /// <param name="user">The trusted account.</param>
    /// <param name="cancellationToken">The caller cancellation token.</param>
    /// <returns>The safe delivery result.</returns>
    public async Task<EmailSendResult> ResetPasswordAsync(
        ApplicationUser user,
        CancellationToken cancellationToken = default)
    {
        if (!user.EmailConfirmed)
        {
            return EmailSendResult.Unavailable;
        }

        var token = await users.GeneratePasswordResetTokenAsync(user);
        var url = links.Build(
            "/Identity/Account/ResetPassword",
            new Dictionary<string, string?>
            {
                ["code"] = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token))
            });
        if (url is null)
        {
            logger.LogWarning("Account email was not sent: Stage=Configuration; InvalidSetting=Email:PublicOrigin.");
            return EmailSendResult.NotConfigured;
        }

        return await sender.SendAsync(
            new OutboundEmail
            {
                Recipient = user.Email!,
                Subject = SharedResource.Get("Email.ResetSubject"),
                Text = SharedResource.Get("Email.ResetBody") + "\n\n" + url
            },
            cancellationToken);
    }
}
