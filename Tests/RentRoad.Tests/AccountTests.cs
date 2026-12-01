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
/// Verifies registration, confirmation, sign-in and account changes with isolated Identity and captured mail.
/// </summary>
[Collection("Account and notification workflows")]
public sealed class AccountTests : AccountWorkflowTestBase
{
    /// <summary>
    /// Refuses to bypass an existing Identity second-factor requirement after removing its UI.
    /// </summary>
    /// <returns>Completion of the protected sign-in regression check.</returns>
    [Fact]
    public async Task ExistingTwoFactorRequirement_IsNeverBypassed()
    {
        using (var scope = host.Application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync("test-owner"))!;
            Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        }

        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = host.Client.BaseAddress
        };
        using var login = await PostAsync(browser, "/Identity/Account/Login", new()
        {
            ["Input.Email"] = "owner@example.test",
            ["Input.Password"] = PASSWORD
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Null(login.Headers.Location);
        var html = await login.Content.ReadAsStringAsync();
        Assert.Contains(SharedResource.Get("Account.LoginFailed"), html);
        Assert.DoesNotContain("LoginWith2fa", html);
        using var settings = await browser.GetAsync("/Identity/Account/Manage");
        Assert.Equal(HttpStatusCode.Redirect, settings.StatusCode);
        Assert.Contains("/Identity/Account/Login", settings.Headers.Location!.OriginalString);
    }

    /// <summary>
    /// Verifies registration claims, confirmation requirements, trusted links, legacy eligibility and invalid tokens.
    /// </summary>
    [Fact]
    public async Task Registration_RequiresConfirmation_WithoutLockingOutLegacyUsers()
    {
        using var scope = host.Application.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var registration = scope.ServiceProvider.GetRequiredService<AccountRegistrationService>();
        var created = await registration.CreateAsync("new.member","new@example.test",PASSWORD);
        Assert.True(created.Result.Succeeded);
        Assert.False(created.User!.EmailConfirmed);
        Assert.Equal("new.member",created.User.UserName);
        Assert.Equal(LegacyAccountConfirmation.REQUIRED_CLAIM,Assert.Single(await users.GetClaimsAsync(created.User)).Type);
        var confirmation = scope.ServiceProvider.GetRequiredService<IUserConfirmation<ApplicationUser>>();
        Assert.False(await confirmation.IsConfirmedAsync(users,created.User));
        Assert.True(await confirmation.IsConfirmedAsync(users,(await users.FindByIdAsync("test-owner"))!));
        Assert.Equal(EmailSendResult.Delivered,await scope.ServiceProvider.GetRequiredService<AccountEmailService>().ConfirmAsync(created.User));
        var sent = Assert.Single(mail.Items);
        Assert.Equal("new@example.test",sent.Recipient);
        var link = Link(sent);
        Assert.Equal("rentroad.example.test",link.Host);
        Assert.Equal("https",link.Scheme);
        var query = QueryHelpers.ParseQuery(link.Query);
        var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(query["code"]!));
        Assert.False((await users.ConfirmEmailAsync(created.User,"invalid")).Succeeded);
        Assert.True((await users.ConfirmEmailAsync(created.User,token)).Succeeded);
        Assert.True(await confirmation.IsConfirmedAsync(users,created.User));
    }

    /// <summary>
    /// Rejects unsafe and duplicate usernames without allocating partial accounts or requiring changes to legacy users.
    /// </summary>
    [Theory]
    [InlineData("ab")]
    [InlineData("name with space")]
    [InlineData("name@example.test")]
    [InlineData("OWNER.NAME")]
    public async Task Registration_RejectsInvalidOrDuplicateNames(string name)
    {
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var before = await database.Users.CountAsync();
        var result = await scope.ServiceProvider.GetRequiredService<AccountRegistrationService>().CreateAsync(name,"fresh@example.test",PASSWORD);
        Assert.False(result.Result.Succeeded);
        database.ChangeTracker.Clear();
        Assert.Equal(before,await database.Users.CountAsync());
        Assert.Empty(mail.Items);
    }

    /// <summary>
    /// Returns a generic duplicate-email error rather than revealing public account membership.
    /// </summary>
    [Fact]
    public async Task Registration_DuplicateEmail_IsGenericAndAtomic()
    {
        using var scope = host.Application.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<AccountRegistrationService>().CreateAsync("fresh.member","OWNER@example.test",PASSWORD);
        Assert.False(result.Result.Succeeded);
        Assert.Equal("Account.DetailsUnavailable",Assert.Single(result.Result.Errors).Code);
    }

    /// <summary>
    /// Updates normalized username/display claims independently of email and preserves password authentication.
    /// </summary>
    [Fact]
    public async Task UsernameChange_UsesIdentity_AndPreservesEmailLogin()
    {
        using var scope = host.Application.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<AccountSettingsService>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var original = (await users.FindByIdAsync("test-owner"))!;
        var stamp = original.SecurityStamp;
        Assert.True((await settings.ChangeUsernameAsync(original.Id,"new.owner")).Succeeded);
        var changed = (await users.FindByEmailAsync("OWNER@example.test"))!;
        Assert.Equal(original.Id,changed.Id);
        Assert.Equal("new.owner",changed.UserName);
        Assert.Equal("new.owner",changed.DisplayName);
        Assert.Equal("NEW.OWNER",changed.NormalizedUserName);
        Assert.NotEqual(stamp,changed.SecurityStamp);
        Assert.True(await users.CheckPasswordAsync(changed,PASSWORD));
        Assert.False((await settings.ChangeUsernameAsync(changed.Id,"RENTER.NAME")).Succeeded);
        Assert.False((await settings.ChangeUsernameAsync(changed.Id,"bad name")).Succeeded);
        scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Clear();
        Assert.Equal("new.owner",(await users.FindByIdAsync(changed.Id))!.UserName);
    }

    /// <summary>
    /// Keeps the original email and login until a password-authorized token for the exact replacement is verified.
    /// </summary>
    [Fact]
    public async Task EmailChange_RequiresPasswordAndToken_AndRejectsReplay()
    {
        using var scope = host.Application.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var settings = scope.ServiceProvider.GetRequiredService<AccountSettingsService>();
        var user = (await users.FindByIdAsync("test-owner"))!;
        Assert.False((await settings.ValidateEmailChangeAsync(user,"new@example.test","wrong")).Succeeded);
        Assert.False((await settings.ValidateEmailChangeAsync(user,"renter@example.test",PASSWORD)).Succeeded);
        Assert.True((await settings.ValidateEmailChangeAsync(user,"new@example.test",PASSWORD)).Succeeded);
        Assert.Equal(EmailSendResult.Delivered,await scope.ServiceProvider.GetRequiredService<AccountEmailService>().ConfirmAsync(user,"new@example.test"));
        Assert.Equal("owner@example.test",(await users.FindByIdAsync(user.Id))!.Email);
        Assert.Equal("new@example.test",Assert.Single(mail.Items).Recipient);
        var query = QueryHelpers.ParseQuery(Link(mail.Items[0]).Query);
        var token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(query["code"]!));
        Assert.False((await settings.ConfirmEmailChangeAsync(user.Id,"other@example.test",token)).Succeeded);
        Assert.False((await settings.ConfirmEmailChangeAsync(user.Id,"new@example.test","bad")).Succeeded);
        Assert.True((await settings.ConfirmEmailChangeAsync(user.Id,"new@example.test",token)).Succeeded);
        var changed = (await users.FindByEmailAsync("new@example.test"))!;
        Assert.Equal("owner.name",changed.UserName);
        Assert.True(changed.EmailConfirmed);
        Assert.Null(await users.FindByEmailAsync("owner@example.test"));
        Assert.False((await settings.ConfirmEmailChangeAsync(user.Id,"new@example.test",token)).Succeeded);
    }

    /// <summary>
    /// Rejects expired tokens using the existing Identity token provider lifetime.
    /// </summary>
    [Fact]
    public async Task ExpiredConfirmationAndEmailChangeTokens_FailSafely()
    {
        using var scope = host.Application.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan=TimeSpan.FromDays(-1);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync("test-owner"))!;
        var token = await users.GenerateEmailConfirmationTokenAsync(user);
        Assert.False((await users.ConfirmEmailAsync(user,token)).Succeeded);
        token = await users.GenerateChangeEmailTokenAsync(user,"new@example.test");
        Assert.False((await users.ChangeEmailAsync(user,"new@example.test",token)).Succeeded);
    }

    /// <summary>
    /// Applies existing password rules/current-password verification and rotates the security stamp after success.
    /// </summary>
    [Fact]
    public async Task PasswordChange_ValidatesCurrentPasswordAndIdentityRules()
    {
        using var scope = host.Application.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<AccountSettingsService>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var oldStamp = (await users.FindByIdAsync("test-owner"))!.SecurityStamp;
        Assert.False((await settings.ChangePasswordAsync("test-owner","wrong","NewPass2!")).Succeeded);
        Assert.False((await settings.ChangePasswordAsync("test-owner",PASSWORD,"a")).Succeeded);
        Assert.True((await settings.ChangePasswordAsync("test-owner",PASSWORD,"NewPass2!")).Succeeded);
        var changed = (await users.FindByIdAsync("test-owner"))!;
        Assert.NotEqual(oldStamp,changed.SecurityStamp);
        Assert.False(await users.CheckPasswordAsync(changed,PASSWORD));
        Assert.True(await users.CheckPasswordAsync(changed,"NewPass2!"));
    }

    /// <summary>
    /// Exercises real email-based cookie login for legacy and new username accounts including the confirmation gate.
    /// </summary>
    [Fact]
    public async Task Login_UsesEmail_AndRejectsUnconfirmedNewAccounts()
    {
        string userId;
        using (var scope=host.Application.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<AccountRegistrationService>().CreateAsync("new.person","new@example.test",PASSWORD);
            userId=created.User!.Id;
        }
        using var browser = new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress};
        using var denied = await PostAsync(browser,"/Identity/Account/Login",new() {["Input.Email"]="new@example.test",["Input.Password"]=PASSWORD});
        Assert.Equal(HttpStatusCode.OK,denied.StatusCode);
        Assert.Contains(SharedResource.Get("Account.LoginFailed"),await denied.Content.ReadAsStringAsync());
        using (var scope=host.Application.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user=(await users.FindByIdAsync(userId))!;
            Assert.True((await users.ConfirmEmailAsync(user,await users.GenerateEmailConfirmationTokenAsync(user))).Succeeded);
        }
        using var accepted=await PostAsync(browser,"/Identity/Account/Login?returnUrl=https://evil.example",new() {["Input.Email"]="new@example.test",["Input.Password"]=PASSWORD});
        Assert.Equal(HttpStatusCode.Redirect,accepted.StatusCode);
        Assert.Equal("/",accepted.Headers.Location!.ToString());
        using var settingsPage=await browser.GetAsync("/Identity/Account/Manage");
        Assert.Equal(HttpStatusCode.OK,settingsPage.StatusCode);
        Assert.Contains("new.person",await settingsPage.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Preserves a real legacy cookie session through username, verified email and password updates.
    /// </summary>
    [Fact]
    public async Task LegacyEmailLogin_RemainsUsableThroughRealAccountSettings()
    {
        using(var scope=host.Application.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user=(await users.FindByIdAsync("test-owner"))!;
            user.EmailConfirmed=false;
            Assert.True((await users.SetUserNameAsync(user,user.Email)).Succeeded);
        }
        using var browser=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress};
        using var login=await PostAsync(browser,"/Identity/Account/Login",new() {["Input.Email"]="owner@example.test",["Input.Password"]=PASSWORD});
        Assert.Equal(HttpStatusCode.Redirect,login.StatusCode);
        using var renamed=await PostAsync(browser,"/Identity/Account/Manage",new() {["Input.Username"]="legacy.owner"});
        Assert.Equal(HttpStatusCode.Redirect,renamed.StatusCode);
        Assert.Contains("legacy.owner",await browser.GetStringAsync("/Identity/Account/Manage"));
        using var email=await PostAsync(browser,"/Identity/Account/Manage/Email",new() {["Input.NewEmail"]="verified.owner@example.test",["Input.CurrentPassword"]=PASSWORD});
        Assert.Equal(HttpStatusCode.Redirect,email.StatusCode);
        using var confirmed=await browser.GetAsync(Link(Assert.Single(mail.Items)).PathAndQuery);
        Assert.Contains(SharedResource.Get("Account.EmailChanged"),await confirmed.Content.ReadAsStringAsync());
        Assert.Contains("verified.owner@example.test",await browser.GetStringAsync("/Identity/Account/Manage/Email"));
        using var password=await PostAsync(browser,"/Identity/Account/Manage/ChangePassword",new() {["Input.CurrentPassword"]=PASSWORD,["Input.NewPassword"]="ChangedPass2!",["Input.ConfirmPassword"]="ChangedPass2!"});
        Assert.Equal(HttpStatusCode.Redirect,password.StatusCode);
        Assert.Contains("legacy.owner",await browser.GetStringAsync("/Identity/Account/Manage"));
        using var fresh=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress};
        using var newLogin=await PostAsync(fresh,"/Identity/Account/Login",new() {["Input.Email"]="verified.owner@example.test",["Input.Password"]="ChangedPass2!"});
        Assert.Equal(HttpStatusCode.Redirect,newLogin.StatusCode);
    }

    /// <summary>
    /// Protects account writes with CSRF and derives the account only from the authenticated principal.
    /// </summary>
    [Fact]
    public async Task AccountPages_RejectCsrf_AndIgnoreForgedUserIds()
    {
        foreach(var path in new[]{"/Identity/Account/Manage","/Identity/Account/Manage/Email","/Identity/Account/Manage/ChangePassword"})
        {
            using var missing=await owner.PostAsync(path,new FormUrlEncodedContent(new Dictionary<string,string>()));
            Assert.Equal(HttpStatusCode.BadRequest,missing.StatusCode);
            using var anonymous=await new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress}.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect,anonymous.StatusCode);
        }
        using var changed=await PostAsync(owner,"/Identity/Account/Manage",new() {["Input.Username"]="updated.owner",["userId"]="test-renter"});
        Assert.Equal(HttpStatusCode.Redirect,changed.StatusCode);
        using var scope=host.Application.Services.CreateScope();
        var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.Equal("updated.owner",(await users.FindByIdAsync("test-owner"))!.UserName);
        Assert.Equal("renter.name",(await users.FindByIdAsync("test-renter"))!.UserName);
    }

    /// <summary>
    /// Registration sends only through the mock and does not set an authenticated application cookie.
    /// </summary>
    [Fact]
    public async Task RegisterHttp_SendsConfirmation_WithoutAutomaticLogin()
    {
        using var browser=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress};
        using var result=await PostAsync(browser,"/Identity/Account/Register",new() {["Input.DisplayName"]="registered.name",["Input.Email"]="registered@example.test",["Input.Password"]=PASSWORD,["Input.ConfirmPassword"]=PASSWORD});
        Assert.Equal(HttpStatusCode.Redirect,result.StatusCode);
        Assert.Equal("/Identity/Account/RegisterConfirmation",result.Headers.Location!.ToString());
        Assert.Single(mail.Items);
        using var restricted=await browser.GetAsync("/Identity/Account/Manage");
        Assert.Equal(HttpStatusCode.Redirect,restricted.StatusCode);
        var uri=Link(mail.Items[0]);
        using var confirmed=await browser.GetAsync(uri.PathAndQuery);
        Assert.Contains(SharedResource.Get("Account.EmailConfirmed"),await confirmed.Content.ReadAsStringAsync());
        using var invalid=await browser.GetAsync("/Identity/Account/ConfirmEmail?userId=missing&code=***");
        Assert.Contains(SharedResource.Get("Account.TokenInvalid"),await invalid.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Resends at most once per account/minute, returns the same public message and bounds public POST submissions.
    /// </summary>
    [Fact]
    public async Task Resend_IsNonEnumerating_AndRateLimited()
    {
        using (var scope=host.Application.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccountRegistrationService>().CreateAsync("pending.name","pending@example.test",PASSWORD);
        foreach(var address in new[]{"pending@example.test","absent@example.test","pending@example.test"})
        {
            using var result=await PostAsync(host.Client,"/Identity/Account/ResendEmailConfirmation",new() {["Email"]=address});
            Assert.Equal(HttpStatusCode.OK,result.StatusCode);
            Assert.Contains(SharedResource.Get("Account.EmailRequestReceived"),await result.Content.ReadAsStringAsync());
        }
        Assert.Single(mail.Items);
        using var throttled=await PostAsync(host.Client,"/Identity/Account/ResendEmailConfirmation",new() {["Email"]="absent@example.test"});
        Assert.Equal(HttpStatusCode.TooManyRequests,throttled.StatusCode);
    }

}
