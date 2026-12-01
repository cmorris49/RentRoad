using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies settings selection and native Identity forms retain validation and antiforgery protection.
/// </summary>
[Collection("Application shell workflows")]
public sealed class SettingsFormTests : ApplicationShellTestBase
{
    /// <summary>
    /// Displays one selected preference and immediately selectable language buttons.
    /// </summary>
    /// <returns>A task representing the preference checks.</returns>
    [Fact]
    public async Task Settings_RenderOneSelectedSection()
    {
        var theme = await owner.GetStringAsync("/settings?section=theme");
        Assert.Contains("settings-selected", theme);
        Assert.Equal(3, Regex.Matches(theme, "data-theme-choice").Count);
        Assert.Contains("value=\"system\"", theme);
        Assert.Contains("Back to Settings", theme);
        Assert.Contains("/Identity/Account/Manage/Email", theme);
        var language = await owner.GetStringAsync("/settings?section=language");
        Assert.Contains("English", language);
        Assert.Contains("Select language", language);
        Assert.Contains("value=\"en\" lang=\"en\" class=\"btn btn-primary\" aria-pressed=\"true\"", language);
        Assert.Contains("value=\"fr\" lang=\"fr\" class=\"btn btn-outline-primary\" aria-pressed=\"false\"", language);
        Assert.DoesNotContain("Apply language", language);
        Assert.DoesNotContain("data-theme-choice", language);
        Assert.Contains("name=\"culture\"", language);
        Assert.Contains("settings-overview", await owner.GetStringAsync("/settings"));
        using var invalid = await owner.GetAsync("/settings?section=https://unrelated.invalid");
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
    }

    /// <summary>
    /// Preserves the existing Identity forms and routes inside the shared settings layout.
    /// </summary>
    /// <returns>A task representing the account-page checks.</returns>
    [Fact]
    public async Task Identity_RetainsFrameworkFormsAndCsrf()
    {
        using var account = await owner.GetAsync("/settings?section=account");
        Assert.Equal(HttpStatusCode.Redirect, account.StatusCode);
        Assert.StartsWith("/Identity/Account/Manage", account.Headers.Location!.ToString());
        var profile = await owner.GetStringAsync("/Identity/Account/Manage");
        Assert.Contains("settings-shell settings-selected", profile);
        Assert.Contains("name=\"Input.Username\"", profile);
        Assert.Contains("__RequestVerificationToken", profile);
        Assert.Contains("Back to Settings", profile);
        var token = WebUtility.HtmlDecode(Regex.Match(profile,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        using var invalidProfile = await owner.PostAsync("/Identity/Account/Manage", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["Input.Username"] = "<invalid-username>"
            }));
        Assert.Equal(HttpStatusCode.OK, invalidProfile.StatusCode);
        var validation = await invalidProfile.Content.ReadAsStringAsync();
        Assert.Contains("settings-selected", validation);
        Assert.Contains("&lt;invalid-username&gt;", validation);
        Assert.Contains("field-validation-error", validation);
        var email = await owner.GetStringAsync("/Identity/Account/Manage/Email");
        Assert.Contains("settings-shell", email);
        Assert.Contains("name=\"Input.NewEmail\"", email);
        using var denied = await owner.PostAsync("/Identity/Account/Manage/Email", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var logout = await owner.PostAsync("/Identity/Account/Logout", null);
        Assert.Equal(HttpStatusCode.BadRequest, logout.StatusCode);
    }

}
