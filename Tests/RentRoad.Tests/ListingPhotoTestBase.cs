using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Preserves private image storage, photo metadata and HTTP client setup for image/calendar checks.
/// </summary>
public abstract class ListingPhotoTestBase : IAsyncLifetime
{
    protected readonly InMemoryListingImageStorage storage = new();
    protected PublicPagesHost host = null!;
    protected HttpClient owner = null!;

    /// <summary>
    /// Starts the real MVC adapters with private relational and substituted blob services.
    /// </summary>
    /// <returns>Completion of fixture initialization.</returns>
    public async Task InitializeAsync()
    {
        host = ListingPhotoFixture.Host(storage);
        await host.InitializeAsync();
        await ListingPhotoFixture.SeedAsync(host, storage);
        owner = new HttpClient(new HttpClientHandler {AllowAutoRedirect = false}) {BaseAddress = host.Client.BaseAddress};
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
    }

    /// <summary>
    /// Releases only private test resources.
    /// </summary>
    /// <returns>Completion of isolated fixture disposal.</returns>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
        storage.Dispose();
    }

}
