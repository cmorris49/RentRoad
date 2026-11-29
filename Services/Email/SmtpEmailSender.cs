using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace RentRoad.Services.Email;

/// <summary>
/// Uses MailKit with mandatory TLS, bounded timeouts and safe diagnostics; no protocol logging is enabled.
/// </summary>
public sealed class SmtpEmailSender(
    IOptions<OutboundEmailOptions> options,
    PublicAppLinks links,
    ILogger<SmtpEmailSender> logger,
    IHostEnvironment environment) : IOutboundEmailSender
{
    /// <inheritdoc />
    public async Task<EmailSendResult> SendAsync(OutboundEmail email, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!settings.Enabled
            || string.IsNullOrWhiteSpace(settings.Host)
            || settings.Port is < 1 or > 65535
            || settings.TimeoutSeconds is < 1 or > 60
            || settings.Security is not ("StartTls" or "SslOnConnect")
            || links.Origin() is null
            || !MailboxAddress.TryParse(
            settings.SenderAddress,
            out var sender)
            || string.IsNullOrEmpty(settings.Username) != string.IsNullOrEmpty(settings.Password))
        {
            logger.LogWarning("Outbound email is not configured. Configure Email:Enabled, Host, Port, Security, SenderAddress, credentials and PublicOrigin.");
            return EmailSendResult.NotConfigured;
        }

        if (!MailboxAddress.TryParse(email.Recipient, out var recipient))
        {
            return EmailSendResult.Unavailable;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        DevelopmentSmtpClient? diagnostics = null;
        var security = settings.Security == "StartTls"
            ? SecureSocketOptions.StartTls
            : SecureSocketOptions.SslOnConnect;

        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(settings.SenderName, sender.Address));
            message.To.Add(recipient);
            message.Subject = email.Subject;
            message.Body = new TextPart("plain")
            {
                Text = email.Text
            };
            if (email.MessageId is not null)
            {
                message.MessageId = email.MessageId;
            }

            using SmtpClient client = environment.IsDevelopment()
                ? diagnostics = new DevelopmentSmtpClient(logger)
                : new SmtpClient();
            client.Timeout = settings.TimeoutSeconds * 1000;
            await client.ConnectAsync(
                settings.Host,
                settings.Port,
                security,
                timeout.Token);
            if (!string.IsNullOrEmpty(settings.Username))
            {
                await client.AuthenticateAsync(settings.Username, settings.Password, timeout.Token);
            }

            await client.SendAsync(new SmtpSendRequest(message), timeout.Token);
            try
            {
                await client.DisconnectAsync(true, timeout.Token);
            }
            catch (Exception exception)
            {
                logger.LogDebug(
                    "SMTP connection closed after accepted delivery ({FailureType}).",
                    exception.GetType().Name);
            }

            return EmailSendResult.Delivered;
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Outbound email delivery was unavailable ({FailureType}).", exception.GetType().Name);

            if (exception is SslHandshakeException handshake)
            {
                diagnostics?.LogHandshakeFailure(handshake, settings.Port, security, timeout.IsCancellationRequested);
            }

            return EmailSendResult.Unavailable;
        }
    }
}
