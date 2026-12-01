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
/// Captures synthetic outgoing mail without SMTP or external service access.
/// </summary>
public sealed class CapturedEmailSender : IOutboundEmailSender
{
    public List<OutboundEmail> Items {get;}=new();
    public EmailSendResult Result {get;set;}=EmailSendResult.Delivered;

    /// <inheritdoc />
    public Task<EmailSendResult> SendAsync(OutboundEmail message,CancellationToken cancellationToken=default)
    {
        Items.Add(message);
        return Task.FromResult(Result);
    }
}
