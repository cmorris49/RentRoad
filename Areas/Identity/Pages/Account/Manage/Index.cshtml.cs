using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RentRoad.Models;
using RentRoad.Services.Accounts;

namespace RentRoad.Areas.Identity.Pages.Account.Manage;

/// <summary>
/// Lets the authenticated owner choose a public username without changing email-based login.
/// </summary>
[Authorize]
public sealed class IndexModel(
    UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn,
    AccountSettingsService accounts) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    [TempData]
    public string? StatusMessage { get; set; }

    /// <summary>
    /// Binds only the new username, never an account identity.
    /// </summary>
    public sealed class InputModel
    {
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [RegularExpression(AccountRegistrationService.USERNAME_PATTERN, ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.UsernameRules))]
        [Display(Name = nameof(SharedResource.RegisterDisplayName), ResourceType = typeof(SharedResource))]
        public string Username { get; set; } = string.Empty;
    }

    /// <summary>
    /// Shows a real username or an empty choice for legacy email-based internal usernames.
    /// </summary>
    /// <returns>The authenticated form or an Identity challenge.</returns>
    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        Input.Username = user.UserName?.Contains('@') == false ? user.UserName : string.Empty;
        return Page();
    }

    /// <summary>
    /// Updates only this account and refreshes its current authentication claims after success.
    /// </summary>
    /// <returns>The form feedback or post/redirect/get destination.</returns>
    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await accounts.ChangeUsernameAsync(user.Id, Input.Username, HttpContext.RequestAborted);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError("Input.Username", error.Description);
            }

            return Page();
        }

        await signIn.RefreshSignInAsync((await users.FindByIdAsync(user.Id))!);
        StatusMessage = SharedResource.Get("Account.UsernameSaved");
        return RedirectToPage();
    }
}
