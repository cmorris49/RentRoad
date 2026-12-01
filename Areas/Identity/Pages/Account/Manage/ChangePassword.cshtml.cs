using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using RentRoad.Models;
using RentRoad.Services.Accounts;

namespace RentRoad.Areas.Identity.Pages.Account.Manage;

/// <summary>
/// Changes the current account's password through the existing Identity password rules and security stamp.
/// </summary>
[Authorize, EnableRateLimiting("account-sensitive")]
public sealed class ChangePasswordModel(
    UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn,
    AccountSettingsService accounts) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    [TempData]
    public string? StatusMessage { get; set; }
    public bool HasPassword { get; private set; }

    /// <summary>
    /// Binds the current password and a matching replacement without defining new password rules.
    /// </summary>
    public sealed class InputModel
    {
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.AccountCurrentPassword), ResourceType = typeof(SharedResource))]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.AccountNewPassword), ResourceType = typeof(SharedResource))]
        public string NewPassword { get; set; } = string.Empty;

        [DataType(DataType.Password), Compare(nameof(NewPassword), ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.PasswordsDiffer))]
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [Display(Name = nameof(SharedResource.RegisterConfirmPassword), ResourceType = typeof(SharedResource))]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    /// <summary>
    /// Selects local-password editing or the verified-email recovery path for passwordless accounts.
    /// </summary>
    /// <returns>The protected form or an authentication challenge.</returns>
    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        HasPassword = await users.HasPasswordAsync(user);
        return Page();
    }

    /// <summary>
    /// Verifies the current password and refreshes only this account's current session after a valid change.
    /// </summary>
    /// <returns>The form feedback or post/redirect/get response.</returns>
    public async Task<IActionResult> OnPostAsync()
    {
        await OnGetAsync();
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var result = await accounts.ChangePasswordAsync(
            user.Id,
            Input.CurrentPassword,
            Input.NewPassword,
            HttpContext.RequestAborted);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(
                    error.Code == "PasswordMismatch"
                    ? "Input.CurrentPassword"
                    : "Input.NewPassword",
                    error.Description);
            }

            return Page();
        }

        await signIn.RefreshSignInAsync((await users.FindByIdAsync(user.Id))!);
        StatusMessage = SharedResource.Get("Account.PasswordSaved");
        return RedirectToPage();
    }
}
