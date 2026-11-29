using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using RentRoad.Models;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Confirms the current account address through Identity tokens without displaying account existence.
/// </summary>
[AllowAnonymous]
public sealed class ConfirmEmailModel(UserManager<ApplicationUser> users) : PageModel
{
    public bool Succeeded { get; private set; }

    /// <summary>
    /// Safely decodes and validates the supplied confirmation token.
    /// </summary>
    /// <param name="userId">The token-bound account identity.</param>
    /// <param name="code">The base64url-encoded Identity token.</param>
    /// <returns>Completion of confirmation without automatically signing the account in.</returns>
    public async Task OnGetAsync(string? userId, string? code)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(code))
        {
            return;
        }

        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return;
        }

        try
        {
            var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
            Succeeded = (await users.ConfirmEmailAsync(user, token)).Succeeded;
        }
        catch (FormatException)
        {
        }
        catch (ArgumentException)
        {
        }
    }
}
