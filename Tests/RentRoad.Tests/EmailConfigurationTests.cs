using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Accounts;
using RentRoad.Services.Email;
using RentRoad.Services.Listings;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies safe SMTP configuration failure and rejection of untrusted public link origins.
/// </summary>
[Collection("Account and notification workflows")]
public sealed class EmailConfigurationTests : AccountWorkflowTestBase
{
    /// <summary>
    /// Missing SMTP settings fail clearly without attempting any network delivery.
    /// </summary>
    [Fact]
    public async Task SmtpWithoutConfiguration_ReportsNotConfigured()
    {
        using var scope=host.Application.Services.CreateScope();
        var smtp=new SmtpEmailSender(Options.Create(new OutboundEmailOptions()),scope.ServiceProvider.GetRequiredService<PublicAppLinks>(),NullLogger<SmtpEmailSender>.Instance,scope.ServiceProvider.GetRequiredService<IHostEnvironment>());
        Assert.Equal(EmailSendResult.NotConfigured,await smtp.SendAsync(new() {Recipient="synthetic@example.test",Subject="test",Text="test"}));
    }

    /// <summary>
    /// Constructs only configured-origin HTTPS links and rejects unsafe URL or deployment configuration values.
    /// </summary>
    [Theory]
    [InlineData("http://external.example.test")]
    [InlineData("https://user:password@example.test")]
    [InlineData("https://example.test/path")]
    [InlineData("https://example.test?query=1")]
    public void PublicLinks_RejectUntrustedOrigins(string origin)
    {
        using var scope=host.Application.Services.CreateScope();
        var links=new PublicAppLinks(Options.Create(new OutboundEmailOptions {PublicOrigin=origin}),scope.ServiceProvider.GetRequiredService<IHostEnvironment>());
        Assert.Null(links.Origin());
        Assert.Null(links.Build("/Identity/Account/ConfirmEmail"));
        var trusted=scope.ServiceProvider.GetRequiredService<PublicAppLinks>();
        Assert.Null(trusted.Build("//evil.example"));
        Assert.Null(trusted.Build("/\\evil.example"));
    }

}
