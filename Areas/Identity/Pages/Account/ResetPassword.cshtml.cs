using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using RentRoad.Models;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Presents localized password recovery while retaining Identity token validation and non-enumerating success.
/// </summary>
[AllowAnonymous]
public sealed class ResetPasswordModel(UserManager<ApplicationUser> users) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>Contains only the account and token fields required by the existing Identity recovery operation.</summary>
    public sealed class InputModel
    {
        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [EmailAddress(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.EmailAddressInvalid))]
        [Display(Name = nameof(SharedResource.RegisterEmail), ResourceType = typeof(SharedResource))]
        public string Email { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [StringLength(100, MinimumLength = 6, ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.PasswordLength))]
        [DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.RegisterPassword), ResourceType = typeof(SharedResource))]
        public string Password { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        [Compare(nameof(Password), ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.PasswordsDiffer))]
        [DataType(DataType.Password)]
        [Display(Name = nameof(SharedResource.RegisterConfirmPassword), ResourceType = typeof(SharedResource))]
        public string ConfirmPassword { get; set; } = string.Empty;

        [Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField))]
        public string Code { get; set; } = string.Empty;
    }

    /// <summary>Decodes the existing URL-safe Identity token without logging its contents.</summary>
    /// <param name="code">The encoded password recovery token.</param>
    /// <returns>The localized form or a bad request when a token is absent or malformed.</returns>
    public IActionResult OnGet(string? code = null)
    {
        if (string.IsNullOrEmpty(code)) return BadRequest();
        try
        {
            Input.Code = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
        }
        catch (FormatException)
        {
            return BadRequest();
        }
        return Page();
    }

    /// <summary>Delegates reset validation to Identity and gives the same completion page for unknown accounts.</summary>
    /// <returns>The form with localized errors or the localized completion page.</returns>
    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid) return Page();
        var user = await users.FindByEmailAsync(Input.Email);
        if (user is null) return RedirectToPage("./ResetPasswordConfirmation");
        var result = await users.ResetPasswordAsync(user, Input.Code, Input.Password);
        if (result.Succeeded) return RedirectToPage("./ResetPasswordConfirmation");
        foreach (var error in result.Errors) ModelState.AddModelError(string.Empty, error.Description);
        return Page();
    }
}
