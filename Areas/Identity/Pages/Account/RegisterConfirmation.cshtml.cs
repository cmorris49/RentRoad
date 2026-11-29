using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RentRoad.Services.Email;

namespace RentRoad.Areas.Identity.Pages.Account;

/// <summary>
/// Reports actual confirmation-delivery outcomes without exposing a development bypass link or token.
/// </summary>
[AllowAnonymous]
public sealed class RegisterConfirmationModel(IHostEnvironment environment) : PageModel
{
    public string Message { get; private set; } = string.Empty;

    /// <summary>
    /// Reads the safe delivery result from the registration redirect.
    /// </summary>
    public void OnGet()
    {
        var status = TempData["AccountEmailResult"] as string;
        Message = SharedResource.Get(status == nameof(EmailSendResult.NotConfigured)
            && environment.IsDevelopment()
            ? "Account.EmailNotConfigured"
            : status is nameof(EmailSendResult.Unavailable) or nameof(EmailSendResult.NotConfigured)
            ? "Account.EmailSendFailed"
            : "Account.CheckInbox");
    }
}
