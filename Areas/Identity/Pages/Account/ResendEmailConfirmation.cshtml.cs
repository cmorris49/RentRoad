using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using RentRoad.Models;
using RentRoad.Services.Accounts;
using RentRoad.Services.Email;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Issues rate-limited account email without revealing whether the submitted address belongs to an account.
/// </summary>
[AllowAnonymous, EnableRateLimiting("account-email")]
public sealed class ResendEmailConfirmationModel(
    UserManager<ApplicationUser> users,
    AccountEmailService emails,
    IOptions<OutboundEmailOptions> options,
    PublicAppLinks links,
    IHostEnvironment environment) : PageModel
{
    [BindProperty, Required(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.RequiredField)), EmailAddress(ErrorMessageResourceType = typeof(SharedResource), ErrorMessageResourceName = nameof(SharedResource.EmailAddressInvalid))]
    [Display(Name = nameof(SharedResource.RegisterEmail), ResourceType = typeof(SharedResource))]
    public string Email { get; set; } = string.Empty;
    public bool Submitted { get; private set; }
    public bool ConfigurationMissing => environment.IsDevelopment()
    && (!options.Value.Enabled
    || string.IsNullOrWhiteSpace(options.Value.Host)
    || links.Origin() is null);

    /// <summary>
    /// Displays the email request form without looking up any address.
    /// </summary>
    public void OnGet()
    {
    }

    /// <summary>
    /// Returns the same public response for missing, confirmed, throttled or eligible accounts.
    /// </summary>
    /// <returns>The request form with generic delivery information.</returns>
    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var user = await users.FindByEmailAsync(Email.Trim());
        if (user is not null && !user.EmailConfirmed && emails.AllowResend(user.Id))
        {
            await emails.ConfirmAsync(user, cancellationToken: HttpContext.RequestAborted);
        }

        Submitted = true;
        return Page();
    }
}
