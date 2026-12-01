using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using AuthenticationException = System.Security.Authentication.AuthenticationException;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentRoad.Models;
using RentRoad.Services.Accounts;
using RentRoad.Services.Email;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies TLS diagnostics and strict certificate rejection using an isolated SMTP greeting with no mail delivery.
/// </summary>
public sealed class SmtpTlsDiagnosticsTests
{
    private const string PRIVATE_ADDRESS = "private-certificate@example.test";
    private const string PRIVATE_PASSWORD = "smtp-password-canary";
    private const string PRIVATE_TOKEN = "smtp-token-canary";
    private const string PRIVATE_BODY = "smtp-message-body-canary";

    /// <summary>
    /// Confirms invalid certificates fail before authentication in every environment and both mandatory TLS modes.
    /// </summary>
    /// <param name="environmentName">The host environment selecting development-only diagnostics.</param>
    /// <param name="security">The encrypted SMTP connection mode.</param>
    /// <returns>Completion of private loopback handshake verification.</returns>
    [Theory]
    [InlineData("Development", "StartTls")]
    [InlineData("Development", "SslOnConnect")]
    [InlineData("Production", "StartTls")]
    [InlineData("Production", "SslOnConnect")]
    [InlineData("Staging", "StartTls")]
    [InlineData("Staging", "SslOnConnect")]
    public async Task InvalidCertificate_IsRejectedBeforeAuthentication_AndDiagnosticsStayInDevelopment(
        string environmentName, string security)
    {
        using var certificate = Certificate(false);
        await using var server = new HandshakeServer(certificate, security == "StartTls");
        var logger = new CapturingLogger();
        var environment = new TestEnvironment {EnvironmentName = environmentName};
        var options = Options.Create(new OutboundEmailOptions
        {
            Enabled = true, Host = "127.0.0.1", Port = server.Port, Security = security,
            PublicOrigin = "https://rentroad.example.test", SenderAddress = PRIVATE_ADDRESS,
            Username = PRIVATE_TOKEN, Password = PRIVATE_PASSWORD, TimeoutSeconds = 5
        });
        var sender = new SmtpEmailSender(options, new PublicAppLinks(options, environment), logger, environment);

        var result = await sender.SendAsync(new OutboundEmail
        {
            Recipient = "private-recipient@example.test", Subject = PRIVATE_TOKEN, Text = PRIVATE_BODY
        });
        await server.Completion;

        Assert.Equal(EmailSendResult.Unavailable, result);
        Assert.Contains(logger.Entries, entry => entry.Text.Contains("SslHandshakeException"));
        Assert.Contains(logger.Entries, entry => entry.Text.Contains("Stage=TlsHandshake"));
        Assert.DoesNotContain(server.Commands, verb => verb is "AUTH" or "MAIL" or "RCPT" or "DATA");

        if (environmentName == Environments.Development)
        {
            Assert.Contains(logger.Entries, entry => entry.Text.Contains("RemoteCertificateChainErrors"));
            Assert.Contains(logger.Entries, entry => entry.Text.Contains("UntrustedRoot"));
            Assert.Contains(logger.Entries, entry => entry.Text.Contains("AuthenticationException"));
            Assert.Contains(logger.Entries, entry => entry.Text.Contains("CheckCertificateRevocation=True"));
            Assert.Contains(logger.Entries, entry => entry.Text.Contains("CertificateValidationObserved=True"));
        }
        else
        {
            Assert.Single(logger.Entries);
            Assert.DoesNotContain(logger.Entries, entry => entry.Text.Contains("Development SMTP"));
        }

        AssertPrivate(logger);
    }

    /// <summary>
    /// Identifies invalid configuration using only flags without attempting an SMTP connection.
    /// </summary>
    /// <param name="setting">The synthetic configuration field to invalidate.</param>
    /// <param name="expectedFlag">The safe diagnostic identifying the invalid field.</param>
    [Theory]
    [InlineData("Enabled", "Enabled=False")]
    [InlineData("Host", "HostConfigured=False")]
    [InlineData("Port", "PortValid=False")]
    [InlineData("Timeout", "TimeoutValid=False")]
    [InlineData("Security", "SecurityValid=False")]
    [InlineData("PublicOrigin", "PublicOriginValid=False")]
    [InlineData("Sender", "SenderValid=False")]
    [InlineData("Credentials", "CredentialsPaired=False")]
    public async Task InvalidConfiguration_ReportsOnlyValidationFlags(string setting, string expectedFlag)
    {
        var settings = ProductionOptions();
        switch (setting)
        {
            case "Enabled": settings.Enabled = false; break;
            case "Host": settings.Host = " "; break;
            case "Port": settings.Port = 0; break;
            case "Timeout": settings.TimeoutSeconds = 0; break;
            case "Security": settings.Security = PRIVATE_TOKEN; break;
            case "PublicOrigin": settings.PublicOrigin = "https://rentroad.example.test/?code=" + PRIVATE_TOKEN; break;
            case "Sender": settings.SenderAddress = ""; break;
            case "Credentials": settings.Password = ""; break;
        }
        var logger = new CapturingLogger();

        var result = await ProductionSender(settings, logger).SendAsync(PrivateEmail());

        Assert.Equal(EmailSendResult.NotConfigured, result);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("Stage=Configuration", entry.Text);
        Assert.Contains(expectedFlag, entry.Text);
        AssertPrivate(logger);
    }

