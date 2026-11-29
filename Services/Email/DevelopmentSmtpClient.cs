using System.ComponentModel;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace RentRoad.Services.Email;

/// <summary>
/// Observes development TLS failures while retaining MailKit's strict default certificate decision.
/// </summary>
internal sealed class DevelopmentSmtpClient : SmtpClient
{
    private const int MAX_EXCEPTION_DEPTH = 8;
    private readonly ILogger<SmtpEmailSender> logger;
    private bool certificateValidationObserved;

    /// <summary>
    /// Registers metadata-only observation through MailKit's supported certificate callback.
    /// </summary>
    /// <param name="logger">The logger receiving no credentials, certificate names or message content.</param>
    public DevelopmentSmtpClient(ILogger<SmtpEmailSender> logger)
    {
        this.logger = logger;
        ServerCertificateValidationCallback = ObserveCertificate;
    }

    /// <summary>
    /// Reports TLS configuration and bounded inner-exception codes without logging arbitrary exception messages.
    /// </summary>
    /// <param name="exception">The handshake failure, potentially containing sensitive unstructured text.</param>
    /// <param name="port">The configured SMTP port.</param>
    /// <param name="security">The mandatory TLS connection mode.</param>
    /// <param name="timeoutElapsed">Whether the bounded connection deadline has elapsed.</param>
    internal void LogHandshakeFailure(SslHandshakeException exception, int port, SecureSocketOptions security,
        bool timeoutElapsed)
    {
        logger.LogWarning(
            "Development SMTP TLS failure: Port={Port}; Security={Security}; CertificateValidationObserved={CertificateValidationObserved}; CheckCertificateRevocation={CheckCertificateRevocation}; EnabledProtocols={EnabledProtocols}; TimeoutElapsed={TimeoutElapsed}; Runtime={Runtime}; Platform={Platform}.",
            port, security, certificateValidationObserved, CheckCertificateRevocation, SslProtocols, timeoutElapsed,
            RuntimeInformation.FrameworkDescription, OperatingSystem.IsMacOS() ? "macOS" : "other");

        Exception? current = exception;

        for (var depth = 0; current is not null && depth < MAX_EXCEPTION_DEPTH; depth++)
        {
            logger.LogWarning(
                "Development SMTP TLS exception {Depth}: Type={FailureType}; HResult=0x{HResult:X8}; NativeErrorCode={NativeErrorCode}; SocketError={SocketError}.",
                depth, current.GetType().FullName, current.HResult,
                current is Win32Exception native ? native.NativeErrorCode : (int?)null,
                current is SocketException socket ? socket.SocketErrorCode : (SocketError?)null);
            current = current.InnerException;
        }
    }

    /// <summary>
    /// Reports validation flags and certificate dates while delegating acceptance to MailKit's unchanged default.
    /// </summary>
    /// <param name="sender">The transport object supplied by MailKit.</param>
    /// <param name="certificate">The certificate supplied to the original validation decision.</param>
    /// <param name="chain">The platform-built certificate chain.</param>
    /// <param name="errors">The platform's hostname, availability and trust validation flags.</param>
    /// <returns>The original strict MailKit decision; validation errors are never accepted.</returns>
    private bool ObserveCertificate(object sender, X509Certificate? certificate, X509Chain? chain,
        SslPolicyErrors errors)
    {
        certificateValidationObserved = true;

        if (errors != SslPolicyErrors.None)
        {
            logger.LogWarning(
                "Development SMTP certificate validation failed: PolicyErrors={PolicyErrors}; ChainStatus={ChainStatus}; ChainElements={ChainElements}.",
                errors, StatusFlags(chain?.ChainStatus ?? []), chain?.ChainElements.Count ?? 0);

            if (chain is not null)
            {
                for (var index = 0; index < chain.ChainElements.Count; index++)
                {
                    var element = chain.ChainElements[index];
                    logger.LogWarning(
                        "Development SMTP certificate element {ChainIndex}: Status={ChainStatus}; NotBeforeUtc={NotBeforeUtc:O}; NotAfterUtc={NotAfterUtc:O}.",
                        index, StatusFlags(element.ChainElementStatus), element.Certificate.NotBefore.ToUniversalTime(),
                        element.Certificate.NotAfter.ToUniversalTime());
                }
            }
        }

        return DefaultServerCertificateValidationCallback(sender, certificate, chain, errors);
    }

    /// <summary>
    /// Combines structured validation flags without retaining platform status descriptions or certificate data.
    /// </summary>
    /// <param name="statuses">The chain or element validation results.</param>
    /// <returns>The combined platform validation flags.</returns>
    private static X509ChainStatusFlags StatusFlags(IEnumerable<X509ChainStatus> statuses) =>
        statuses.Aggregate(X509ChainStatusFlags.NoError, (flags, status) => flags | status.Status);
}
