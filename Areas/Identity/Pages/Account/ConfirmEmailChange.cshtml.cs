using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using RentRoad.Models;
using RentRoad.Services.Accounts;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Applies a token-authorized email replacement while leaving the independent username unchanged.
/// </summary>
[AllowAnonymous]
public sealed class ConfirmEmailChangeModel(
    AccountSettingsService accounts,
    UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn) : PageModel
{
    public bool Succeeded { get; private set; }

    /// <summary>
    /// Validates replacement identity, address and token, then refreshes only a matching current session.
    /// </summary>
    /// <param name="userId">The token-bound account identity.</param>
    /// <param name="email">The replacement email bound into the token purpose.</param>
    /// <param name="code">The encoded change-email token.</param>
    /// <returns>Completion of verification without creating another account session.</returns>
    public async Task OnGetAsync(string? userId, string? email, string? code)
    {
        if (string.IsNullOrEmpty(userId)
            || string.IsNullOrEmpty(code)
            || !new EmailAddressAttribute().IsValid(email)
            || email is null)
        {
            return;
        }

        try
        {
            var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
            Succeeded = (await accounts.ConfirmEmailChangeAsync(
                userId,
                email,
                token,
                HttpContext.RequestAborted)).Succeeded;
            if (Succeeded && User.FindFirstValue(ClaimTypes.NameIdentifier) == userId)
            {
                await signIn.RefreshSignInAsync((await users.FindByIdAsync(userId))!);
            }
        }
        catch (FormatException)
        {
        }
        catch (ArgumentException)
        {
        }
    }
}
