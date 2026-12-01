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
/// Preserves isolated account, Identity, captured-mail and durable-notification fixture setup.
/// </summary>
public abstract class AccountWorkflowTestBase : IAsyncLifetime
{
    protected readonly InMemoryListingImageStorage storage = new();
    protected readonly CapturedEmailSender mail = new();
    protected PublicPagesHost host = null!;
    protected HttpClient owner = null!;
    public const string PASSWORD = "TestPass1!";

    /// <summary>
    /// Starts real MVC and Identity with an isolated file database and a sender that never opens a network connection.
    /// </summary>
    public async Task InitializeAsync()
    {
        host = AccountWorkflowFixture.Host(storage,mail);
        await host.InitializeAsync();
        await AccountWorkflowFixture.SeedAsync(host);
        owner = new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress};
        owner.DefaultRequestHeaders.Add("X-Test-Owner","true");
    }

    /// <summary>
    /// Stops the private host before removing its synthetic data.
    /// </summary>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
        storage.Dispose();
    }

    /// <summary>
    /// Posts the actual anti-forgery token using the same private cookie client that obtained it.
    /// </summary>
    public static async Task<HttpResponseMessage> PostAsync(HttpClient browser,string path,Dictionary<string,string> values)
    {
        var html=await browser.GetStringAsync(path);
        values["__RequestVerificationToken"]=WebUtility.HtmlDecode(Regex.Match(html,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        return await browser.PostAsync(path,new FormUrlEncodedContent(values));
    }

    /// <summary>
    /// Reads a synthetic captured link without displaying token material in test logs.
    /// </summary>
    protected static Uri Link(OutboundEmail email)=>new(email.Text.Split('\n').Last());

}
