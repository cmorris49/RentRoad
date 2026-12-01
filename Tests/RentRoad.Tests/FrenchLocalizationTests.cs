using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies French resources, safe persistent language selection and localized forms using only private fixtures.
/// </summary>
public sealed class FrenchLocalizationTests : IAsyncLifetime
{
    private readonly InMemoryListingImageStorage storage = new();
    private PublicPagesHost host = null!;

    /// <summary>Starts a private MVC host with captured mail and no production service access.</summary>
    public async Task InitializeAsync()
    {
        host = AccountWorkflowFixture.Host(storage, new CapturedEmailSender());
        await host.InitializeAsync();
        await AccountWorkflowFixture.SeedAsync(host);
    }

    /// <summary>Disposes only private test resources.</summary>
    public async Task DisposeAsync()
    {
        await host.DisposeAsync();
        storage.Dispose();
    }

    /// <summary>Renders the main public, account, listing and rental surfaces with actual French resources.</summary>
    [Theory]
    [InlineData("/", "De grands projets.")]
    [InlineData("/listings", "Trouvez votre prochaine location.")]
    [InlineData("/listings/1", "À propos de cet article")]
    [InlineData("/Identity/Account/Register", "Créer un compte.")]
    [InlineData("/Identity/Account/Login", "Se connecter")]
    [InlineData("/rentals/transactions?tab=incoming", "Demandes reçues")]
    [InlineData("/my/listings/create", "Créer une annonce")]
    public async Task MainPages_RenderFrench(string path, string expected)
    {
        using var browser = Browser();
        browser.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        var html = WebUtility.HtmlDecode(await browser.GetStringAsync(path + (path.Contains('?') ? "&" : "?") + "culture=fr"));
        Assert.Contains("<html lang=\"fr\">", html);
        Assert.Contains(expected, html);
        Assert.Contains("Parcourir les annonces", html);
        Assert.Contains("name=\"culture\"", html);
        Assert.DoesNotContain("Language.Label", html);
    }