    /// <summary>
    /// Reports invalid recipient input without echoing the address or opening a connection.
    /// </summary>
    [Fact]
    public async Task InvalidRecipient_ReportsMessageValidation()
    {
        var logger = new CapturingLogger();
        var email = new OutboundEmail { Recipient = "", Subject = PRIVATE_TOKEN, Text = PRIVATE_BODY };

        Assert.Equal(EmailSendResult.Unavailable, await ProductionSender(ProductionOptions(), logger).SendAsync(email));

        Assert.Contains("Stage=MessageValidation; Reason=InvalidRecipient", Assert.Single(logger.Entries).Text);
        AssertPrivate(logger);
    }

    /// <summary>
    /// Identifies connection refusal using only an ephemeral loopback port and never sending email.
    /// </summary>
    [Fact]
    public async Task ConnectionFailure_ReportsProductionStage()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = ProductionOptions();
        settings.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var logger = new CapturingLogger();

        Assert.Equal(EmailSendResult.Unavailable, await ProductionSender(settings, logger).SendAsync(PrivateEmail()));

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("Stage=Connection", entry.Text);
        Assert.Contains("SocketException", entry.Text);
        AssertPrivate(logger);
    }

    /// <summary>
    /// Keeps raw SMTP responses and nested exception messages private while reporting authentication and send codes.
    /// </summary>
    [Theory]
    [InlineData("Authentication", 535, true)]
    [InlineData("Sending", 550, false)]
    public void ProductionFailureMetadata_ExcludesProviderText(string stage, int statusCode, bool wrapped)
    {
        var logger = new CapturingLogger();
        var sender = ProductionSender(ProductionOptions(), logger);
        var sensitive = string.Join(" ", PRIVATE_ADDRESS, PRIVATE_PASSWORD, PRIVATE_TOKEN, PRIVATE_BODY);
        var command = new SmtpCommandException(SmtpErrorCode.UnexpectedStatusCode,
            wrapped ? SmtpCommand.Auth : SmtpCommand.Data, new SmtpResponse((SmtpStatusCode)statusCode, sensitive));
        Exception exception = wrapped ? new MailKit.Security.AuthenticationException(sensitive, command) : command;
        var method = typeof(SmtpEmailSender).GetMethod("LogDeliveryFailure", BindingFlags.Instance | BindingFlags.NonPublic)!;

        method.Invoke(sender, [exception, stage, true]);

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("Stage=" + stage, entry.Text);
        Assert.Contains("SmtpStatusCode=" + statusCode, entry.Text);
        Assert.Contains("SmtpErrorCode=UnexpectedStatusCode", entry.Text);
        Assert.Contains("TimeoutElapsed=True", entry.Text);
        AssertPrivate(logger);
    }

    /// <summary>
    /// Proves invalid link origins are logged before account confirmation or reset can reach the captured sender.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("http://rentroad.example.test")]
    [InlineData("https://rentroad.example.test/?code=smtp-token-canary")]
    public async Task InvalidPublicOrigin_ReportsAccountFailureBeforeSmtp(string origin)
    {
        using var storage = new InMemoryListingImageStorage();
        var mail = new CapturedEmailSender();
        await using var host = AccountWorkflowFixture.Host(storage, mail);
        await host.InitializeAsync();
        using var scope = host.Application.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync("test-owner"))!;
        user.Email = PRIVATE_ADDRESS;
        user.EmailConfirmed = true;
        var options = Options.Create(new OutboundEmailOptions { PublicOrigin = origin });
        var logger = new CapturingLogger();
        var service = new AccountEmailService(users, mail, new PublicAppLinks(options, new TestEnvironment()),
            scope.ServiceProvider.GetRequiredService<IMemoryCache>(), TimeProvider.System, logger);

        Assert.Equal(EmailSendResult.NotConfigured, await service.ConfirmAsync(user));
        Assert.Equal(EmailSendResult.NotConfigured, await service.ResetPasswordAsync(user));

        Assert.Empty(mail.Items);
        Assert.Equal(2, logger.Entries.Count);
        Assert.All(logger.Entries, entry => Assert.Contains(
            "Account email was not sent: Stage=Configuration; InvalidSetting=Email:PublicOrigin.", entry.Text));
        AssertPrivate(logger);
    }

    /// <summary>
    /// Reports expiry separately from root trust without accepting an expired test certificate.
    /// </summary>
    /// <returns>Completion of expiry diagnostics verification.</returns>
    [Fact]
    public async Task ExpiredCertificate_ReportsStructuredTimeValidationFailure()
    {
        using var certificate = Certificate(true);
        await using var server = new HandshakeServer(certificate, true);
        var logger = new CapturingLogger();
        var environment = new TestEnvironment {EnvironmentName = Environments.Development};
        var options = Options.Create(new OutboundEmailOptions
        {
            Enabled = true, Host = "127.0.0.1", Port = server.Port, Security = "StartTls",
            PublicOrigin = "https://rentroad.example.test", SenderAddress = PRIVATE_ADDRESS, TimeoutSeconds = 5
        });
        var sender = new SmtpEmailSender(options, new PublicAppLinks(options, environment), logger, environment);

        Assert.Equal(EmailSendResult.Unavailable, await sender.SendAsync(new()
        {
            Recipient = PRIVATE_ADDRESS, Subject = PRIVATE_TOKEN, Text = PRIVATE_BODY
        }));
        await server.Completion;

        Assert.Contains(logger.Entries, entry => entry.Text.Contains("NotTimeValid"));
        AssertPrivate(logger);
    }

    /// <summary>
    /// Keeps arbitrary inner messages, certificate names and credentials out of every log entry and exception field.
    /// </summary>
    [Fact]
    public void InnerExceptionDiagnostics_IncludeOnlyTypesAndNumericCodes()
    {
        var logger = new CapturingLogger();
        var type = typeof(SmtpEmailSender).Assembly.GetType("RentRoad.Services.Email.DevelopmentSmtpClient")!;
        using var client = (IDisposable)Activator.CreateInstance(type, logger)!;
        var method = type.GetMethod("LogHandshakeFailure", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sensitive = string.Join(" ", PRIVATE_ADDRESS, PRIVATE_PASSWORD, PRIVATE_TOKEN, PRIVATE_BODY);
        var exception = new SslHandshakeException(sensitive,
            new AuthenticationException(sensitive, new Win32Exception(123, sensitive)));

        method.Invoke(client, [exception, 587, SecureSocketOptions.StartTls, false]);

        Assert.Contains(logger.Entries, entry => entry.Text.Contains("System.Security.Authentication.AuthenticationException"));
        Assert.Contains(logger.Entries, entry => entry.Text.Contains("HResult=0x"));
        Assert.Contains(logger.Entries, entry => entry.Text.Contains("NativeErrorCode=123"));
        AssertPrivate(logger);
    }

    /// <summary>
    /// Confirms exception walking is bounded even for unusually deep provider failure chains.
    /// </summary>
    [Fact]
    public void InnerExceptionDiagnostics_AreBounded()
    {
        var logger = new CapturingLogger();
        var type = typeof(SmtpEmailSender).Assembly.GetType("RentRoad.Services.Email.DevelopmentSmtpClient")!;
        using var client = (IDisposable)Activator.CreateInstance(type, logger)!;
        var method = type.GetMethod("LogHandshakeFailure", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Exception inner = new Exception(PRIVATE_BODY);

        for (var index = 0; index < 20; index++)
        {
            inner = new Exception(PRIVATE_PASSWORD, inner);
        }

        method.Invoke(client, [new SslHandshakeException(PRIVATE_TOKEN, inner), 587, SecureSocketOptions.StartTls, false]);

        Assert.Equal(9, logger.Entries.Count);
        AssertPrivate(logger);
    }

    /// <summary>
    /// Creates only an ephemeral, deliberately untrusted certificate; no machine trust store is modified.
    /// </summary>
    /// <param name="expired">Whether to create an expired certificate for a negative handshake.</param>
    /// <returns>The self-signed private fixture certificate.</returns>
    private static X509Certificate2 Certificate(bool expired)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=localhost,E={PRIVATE_ADDRESS}", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddEmailAddress(PRIVATE_ADDRESS);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(expired ? now.AddDays(-3) : now.AddDays(-1),
            expired ? now.AddDays(-2) : now.AddDays(1));
    }

    /// <summary>
    /// Supplies only synthetic SMTP settings for isolated production logging verification.
    /// </summary>
    private static OutboundEmailOptions ProductionOptions() => new()
    {
        Enabled = true, Host = "127.0.0.1", Port = 587, Security = "StartTls",
        PublicOrigin = "https://rentroad.example.test", SenderAddress = PRIVATE_ADDRESS,
        Username = PRIVATE_TOKEN, Password = PRIVATE_PASSWORD, TimeoutSeconds = 5
    };

    /// <summary>
    /// Creates a production sender without reading application configuration or secrets.
    /// </summary>
    private static SmtpEmailSender ProductionSender(OutboundEmailOptions settings, CapturingLogger logger)
    {
        var options = Options.Create(settings);
        var environment = new TestEnvironment();
        return new SmtpEmailSender(options, new PublicAppLinks(options, environment), logger, environment);
    }

    /// <summary>
    /// Creates private canary content that must never appear in diagnostic output.
    /// </summary>
    private static OutboundEmail PrivateEmail() => new()
    {
        Recipient = "private-recipient@example.test", Subject = PRIVATE_TOKEN, Text = PRIVATE_BODY
    };

    /// <summary>
    /// Audits formatted entries and attached exception objects without printing any sensitive input on success.
    /// </summary>
    /// <param name="logger">The private log capture.</param>
    private static void AssertPrivate(CapturingLogger logger)
    {
        foreach (var entry in logger.Entries)
        {
            Assert.Null(entry.Exception);

            foreach (var value in new[] {PRIVATE_ADDRESS, PRIVATE_PASSWORD, PRIVATE_TOKEN, PRIVATE_BODY,
                "private-recipient@example.test", "CN=localhost", "BEGIN CERTIFICATE"})
            {
                Assert.DoesNotContain(value, entry.Text);
            }
        }
    }

    /// <summary>
    /// Captures logger output without console providers or external sinks.
    /// </summary>
    private sealed class CapturingLogger : ILogger<SmtpEmailSender>, ILogger<AccountEmailService>
    {
        public ConcurrentQueue<(string Text, Exception? Exception)> Entries {get;} = new();

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((formatter(state, exception), exception));
    }

    /// <summary>
    /// Supplies an explicit environment without reading production configuration.
    /// </summary>
    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName {get; set;} = Environments.Production;
        public string ApplicationName {get; set;} = "SmtpTlsDiagnosticsTests";
        public string ContentRootPath {get; set;} = string.Empty;
        public IFileProvider ContentRootFileProvider {get; set;} = new NullFileProvider();
    }

    /// <summary>
    /// Implements only an isolated SMTP greeting and TLS handshake, never message delivery.
    /// </summary>
    private sealed class HandshakeServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        public int Port {get;}
        public Task Completion {get;}
        public List<string> Commands {get;} = new();

        /// <summary>
        /// Starts a private loopback endpoint on an ephemeral port with its fixture certificate.
        /// </summary>
        /// <param name="certificate">The deliberately untrusted test certificate.</param>
        /// <param name="startTls">Whether to negotiate STARTTLS before TLS.</param>
        public HandshakeServer(X509Certificate2 certificate, bool startTls)
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Completion = RunAsync(certificate, startTls);
        }

        /// <summary>
        /// Releases only private loopback resources.
        /// </summary>
        /// <returns>Completion of fixture cleanup.</returns>
        public ValueTask DisposeAsync()
        {
            timeout.Cancel();
            listener.Stop();
            timeout.Dispose();
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Performs the minimum greeting and TLS handshake, expecting the client to reject the certificate.
        /// </summary>
        /// <param name="certificate">The private test certificate.</param>
        /// <param name="startTls">Whether to exchange a STARTTLS greeting first.</param>
        /// <returns>Completion after certificate rejection and connection closure.</returns>
        private async Task RunAsync(X509Certificate2 certificate, bool startTls)
        {
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            var network = connection.GetStream();

            if (startTls)
            {
                using var reader = new StreamReader(network, Encoding.ASCII, false, 1024, leaveOpen: true);
                await network.WriteAsync(Encoding.ASCII.GetBytes("220 localhost private fixture\r\n"), timeout.Token);
                var ehlo = await reader.ReadLineAsync(timeout.Token);
                Assert.True(ehlo?.StartsWith("EHLO ", StringComparison.Ordinal) == true, "Expected an SMTP greeting.");
                Commands.Add("EHLO");
                await network.WriteAsync(Encoding.ASCII.GetBytes("250-localhost\r\n250 STARTTLS\r\n"), timeout.Token);
                var upgrade = await reader.ReadLineAsync(timeout.Token);
                Assert.True(upgrade == "STARTTLS", "Expected mandatory STARTTLS before any authentication.");
                Commands.Add("STARTTLS");
                await network.WriteAsync(Encoding.ASCII.GetBytes("220 Begin TLS\r\n"), timeout.Token);
            }

            using var secure = new SslStream(network, leaveInnerStreamOpen: true);

            try
            {
                await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12
                }, timeout.Token);
                var buffer = new byte[128];
                var count = await secure.ReadAsync(buffer, timeout.Token);
                Assert.True(count == 0, "An invalid certificate must not permit authenticated SMTP or mail commands.");
            }
            catch (AuthenticationException)
            {
            }
            catch (IOException)
            {
            }
        }
    }
}
