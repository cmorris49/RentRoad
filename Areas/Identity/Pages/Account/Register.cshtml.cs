using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using RentRoad.Models;
using RentRoad.Services.Accounts;
using RentRoad.Services.Email;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Registers a distinct username/email account that requires verification before sign-in.
/// </summary>
[AllowAnonymous, EnableRateLimiting("account-email")]
public class RegisterModel : PageModel
{
    private readonly SignInManager<ApplicationUser> signInManager;
    private readonly AccountEmailService emailSender;
    private readonly AccountRegistrationService registration;

    /// <summary>
    /// Initializes the registration page with the existing Identity services.
    /// </summary>
    /// <param name="signInManager">The Identity sign-in manager.</param>
    /// <param name="emailSender">The trusted-origin Identity mail coordinator.</param>
    /// <param name="registration">The atomic Identity registration workflow.</param>
    public RegisterModel(
        SignInManager<ApplicationUser> signInManager,
        AccountEmailService emailSender,
        AccountRegistrationService registration)
    {
        this.signInManager = signInManager;
        this.emailSender = emailSender;
        this.registration = registration;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public string? ReturnUrl { get; private set; }

    public IList<AuthenticationScheme> ExternalLogins { get; private set; } = new List<AuthenticationScheme>();

    /// <summary>
    /// Contains the account details accepted by the registration form.
    /// </summary>
    public class InputModel
    {
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [RegularExpression(AccountRegistrationService.USERNAME_PATTERN, ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.UsernameRules))]
        [Display(Name = nameof(SharedResource.RegisterDisplayName), ResourceType = typeof(SharedResource))]
        public string DisplayName { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [EmailAddress(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.EmailAddressInvalid))]
        [Display(Name = nameof(SharedResource.RegisterEmail), ResourceType = typeof(SharedResource))]
        public string Email { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [StringLength(100, MinimumLength = 6, ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.PasswordLength))]
        [DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.RegisterPassword), ResourceType = typeof(SharedResource))]
        public string Password { get; set; } = string.Empty;

        [DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.RegisterConfirmPassword), ResourceType = typeof(SharedResource))]
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [Compare(nameof(Password), ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.PasswordsDiffer))]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    /// <summary>
    /// Loads the registration form and available external sign-in providers.
    /// </summary>
    /// <param name="returnUrl">The local destination after registration.</param>
    public async Task OnGetAsync(string? returnUrl = null)
    {
        ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : "/";
        ExternalLogins = (await signInManager.GetExternalAuthenticationSchemesAsync()).ToList();
    }

    /// <summary>
    /// Atomically creates a new account, sends confirmation and leaves sign-in pending verification.
    /// </summary>
    /// <param name="returnUrl">The local destination after registration.</param>
    /// <returns>The form with errors, confirmation page, or local destination.</returns>
    public async Task<IActionResult> OnPostAsync(string? returnUrl = null)
    {
        ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : "/";
        ExternalLogins = (await signInManager.GetExternalAuthenticationSchemesAsync()).ToList();

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var created = await registration.CreateAsync(Input.DisplayName,Input.Email,Input.Password,HttpContext.RequestAborted);
        var result = created.Result;
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError(string.Empty, error.Description);
            }

            return Page();
        }

        var sent = await emailSender.ConfirmAsync(created.User!,cancellationToken: HttpContext.RequestAborted);
        TempData["AccountEmailResult"] = sent.ToString();
        return RedirectToPage("./RegisterConfirmation");
    }
}
