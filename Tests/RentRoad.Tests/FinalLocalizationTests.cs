using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Areas.Identity.Pages.Account;
using RentRoad.Controllers;
using RentRoad.Localization;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Audits the final localization boundaries using compiled MVC, private SQLite and controlled Identity services.</summary>
public sealed class FinalLocalizationTests(PublicPagesHost host) : IClassFixture<PublicPagesHost>
{
    /// <summary>Finds the source tree without loading production configuration.</summary>
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RentRoad.csproj"))) directory = directory.Parent;
        return directory!.FullName;
    }

    /// <summary>Validates every template, key, value and literal resource reference across all application layers.</summary>
    [Fact]
    public void CompleteCatalogue_HasValidKeysValuesAndTemplates()
    {
        var entries = XDocument.Load(Path.Combine(Root(), "Resources/SharedResource.resx")).Descendants("data").ToArray();
        var keys = entries.Select(entry => entry.Attribute("name")!.Value).ToHashSet();
        Assert.Equal(entries.Length, keys.Count);
        foreach (var entry in entries)
        {
            var key = entry.Attribute("name")!.Value;
            Assert.Matches("^[A-Z][A-Za-z0-9]*(?:\\.[A-Z][A-Za-z0-9]*)+$", key);
            var value = entry.Element("value")!.Value;
            Assert.False(string.IsNullOrWhiteSpace(value), key);
            var format = System.Text.CompositeFormat.Parse(value);
            var arguments = Enumerable.Repeat<object>(1234, format.MinimumArgumentCount).ToArray();
            foreach (Match date in Regex.Matches(value, "\\{(\\d+):MMM[^}]*\\}")) arguments[int.Parse(date.Groups[1].Value, CultureInfo.InvariantCulture)] = new DateOnly(2026, 12, 5);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, value, arguments), SharedResource.Get(key, arguments));
        }
        var references = 0;
        foreach (var folder in new[] { "Views", "Areas", "Controllers", "Services", "ViewModels", "Localization", "ViewComponents", "wwwroot/js" })
        foreach (var path in Directory.EnumerateFiles(Path.Combine(Root(), folder), "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".cs" or ".cshtml" or ".js"))
        foreach (Match reference in Regex.Matches(File.ReadAllText(path), "(?:SharedResource.Get\\(|text\\(|Text\\[|HtmlText\\[)\\s*\"([^\"]+)\"(?!\\s*\\+)"))
        {
            var key = reference.Groups[1].Value;
            Assert.Contains(key, keys);
            references++;
        }
        Assert.True(references > 250);
    }

    /// <summary>Requires all standard Identity descriptions to preserve codes and wording while resolving resources.</summary>
    [Fact]
    public void IdentityDescriptions_PreserveAllFrameworkCodesAndArguments()
    {
        var baseline = new IdentityErrorDescriber();
        var localized = new LocalizedIdentityErrorDescriber();
        var methods = typeof(IdentityErrorDescriber).GetMethods().Where(method => method.DeclaringType == typeof(IdentityErrorDescriber) && method.ReturnType == typeof(IdentityError)).ToArray();
        Assert.Equal(22, methods.Length);
        foreach (var method in methods)
        {
            var arguments = method.GetParameters().Select(parameter => parameter.ParameterType == typeof(int) ? (object)7 : "<test&name>").ToArray();
            var expected = (IdentityError)method.Invoke(baseline, arguments)!;
            var actual = (IdentityError)method.Invoke(localized, arguments)!;
            Assert.Equal(expected.Code, actual.Code);
            Assert.Equal(expected.Description, actual.Description);
            Assert.Equal(SharedResource.Get("Identity." + method.Name, arguments), actual.Description);
        }
        using var scope = host.Application.Services.CreateScope();
        Assert.IsType<LocalizedIdentityErrorDescriber>(scope.ServiceProvider.GetRequiredService<IdentityErrorDescriber>());
    }

    /// <summary>Checks registration metadata and direct validation use the shared file without changing accepted account fields.</summary>
    [Fact]
    public void RegistrationAnnotations_AreResourceBackedAndPreserveRules()
    {
        var input = new RegisterModel.InputModel { DisplayName = new string('x', 101), Email = "invalid", Password = "abc", ConfirmPassword = "different" };
        var results = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(input, new ValidationContext(input), results, true));
        Assert.Contains(results, result => result.ErrorMessage == SharedResource.UsernameRules);
        Assert.Contains(results, result => result.ErrorMessage == SharedResource.Get("Identity.EmailAddressInvalid", SharedResource.RegisterEmail));
        Assert.Contains(results, result => result.ErrorMessage == SharedResource.Get("Identity.PasswordLength", SharedResource.RegisterPassword, 100, 6));
        Assert.Contains(results, result => result.ErrorMessage == SharedResource.PasswordsDiffer);
        input = new RegisterModel.InputModel();
        results.Clear();
        Validator.TryValidateObject(input, new ValidationContext(input), results, true);
        Assert.Contains(results, result => result.ErrorMessage == SharedResource.Get("Validation.Required", SharedResource.RegisterDisplayName));
    }

    /// <summary>Renders the app-owned registration page and framework login without replacing Identity authentication pages.</summary>
    [Theory]
    [InlineData("/Identity/Account/Register", "Create a new account.")]
    [InlineData("/Identity/Account/Login", "Log in")]
    public async Task IdentityPages_RemainAccessibleAndProtected(string route, string label)
    {
        var html = await host.Client.GetStringAsync(route);
        Assert.Contains(label, html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
        Assert.DoesNotContain("Identity.PasswordsDiffer", html);
        if (route.EndsWith("Register", StringComparison.Ordinal))
        {
            Assert.Contains("Username", html);
            Assert.Contains("The password and confirmation password do not match.", html);
            Assert.Contains("data-val-email=", html);
        }
    }

    /// <summary>Validates real service errors against resources without persisting invalid drafts or changing half-open boundaries.</summary>
    [Fact]
    public async Task ServiceValidation_UsesResourcesWithOriginalFieldsAndStatuses()
    {
        using var scope = host.Application.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IListingService>();
        var anonymous = await service.CreateDraftAsync(null);
        Assert.Equal(ListingServiceStatus.Unauthenticated, anonymous.Status);
        Assert.Equal(SharedResource.Get("ListingValidation.SignInToManageYourListings"), Assert.Single(anonymous.Errors).Message);
        var owner = OwnerMvcTestContext.Principal("test-owner");
        var invalid = await service.CreateDraftAsync(owner, new ListingUpdate { Title = new string('a', 151) });
        Assert.Equal(ListingServiceStatus.ValidationFailed, invalid.Status);
        Assert.Contains(invalid.Errors, error => error.Field == nameof(Listing.Title) && error.Message == SharedResource.Get("Validation.MaximumLength", "Title", 150));
        var publication = await service.ValidateProposedForPublicationAsync(5, owner, new ListingUpdate());
        Assert.Equal(ListingServiceStatus.ValidationFailed, publication.Status);
        Assert.Contains(publication.Errors, error => error.Message == SharedResource.Get("ListingValidation.EnterAnItemTitleBeforePublishing"));
        var dates = await service.CreateAvailabilityWindowAsync(5, owner, new ListingAvailabilityPeriod(new DateOnly(2027, 1, 2), new DateOnly(2027, 1, 2)));
        Assert.Equal(ListingServiceStatus.ValidationFailed, dates.Status);
        Assert.Contains(dates.Errors, error => error.Message == SharedResource.Get("ListingValidation.ChooseAvailabilityDatesWithTheStartBeforeTheEnd"));
    }

    /// <summary>Preserves controller redirects, TempData messages, failures and explicitly editable form contracts.</summary>
    [Fact]
    public async Task ControllerFeedback_UsesResourcesWithoutChangingResults()
    {
        using var fixture = new OwnerMvcTestContext();
        var stub = new OwnerListingServiceStub();
        var controller = fixture.Controller(stub);
        Assert.IsType<RedirectToActionResult>(await controller.CreateAsync(new ListingCreateViewModel {DateRanges = new() {new() {StartDate=new(2027,1,1),LastDay=new(2027,1,31)}}}));
        Assert.Equal(SharedResource.Get("ListingFeedback.YourDraftHasBeenSavedYouCanKeepEditing"), controller.TempData["ListingSuccess"]);
        Assert.IsType<RedirectToActionResult>(await controller.ArchiveAsync(17));
        Assert.Equal(SharedResource.Get("ListingFeedback.YourListingHasBeenArchivedItsHistoryIsPreserved"), controller.TempData["ListingSuccess"]);
        stub.OwnerResult = ListingServiceResult<IReadOnlyList<Listing>>.Failure(ListingServiceStatus.PersistenceFailed);
        var failure = Assert.IsType<ObjectResult>(await controller.IndexAsync());
        Assert.Equal(500, failure.StatusCode);
        Assert.Equal(SharedResource.Get("ListingFeedback.TheListingOperationCouldNotBeCompleted"), Assert.IsType<ProblemDetails>(failure.Value).Title);
    }

    /// <summary>Ensures page-scoped client dictionaries contain every literal editor/queue key and all dynamic status labels.</summary>
    [Fact]
    public async Task EditorClientPayload_CoversAllRuntimeKeysAndPreservesEncoding()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/my/listings/create");
        request.Headers.Add("X-Test-Owner", "true");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var json = Regex.Match(html, "id=\"rentroad-ui-strings\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value;
        var payload = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
        var fixtureSource = File.ReadAllText(Path.Combine(Root(), "Tests/Frontend/LocalizedResourceFixture.js"));
        var fixtureJson = Regex.Match(fixtureSource, "var localizedFixture = (.*?);\\n").Groups[1].Value;
        var fixture = JsonSerializer.Deserialize<Dictionary<string, string>>(fixtureJson)!;
        foreach (var pair in payload)
        {
            Assert.Equal(SharedResource.Get(pair.Key), pair.Value);
            Assert.Equal(fixture[pair.Key], pair.Value);
        }
        foreach (var file in new[] { "listing-editor.js", "listing-upload-queue.js" })
        foreach (Match key in Regex.Matches(File.ReadAllText(Path.Combine(Root(), "wwwroot/js", file)), "\"((?:ListingEditor|UploadQueue|Gallery|MyListings|ListingDetails|Common|Currency)\\.[A-Za-z0-9]+)\""))
            Assert.Contains(key.Groups[1].Value, payload.Keys);
        foreach (var status in new[] { "Draft", "Published", "Unavailable", "Archived" }) Assert.Contains("ListingStatus." + status, payload.Keys);
        foreach (var status in new[] { "Ready", "Invalid", "Uploading", "Uploaded", "Rejected", "CheckSavedPhotos" }) Assert.Contains("UploadQueue." + status, payload.Keys);
        Assert.DoesNotContain("</script>", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<", json);
    }
}
