using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using RentRoad.Models;

namespace RentRoad.Services.Email;

/// <summary>
/// Extends the existing typed Identity sender with trusted-origin links and explicit delivery failures.
/// </summary>
public sealed class IdentityEmailSender(
    IOutboundEmailSender sender,
    PublicAppLinks links) : IEmailSender<ApplicationUser>
{
    /// <inheritdoc />
    public Task SendConfirmationLinkAsync(
        ApplicationUser user,
        string email,
        string confirmationLink) => SendLinkAsync(
        email,
        "Email.ConfirmSubject",
        "Email.ConfirmBody",
        confirmationLink);
    /// <inheritdoc />
    public Task SendPasswordResetLinkAsync(
        ApplicationUser user,
        string email,
        string resetLink) => SendLinkAsync(
        email,
        "Email.ResetSubject",
        "Email.ResetBody",
        resetLink);
    /// <inheritdoc />
    public Task SendPasswordResetCodeAsync(
        ApplicationUser user,
        string email,
        string resetCode) => SendAsync(
        email,
        SharedResource.Get("Email.ResetSubject"),
        SharedResource.Get("Email.ResetBody") + "\n\n" + resetCode);

    /// <summary>
    /// Rebases Identity-generated links to the configured origin and removes untrusted return destinations.
    /// </summary>
    /// <param name="email">The trusted Identity recipient.</param>
    /// <param name="subject">The localized subject key.</param>
    /// <param name="body">The localized body key.</param>
    /// <param name="link">The generated account link.</param>
    /// <returns>Completion of the bounded send.</returns>
    private Task SendLinkAsync(string email, string subject, string body, string link)
    {
        if (!Uri.TryCreate(
            WebUtility.HtmlDecode(link),
            UriKind.Absolute,
            out var uri)
            || !uri.AbsolutePath.StartsWith(
            "/Identity/Account/",
            StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Identity email link configuration is unavailable.");
        }

        var query = QueryHelpers.ParseQuery(uri.Query)
            .Where(pair => pair.Key is "userId" or "code" or "email")
            .ToDictionary(
            pair => pair.Key,
            pair => (string?)pair.Value.ToString());
        var safe = links.Build(
            uri.AbsolutePath,
            query) ?? throw new InvalidOperationException("Configure Email:PublicOrigin.");
        return SendAsync(email, SharedResource.Get(subject), SharedResource.Get(body) + "\n\n" + safe);
    }

    /// <summary>
    /// Reports failure rather than allowing Identity to claim an undelivered email succeeded.
    /// </summary>
    /// <param name="email">The trusted account recipient.</param>
    /// <param name="subject">The resource-backed subject.</param>
    /// <param name="body">The plain-text body.</param>
    /// <returns>Completion of the bounded send.</returns>
    private async Task SendAsync(string email, string subject, string body)
    {
        if (await sender.SendAsync(new OutboundEmail
            {
                Recipient = email,
                Subject = subject,
                Text = body
            }) != EmailSendResult.Delivered)
        {
            throw new InvalidOperationException("Identity email delivery is unavailable. Check Email configuration.");
        }
    }
}
