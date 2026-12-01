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
/// Retains the real Azure storage validation while replacing every SDK operation with memory-only test behavior.
/// </summary>
public sealed class InMemoryListingImageStorage : IBlobImageStorageService, IDisposable
{
    public static byte[] Png {get;} = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aN9sAAAAASUVORK5CYII=");
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"rentroad-task13d-{Guid.NewGuid():N}.db");
    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, ForeignKeys = true, Pooling = false, DefaultTimeout = 10
    }.ToString();
    private readonly ImageMvcBlobContainer container = new();
    private readonly AzureBlobImageStorageService inner;
    public int Failures {get;set;}
    public int DelayMilliseconds {get;set;}
    public int Uploads {get;private set;}

    /// <summary>
    /// Creates only a substituted SDK client; no Azure connection is opened.
    /// </summary>
    public InMemoryListingImageStorage()
    {
        inner = new AzureBlobImageStorageService(container, Options.Create(new BlobImageStorageOptions()));
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        command.ExecuteScalar();
    }

    /// <summary>
    /// Removes only the uniquely allocated private fixture database after its host has stopped.
    /// </summary>
    public void Dispose()
    {
        foreach (var suffix in new[] {"", "-wal", "-shm"})
        {
            System.IO.File.Delete(databasePath + suffix);
        }
    }

    /// <summary>
    /// Adds a synthetic existing blob without touching any remote container.
    /// </summary>
    /// <param name="name">The private fixture blob name.</param>
    public void Seed(string name) => container.Blobs[name] = new(Png, "image/png");

    /// <inheritdoc />
    public async Task<StoredBlobImage> UploadAsync(Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        Uploads++;
        await Task.Delay(DelayMilliseconds, cancellationToken);
        if (Failures > 0)
        {
            Failures--;
            throw new BlobImageStorageException(BlobImageStorageFailure.Unavailable, "Synthetic failure");
        }
        return await inner.UploadAsync(content, contentType, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BlobImageDownload> DownloadAsync(string blobName, CancellationToken cancellationToken = default) => inner.DownloadAsync(blobName,cancellationToken);

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string blobName, CancellationToken cancellationToken = default) => inner.ExistsAsync(blobName,cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string blobName, CancellationToken cancellationToken = default) => inner.DeleteAsync(blobName,cancellationToken);
}
