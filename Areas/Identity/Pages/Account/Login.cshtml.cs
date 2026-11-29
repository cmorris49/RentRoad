using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RentRoad.Models;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Preserves email-based sign-in independently of a user's editable Identity username.
/// </summary>
[AllowAnonymous]
public sealed class LoginModel(UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();
    public string ReturnUrl { get; private set; } = "/";
    public IList<AuthenticationScheme> ExternalLogins { get; private set; } = [];

    /// <summary>
    /// Binds the existing email/password sign-in fields.
    /// </summary>
    public sealed class InputModel
    {
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), EmailAddress(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.EmailAddressInvalid))]
        [Display(Name = nameof(SharedResource.RegisterEmail), ResourceType = typeof(SharedResource))]
        public string Email { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.RegisterPassword), ResourceType = typeof(SharedResource))]
        public string Password { get; set; } = string.Empty;
        public bool RememberMe { get; set; }
    }

    /// <summary>
    /// Loads sign-in options and restricts the post-login destination to a local URL.
    /// </summary>
    /// <param name="returnUrl">The optional requested local destination.</param>
    /// <returns>Completion of form preparation.</returns>
    public async Task OnGetAsync(string? returnUrl = null)
    {
        ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl! : "/";
        ExternalLogins = (await signIn.GetExternalAuthenticationSchemesAsync()).ToList();
    }

    /// <summary>
    /// Looks up a trusted user by email before invoking Identity's password, confirmation and lockout checks.
    /// </summary>
    /// <param name="returnUrl">The optional requested local destination.</param>
    /// <returns>A safe sign-in result or field feedback.</returns>
    public async Task<IActionResult> OnPostAsync(string? returnUrl = null)
    {
        await OnGetAsync(returnUrl);
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var user = await users.FindByEmailAsync(Input.Email.Trim());
        var result = user is null
            ? Microsoft.AspNetCore.Identity.SignInResult.Failed
            : await signIn.PasswordSignInAsync(
            user,
            Input.Password,
            Input.RememberMe,
            lockoutOnFailure: true);
        if (result.Succeeded)
        {
            return LocalRedirect(ReturnUrl);
        }

        if (result.RequiresTwoFactor)
        {
            return RedirectToPage("./LoginWith2fa", new { returnUrl = ReturnUrl, rememberMe = Input.RememberMe });
        }

        ModelState.AddModelError(string.Empty, SharedResource.Get("Account.LoginFailed"));
        return Page();
    }
}
