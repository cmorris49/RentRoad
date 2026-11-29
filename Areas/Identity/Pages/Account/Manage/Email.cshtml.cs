using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using RentRoad.Models;
using RentRoad.Services.Accounts;
using RentRoad.Services.Email;

namespace RentRoad.Areas.Identity.Pages.Account.Manage;

/// <summary>
/// Sends a password-authorized email-change token without replacing the current address before verification.
/// </summary>
[Authorize, EnableRateLimiting("account-sensitive")]
public sealed class EmailModel(
    UserManager<ApplicationUser> users,
    AccountSettingsService accounts,
    AccountEmailService emails,
    IHostEnvironment environment) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    [TempData]
    public string? StatusMessage { get; set; }
    public string CurrentEmail { get; private set; } = string.Empty;
    public bool Confirmed { get; private set; }

    /// <summary>
    /// Binds only the proposed address and the current-password challenge.
    /// </summary>
    public sealed class InputModel
    {
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), EmailAddress(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.EmailAddressInvalid))]
        [Display(Name = nameof(SharedResource.AccountNewEmail), ResourceType = typeof(SharedResource))]
        public string NewEmail { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.AccountCurrentPassword), ResourceType = typeof(SharedResource))]
        public string CurrentPassword { get; set; } = string.Empty;
    }

    /// <summary>
    /// Loads the current account address for this protected settings section.
    /// </summary>
    /// <returns>The form or an authentication challenge.</returns>
    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        CurrentEmail = user.Email ?? string.Empty;
        Confirmed = user.EmailConfirmed;
        return Page();
    }

    /// <summary>
    /// Sends a one-use change-email token to the validated replacement address after password confirmation.
    /// </summary>
    /// <returns>The unchanged current address with safe feedback.</returns>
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

        var result = await accounts.ValidateEmailChangeAsync(user, Input.NewEmail, Input.CurrentPassword);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(
                    error.Code == "Account.EmailUnavailable"
                    ? "Input.NewEmail"
                    : "Input.CurrentPassword",
                    error.Description);
            }

            return Page();
        }

        if (!emails.AllowResend(user.Id))
        {
            ModelState.AddModelError("Input.NewEmail", SharedResource.Get("Account.TryLater"));
            return Page();
        }

        var sent = await emails.ConfirmAsync(user, Input.NewEmail.Trim(), HttpContext.RequestAborted);
        if (sent != EmailSendResult.Delivered)
        {
            ModelState.AddModelError(
                "Input.NewEmail",
                SharedResource.Get(sent == EmailSendResult.NotConfigured
                    && environment.IsDevelopment()
                    ? "Account.EmailNotConfigured"
                    : "Account.EmailSendFailed"));
            return Page();
        }

        StatusMessage = SharedResource.Get("Account.ChangeEmailSent");
        return RedirectToPage();
    }
}
