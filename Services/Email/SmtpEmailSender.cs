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
            logger.LogWarning(
                "SMTP email was not sent: Stage=Configuration; Enabled={Enabled}; HostConfigured={HostConfigured}; PortValid={PortValid}; TimeoutValid={TimeoutValid}; SecurityValid={SecurityValid}; PublicOriginValid={PublicOriginValid}; SenderValid={SenderValid}; CredentialsPaired={CredentialsPaired}.",
                settings.Enabled, !string.IsNullOrWhiteSpace(settings.Host), settings.Port is >= 1 and <= 65535,
                settings.TimeoutSeconds is >= 1 and <= 60, settings.Security is "StartTls" or "SslOnConnect",
                links.Origin() is not null, MailboxAddress.TryParse(settings.SenderAddress, out _),
                string.IsNullOrEmpty(settings.Username) == string.IsNullOrEmpty(settings.Password));
            return EmailSendResult.NotConfigured;
        }

        if (!MailboxAddress.TryParse(email.Recipient, out var recipient))
        {
            logger.LogWarning("SMTP email was not sent: Stage=MessageValidation; Reason=InvalidRecipient.");
            return EmailSendResult.Unavailable;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        DevelopmentSmtpClient? diagnostics = null;
        var security = settings.Security == "StartTls"
            ? SecureSocketOptions.StartTls
            : SecureSocketOptions.SslOnConnect;
        var stage = "MessagePreparation";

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
            stage = "Connection";
            await client.ConnectAsync(
                settings.Host,
                settings.Port,
                security,
                timeout.Token);
            if (!string.IsNullOrEmpty(settings.Username))
            {
                stage = "Authentication";
                await client.AuthenticateAsync(settings.Username, settings.Password, timeout.Token);
            }

            stage = "Sending";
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
            LogDeliveryFailure(exception, stage, timeout.IsCancellationRequested);

            if (exception is SslHandshakeException handshake)
            {
                diagnostics?.LogHandshakeFailure(handshake, settings.Port, security, timeout.IsCancellationRequested);
            }

            return EmailSendResult.Unavailable;
        }
    }

    /// <summary>
    /// Reports the failed delivery stage and structured error metadata without provider text or attached exceptions.
    /// </summary>
    /// <param name="exception">The failure whose message and SMTP response must remain private.</param>
    /// <param name="stage">The delivery operation active when the failure occurred.</param>
    /// <param name="timeoutElapsed">Whether the bounded delivery deadline was cancelled.</param>
    private void LogDeliveryFailure(Exception exception, string stage, bool timeoutElapsed)
    {
        var command = exception as SmtpCommandException ?? exception.InnerException as SmtpCommandException;
        logger.LogWarning(
            "SMTP email delivery failed: Stage={Stage}; FailureType={FailureType}; InnerFailureType={InnerFailureType}; HResult=0x{HResult:X8}; TimeoutElapsed={TimeoutElapsed}; SmtpStatusCode={SmtpStatusCode}; SmtpErrorCode={SmtpErrorCode}.",
            exception is SslHandshakeException ? "TlsHandshake" : stage,
            exception.GetType().FullName, exception.InnerException?.GetType().FullName, exception.HResult,
            timeoutElapsed, command is null ? null : (int?)command.StatusCode, command?.ErrorCode);
    }
}