    /// <summary>Persists an explicit preference above browser and query defaults while retaining local navigation.</summary>
    [Fact]
    public async Task LanguageCookie_PersistsAcrossPages_AndRejectsExternalRedirects()
    {
        using var browser = Browser();
        using var selected = await SelectAsync(browser, "fr", "/listings?Category=Tools");
        Assert.Equal(HttpStatusCode.Redirect, selected.StatusCode);
        Assert.Equal("/listings?Category=Tools", selected.Headers.Location!.OriginalString);
        var cookie = selected.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(".AspNetCore.Culture="));
        Assert.Contains("httponly", cookie.ToLowerInvariant());
        Assert.Contains("samesite=lax", cookie.ToLowerInvariant());
        Assert.Contains("expires=", cookie.ToLowerInvariant());
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        foreach (var path in new[] { "/listings?culture=en", "/Identity/Account/Register", "/" })
        {
            Assert.Contains("<html lang=\"fr\">", await browser.GetStringAsync(path));
        }
        using var switched = await SelectAsync(browser, "en", "https://external.example.test/");
        Assert.Equal("/", switched.Headers.Location!.OriginalString);
        Assert.Contains("<html lang=\"en\">", await browser.GetStringAsync("/"));
    }

    /// <summary>Rejects unapproved cultures and cross-site submissions before changing a language preference.</summary>
    [Fact]
    public async Task LanguageSelection_RequiresAntiforgeryAndSupportedCulture()
    {
        using var browser = Browser();
        using var missingToken = await browser.PostAsync("/language", new FormUrlEncodedContent(new Dictionary<string, string> { ["culture"] = "fr" }));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        using var unsupported = await SelectAsync(browser, "de", "/");
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.DoesNotContain(unsupported.Headers, header => header.Key == "Set-Cookie"
            && header.Value.Any(value => value.StartsWith(".AspNetCore.Culture=")));
    }

    /// <summary>
    /// Keeps navigation and settings synchronized through the same protected language POST in both languages.
    /// </summary>
    /// <param name="culture">The selected supported culture.</param>
    /// <param name="heading">The translated selection prompt.</param>
    /// <returns>Completion of the rendered control and persistence checks.</returns>
    [Theory]
    [InlineData("en", "Select language")]
    [InlineData("fr", "Sélectionner la langue")]
    public async Task LanguageControls_ShareSelectionWithoutApplyButton(string culture, string heading)
    {
        using var browser = Browser();
        browser.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        using var selected = await SelectAsync(browser, culture, "/settings?section=language");
        var html = WebUtility.HtmlDecode(await browser.GetStringAsync(selected.Headers.Location));
        Assert.Contains(heading, html);
        var settingsForm = Regex.Match(html, "<form[^>]*class=\"settings-language\".*?</form>", RegexOptions.Singleline).Value;
        Assert.Equal(2, Regex.Matches(settingsForm, "<button ").Count);
        Assert.Contains("action=\"/language\"", settingsForm);
        Assert.Contains($"value=\"{culture}\" lang=\"{culture}\" class=\"btn btn-primary\" aria-pressed=\"true\"", settingsForm);
        Assert.Contains("__RequestVerificationToken", settingsForm);
        var navigation = Regex.Match(html, "<ul class=\"navbar-nav account-navigation\">.*?<li class=\"nav-item dropdown", RegexOptions.Singleline).Value;
        Assert.Contains("nav-language d-none d-xl-flex", navigation);
        Assert.True(navigation.IndexOf("site-language", StringComparison.Ordinal) < navigation.IndexOf("data-messages-navigation", StringComparison.Ordinal));
        var navForm = Regex.Match(navigation, "<form[^>]*class=\"nav-language-form\".*?</form>", RegexOptions.Singleline).Value;
        Assert.Contains("data-language-select", navForm);
        Assert.Contains($"value=\"{culture}\" lang=\"{culture}\" selected=\"selected\"", navForm);
        Assert.Contains("action=\"/language\"", navForm);
        Assert.DoesNotContain("<button", navForm);
        Assert.Contains("__RequestVerificationToken", navForm);
        Assert.DoesNotContain("TwoFactorAuthentication", html);
    }

    /// <summary>Localizes account validation without changing Identity's accepted values.</summary>
    [Fact]
    public async Task RegistrationValidation_IsFrench()
    {
        using var browser = Browser();
        using var selected = await SelectAsync(browser, "fr", "/Identity/Account/Register");
        var html = await browser.GetStringAsync("/Identity/Account/Register");
        using var response = await browser.PostAsync("/Identity/Account/Register", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["__RequestVerificationToken"] = Token(html) }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("est obligatoire", content);
        Assert.DoesNotContain("field is required", content);
    }

    /// <summary>Preserves native recovery tokens, non-enumeration and password changes in both interface languages.</summary>
    [Theory]
    [InlineData("en", "Your password has been reset.")]
    [InlineData("fr", "Votre mot de passe a été réinitialisé.")]
    public async Task PasswordRecovery_RetainsIdentitySecurity(string culture, string completed)
    {
        using var browser = Browser();
        using var selected = await SelectAsync(browser, culture, "/");
        using var scope = host.Application.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync("test-owner"))!;
        var code = await users.GeneratePasswordResetTokenAsync(user);
        var html = await browser.GetStringAsync("/Identity/Account/ResetPassword?code="
            + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code)));
        foreach (var email in new[] { "absent@example.test", "owner@example.test" })
        {
            using var response = await browser.PostAsync("/Identity/Account/ResetPassword", new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = Token(html), ["Input.Email"] = email, ["Input.Code"] = code,
                    ["Input.Password"] = "ChangedPass2!", ["Input.ConfirmPassword"] = "ChangedPass2!"
                }));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Contains(completed, WebUtility.HtmlDecode(await browser.GetStringAsync(response.Headers.Location)));
        }
        using var verification = host.Application.Services.CreateScope();
        var currentUsers = verification.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var currentUser = (await currentUsers.FindByIdAsync("test-owner"))!;
        Assert.True(await currentUsers.CheckPasswordAsync(currentUser, "ChangedPass2!"));
        Assert.False((await currentUsers.ResetPasswordAsync(currentUser, code, "AnotherPass3!")).Succeeded);
        using var invalid = await browser.GetAsync("/Identity/Account/ResetPassword?code=invalid!");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    /// <summary>Retains invariant numeric form values under French while storing exact Canadian cents.</summary>
    [Fact]
    public async Task FrenchNumberInput_PreservesExactCadCents()
    {
        using var browser = Browser();
        browser.DefaultRequestHeaders.Add("X-Test-Owner", "true");
        using var selected = await SelectAsync(browser, "fr", "/my/listings/create");
        var html = await browser.GetStringAsync("/my/listings/create");
        Assert.Contains("name=\"__Invariant\"", html);
        using var response = await browser.PostAsync("/my/listings/create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(html), ["Title"] = "French price fixture", ["DailyPriceCad"] = "12.50",
            ["__Invariant"] = "DailyPriceCad", ["DateRanges[0].StartDate"] = "2027-01-01", ["DateRanges[0].LastDay"] = "2027-01-03"
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = host.Application.Services.CreateScope();
        var listing = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Listings.SingleAsync(item => item.Title == "French price fixture");
        Assert.Equal(1250, listing.DailyPriceCents);
    }

    /// <summary>Audits every French format template and verifies neutral English resource fallback.</summary>
    [Fact]
    public void FrenchResources_AreCompleteAndPreserveFormatArguments()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "RentRoad.csproj"))) root = root.Parent;
        var english = XDocument.Load(Path.Combine(root!.FullName, "Resources/SharedResource.resx")).Descendants("data")
            .ToDictionary(entry => entry.Attribute("name")!.Value, entry => entry.Element("value")!.Value);
        var french = XDocument.Load(Path.Combine(root.FullName, "Resources/SharedResource.fr.resx")).Descendants("data")
            .ToDictionary(entry => entry.Attribute("name")!.Value, entry => entry.Element("value")!.Value);
        Assert.Equal(english.Count - 1, french.Count);
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            foreach (var (key, value) in french)
            {
                Assert.Equal(value, SharedResource.Get(key));
                var indexes = Regex.Matches(value, "\\{(\\d+)(?:[^}]*)\\}").Select(match => match.Groups[1].Value).Order().ToArray();
                Assert.Equal(Regex.Matches(english[key], "\\{(\\d+)(?:[^}]*)\\}").Select(match => match.Groups[1].Value).Order(), indexes);
                System.Text.CompositeFormat.Parse(value);
            }
            Assert.Equal("© 2027 RentRoad", SharedResource.Get("Footer.Copyright", 2027));
            Assert.Equal("1\u202f234,50 $ CA", new ListingPriceViewModel(123450).FormattedAmount);
            Assert.Contains("déc.", SharedResource.Get("Availability.SingleDate", new DateOnly(2027, 12, 5)));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    /// <summary>Creates a private browser with persistent cookies and no automatic redirects.</summary>
    private HttpClient Browser() => new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };

    /// <summary>Posts only a supported language preference with the actual form's antiforgery token.</summary>
    private static async Task<HttpResponseMessage> SelectAsync(HttpClient browser, string culture, string returnUrl)
    {
        var html = await browser.GetStringAsync("/");
        return await browser.PostAsync("/language", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["culture"] = culture, ["returnUrl"] = returnUrl, ["__RequestVerificationToken"] = Token(html)
        }));
    }

    /// <summary>Extracts the private test host's antiforgery token from rendered markup.</summary>
    private static string Token(string html) => WebUtility.HtmlDecode(Regex.Match(html,
        "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
}
