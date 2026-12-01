using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.Services.Reviews;
using RentRoad.ViewModels.Reviews;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies localized sign-in presentation using the existing private review and listing host.
/// </summary>
[Collection("Review and listing history workflows")]
public sealed class AccountPageTests : ReviewListingTestBase
{
    /// <summary>Retains local sign-in and recovery without unused external authentication content.</summary>
    [Fact]
    public async Task Login_UsesOnlyTheLocalFrameworkForm()
    {
        var html = await host.Client.GetStringAsync("/Identity/Account/Login");
        Assert.DoesNotContain("External authentication services", html);
        Assert.DoesNotContain("Use another service", html);
        Assert.DoesNotContain("external-account", html);
        Assert.Contains("forgot-password", html);
        Assert.Contains("resend-confirmation", html);
        Assert.DoesNotContain("go.microsoft.com", html);
        Assert.Contains("name=\"Input.Password\"", html);
        Assert.Contains("__RequestVerificationToken", html);
    }

    /// <summary>
    /// Prevents direct GET and POST access to removed packaged two-factor pages.
    /// </summary>
    /// <param name="page">The removed Identity page.</param>
    /// <returns>Completion of the route and navigation checks.</returns>
    [Theory]
    [InlineData("LoginWith2fa")]
    [InlineData("LoginWithRecoveryCode")]
    [InlineData("Manage/TwoFactorAuthentication")]
    [InlineData("Manage/EnableAuthenticator")]
    [InlineData("Manage/Disable2fa")]
    [InlineData("Manage/GenerateRecoveryCodes")]
    [InlineData("Manage/ShowRecoveryCodes")]
    [InlineData("Manage/ResetAuthenticator")]
    public async Task RemovedTwoFactorPages_AreNotRoutable(string page)
    {
        var path = "/Identity/Account/" + page;
        using var get = await owner.GetAsync(path);
        using var post = await owner.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        var settings = await owner.GetStringAsync("/settings");
        Assert.DoesNotContain("TwoFactor", settings);
        Assert.DoesNotContain("Two-factor", settings);
        using var oldSection = await owner.GetAsync("/settings?section=security");
        Assert.Equal(HttpStatusCode.NotFound, oldSection.StatusCode);
    }

}
