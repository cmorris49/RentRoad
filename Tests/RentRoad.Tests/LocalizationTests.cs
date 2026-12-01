using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Builder;
using RentRoad.Models.Enums;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies shared English lookup, encoded client resources and public MVC behavior without Azure.</summary>
public sealed class LocalizationTests : IClassFixture<PublicPagesHost>
{
    private readonly PublicPagesHost host;

    /// <summary>Retains the private relational MVC fixture.</summary>
    public LocalizationTests(PublicPagesHost host) => this.host = host;

    /// <summary>Finds the repository through the compiled application project.</summary>
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RentRoad.csproj"))) directory = directory.Parent;
        return directory!.FullName;
    }

    /// <summary>Checks every English entry is embedded, unique and accessible through both standard and static presentation lookup.</summary>
    [Fact]
    public void EnglishResources_ResolveEveryKey()
    {
        var text = host.Application.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        var entries = XDocument.Load(Path.Combine(Root(), "Resources/SharedResource.resx")).Descendants("data").ToArray();
        Assert.Equal(entries.Length, entries.Select(entry => entry.Attribute("name")!.Value).Distinct().Count());
        Assert.True(entries.Length > 140);
        foreach (var entry in entries)
        {
            var key = entry.Attribute("name")!.Value;
            Assert.False(text[key].ResourceNotFound, key);
            Assert.Equal(entry.Element("value")!.Value, text[key].Value);
            Assert.Equal(text[key].Value, SharedResource.Get(key));
        }
    }

    /// <summary>Fails when any literal resource reference in the migrated source or gallery lacks an entry.</summary>
    [Fact]
    public void MigratedSource_ContainsNoMissingResourceKeys()
    {
        var text = host.Application.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        var paths = Directory.EnumerateFiles(Path.Combine(Root(), "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Concat(new[] { "ViewComponents/AccountNavigationViewComponent.cs", "Services/Listings/ListingService.cs",
                "ViewModels/Listings/ListingSearchInputViewModel.cs", "wwwroot/js/listing-gallery.js" }.Select(path => Path.Combine(Root(), path)));
        var count = 0;
        foreach (var path in paths)
        foreach (Match match in Regex.Matches(File.ReadAllText(path), "(?:Text|HtmlText)\\[\\s*\"([^\"]+)\"|SharedResource.Get\\(\"([^\"]+)\"|text\\(\"(Gallery\\.[^\"]+)\""))
        {
            var key = match.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value;
            Assert.False(text[key].ResourceNotFound, $"{path}: {key}");
            count++;
        }
        Assert.True(count > 120);
    }

    /// <summary>Checks conditional Razor keys and static presentation/annotation keys introduced by listing localization.</summary>
    [Fact]
    public void ListingPresentation_ResolvesConditionalAndStaticResourceKeys()
    {
        var text = host.Application.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        var paths = new[] { "Views/MyListings", "Views/ListingAvailability", "Views/ListingImages", "ViewModels/Listings", "Localization" }
            .SelectMany(path => Directory.EnumerateFiles(Path.Combine(Root(), path), "*", SearchOption.AllDirectories))
            .Where(path => path.EndsWith(".cshtml", StringComparison.Ordinal) || path.EndsWith(".cs", StringComparison.Ordinal))
            .Append(Path.Combine(Root(), "Views/Listings/Details.cshtml"));
        foreach (var path in paths)
        foreach (Match match in Regex.Matches(File.ReadAllText(path), "\"((?:ListingDetails|Availability|MyListings|ListingEditor|ListingImages|ListingStatus|Common|Currency)\\.[A-Za-z0-9]+)\""))
            Assert.False(text[match.Groups[1].Value].ResourceNotFound, $"{path}: {match.Value}");
        foreach (var status in Enum.GetValues<ListingStatus>())
        {
            Assert.False(text[$"ListingStatus.{status}"].ResourceNotFound);
            Assert.Equal(text[$"ListingStatus.{status}"].Value, ListingDisplayText.Status(status));
        }
    }

    /// <summary>Retains the standard missing-key fallback and exposes ResourceNotFound for detection.</summary>
    [Fact]
    public void MissingResource_IsDetectable()
    {
        var text = host.Application.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        Assert.True(text["Missing.TestKey"].ResourceNotFound);
        Assert.Equal("Missing.TestKey", text["Missing.TestKey"].Value);
        Assert.Equal("Missing.TestKey", SharedResource.Get("Missing.TestKey"));
    }

    /// <summary>Formats complete dynamic sentences and localizes display labels without changing enum identifiers.</summary>
    [Fact]
    public void Formatting_UsesCompleteResourceTemplates()
    {
        var text = host.Application.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        Assert.Equal("Page 2 of 7", text["Browse.PageOf", 2, 7].Value);
        Assert.Equal("1 rental found · Prices per day in CAD", text["Browse.ResultCountOne", 1].Value);
        Assert.Equal("12 rentals found · Prices per day in CAD", text["Browse.ResultCountMany", 12].Value);
        Assert.Equal("Results for “camera & lens”", text["Browse.ResultsFor", "camera & lens"].Value);
        foreach (var category in Enum.GetValues<ListingCategory>()) Assert.Equal(text[$"Category.{category}"].Value, ListingDisplayText.Category(category));
        foreach (var condition in Enum.GetValues<ItemCondition>()) Assert.Equal(text[$"Condition.{condition}"].Value, ListingDisplayText.Condition(condition));
        Assert.Equal("CampingGear", ListingCategory.CampingGear.ToString());
    }

    /// <summary>Defaults to English for unsupported query and header cultures without persisting a preference.</summary>
    [Theory]
    [InlineData("/")]
    [InlineData("/listings")]
    public async Task PublicPages_DefaultToEnglishAsync(string path)
    {
        var options = host.Application.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>().Value;
        Assert.Equal("en", options.DefaultRequestCulture.Culture.Name);
        Assert.Equal(new[] { "en", "fr" }, options.SupportedCultures!.Select(culture => culture.Name));
        Assert.Equal(new[] { "en", "fr" }, options.SupportedUICultures!.Select(culture => culture.Name));
        using var request = new HttpRequestMessage(HttpMethod.Get, path + "?culture=de&ui-culture=de");
        request.Headers.AcceptLanguage.ParseAdd("de-DE");
        using var response = await host.Client.SendAsync(request);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<html lang=\"en\">", html);
        Assert.Contains("Browse Listings", html);
        Assert.Contains("/Identity/Account/Login", html);
        Assert.Contains("/Identity/Account/Register", html);
        Assert.DoesNotContain("Navigation.Home", html);
        Assert.DoesNotContain("Browse.Heading", html);
        Assert.DoesNotContain(response.Headers, header => header.Key == "Set-Cookie" && header.Value.Any(value => value.Contains(".AspNetCore.Culture")));
    }

    /// <summary>Provides the gallery catalogue from actual resources with no executable inline assignments or untranslated keys.</summary>
    [Fact]
    public async Task ClientPayload_MatchesEnglishResourcesAsync()
    {
        var html = await host.Client.GetStringAsync("/listings");
        var json = Regex.Match(html, "<script type=\"application/json\" id=\"rentroad-ui-strings\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value;
        var payload = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
        var text = host.Application.Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        Assert.Equal(16, payload.Count);
        Assert.All(payload, pair => Assert.Equal(text[pair.Key].Value, pair.Value));
        Assert.True(html.IndexOf("localized-ui.js", StringComparison.Ordinal) < html.IndexOf("listing-gallery.js", StringComparison.Ordinal));
        var fixture = File.ReadAllText(Path.Combine(Root(), "Tests/Frontend/LocalizedResourceFixture.js"));
        var fixtureJson = Regex.Match(fixture, "var localizedFixture = (.*?);\\n").Groups[1].Value;
        var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(fixtureJson)!;
        Assert.Equal(payload.OrderBy(pair => pair.Key), expected.Where(pair => pair.Key.StartsWith("Gallery.", StringComparison.Ordinal)).OrderBy(pair => pair.Key));
    }

    /// <summary>Escapes translated script delimiters in the actual Razor JSON bridge while retaining the original plain-text value.</summary>
    [Fact]
    public async Task ClientPayload_HtmlSensitiveValuesAreSafelyEncodedAsync()
    {
        var fixture = new PublicPagesHost
        {
            ConfigureServices = services => services.AddSingleton<IStringLocalizer<SharedResource>>(provider =>
                new HostileGalleryText(provider.GetRequiredService<IStringLocalizerFactory>().Create(typeof(SharedResource))))
        };
        await fixture.InitializeAsync();
        try
        {
            fixture.Client.DefaultRequestHeaders.Add("X-Test-Owner", "true");
            var html = await fixture.Client.GetStringAsync("/my/listings/create");
            var json = Regex.Match(html, "<script type=\"application/json\" id=\"rentroad-ui-strings\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value;
            Assert.DoesNotContain("</script>", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img", json);
            var payload = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
            Assert.Equal(HostileGalleryText.VALUE, payload["Gallery.Unavailable"]);
            Assert.Equal(HostileGalleryText.VALUE, payload["ListingEditor.ReviewHeading"]);
        }
        finally { await fixture.DisposeAsync(); }
    }

    /// <summary>Overrides one translation exclusively inside an isolated host to verify encoding at the Razor boundary.</summary>
    private sealed class HostileGalleryText : IStringLocalizer<SharedResource>
    {
        public const string VALUE = "</script><img src=x onerror=alert(1)> & \"quoted\"";
        private readonly IStringLocalizer inner;
        /// <summary>Retains standard resources for all unaffected keys.</summary>
        public HostileGalleryText(IStringLocalizer inner) => this.inner = inner;
        public LocalizedString this[string name] => inner[name];
        public LocalizedString this[string name, params object[] arguments] => inner[name, arguments];
        /// <summary>Supplies the unsafe-looking test text as translation content, never executable markup.</summary>
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => inner.GetAllStrings(includeParentCultures)
            .Select(value => value.Name is "Gallery.Unavailable" or "ListingEditor.ReviewHeading" ? new LocalizedString(value.Name, VALUE) : value);
    }
}
