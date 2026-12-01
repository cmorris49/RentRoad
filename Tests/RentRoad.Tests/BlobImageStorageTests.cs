using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises image storage using only in-memory Azure SDK substitutes, without loading secrets or making requests.
/// </summary>
public sealed class BlobImageStorageTests
{
    private readonly FakeContainer container = new();

    /// <summary>
    /// Verifies supported signatures, canonical MIME types, metadata, no-overwrite conditions, and stream ownership.
    /// </summary>
    [Theory]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData("image/png", ".png")]
    [InlineData("image/webp", ".webp")]
    public async Task UploadAsync_StoresValidatedBytesAndMetadata(string contentType, string extension)
    {
        var bytes = ImageBytes(contentType);
        await using var input = new NonSeekableStream(bytes);

        var result = await Service().UploadAsync(input, $"  {contentType.ToUpperInvariant()}  ");

        Assert.Equal("listing-images", result.ContainerName);
        Assert.Equal(contentType, result.ContentType);
        Assert.Equal(bytes.Length, result.SizeBytes);
        Assert.StartsWith("images/", result.BlobName);
        Assert.EndsWith(extension, result.BlobName);
        Assert.True(Guid.TryParseExact(Path.GetFileNameWithoutExtension(result.BlobName), "N", out _));
        Assert.Equal(bytes, container.Blobs[result.BlobName].Bytes);
        Assert.Equal(contentType, container.LastUpload!.HttpHeaders.ContentType);
        Assert.Equal(ETag.All, container.LastUpload.Conditions.IfNoneMatch);
        Assert.True(input.CanRead);
    }

    /// <summary>
    /// Verifies repeated uploads receive distinct names even for identical image bytes.
    /// </summary>
    [Fact]
    public async Task UploadAsync_GeneratesUniqueNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < 100; index++)
        {
            await using var input = new MemoryStream(ImageBytes("image/png"));
            Assert.True(names.Add((await Service().UploadAsync(input, "image/png")).BlobName));
        }
        Assert.Equal(100, container.Blobs.Count);
    }

    /// <summary>
    /// Verifies unsupported MIME types are rejected before any storage access.
    /// </summary>
    [Theory]
    [InlineData("image/gif")]
    [InlineData("image/svg+xml")]
    [InlineData("text/html")]
    [InlineData("")]
    [InlineData(null)]
    public async Task UploadAsync_RejectsUnsupportedTypes(string? contentType)
    {
        await using var input = new MemoryStream(ImageBytes("image/png"));

        await Assert.ThrowsAsync<ArgumentException>(() => Service().UploadAsync(input, contentType!));

        Assert.Equal(0, container.PropertyReads);
        Assert.Empty(container.Blobs);
        Assert.True(input.CanRead);
    }

    /// <summary>
    /// Verifies signatures must match the declared type, including truncated WebP and empty uploads.
    /// </summary>
    [Theory]
    [InlineData("image/png", "image/jpeg")]
    [InlineData("image/jpeg", "image/webp")]
    [InlineData("image/webp", "image/png")]
    [InlineData("empty", "image/png")]
    [InlineData("truncated", "image/webp")]
    public async Task UploadAsync_RejectsEmptyTruncatedAndMismatchedBytes(string bytesType, string contentType)
    {
        var bytes = bytesType == "empty" ? Array.Empty<byte>()
            : bytesType == "truncated" ? "RIFFxxxxWEBP"u8.ToArray() : ImageBytes(bytesType);
        await using var input = new MemoryStream(bytes);

        await Assert.ThrowsAsync<ArgumentException>(() => Service().UploadAsync(input, contentType));

        Assert.Equal(0, container.PropertyReads);
        Assert.Empty(container.Blobs);
    }

    /// <summary>
    /// Verifies actual byte counts enforce the exact limit for non-seekable, short-read streams.
    /// </summary>
    [Fact]
    public async Task UploadAsync_EnforcesActualSizeAndAllowsTheExactLimit()
    {
        var bytes = ImageBytes("image/png");
        await using var exact = new NonSeekableStream(bytes);
        await using var excessive = new NonSeekableStream(bytes.Concat(new byte[] { 0 }).ToArray());
        var service = Service(bytes.Length);

        Assert.Equal(bytes.Length, (await service.UploadAsync(exact, "image/png")).SizeBytes);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UploadAsync(excessive, "image/png"));

        Assert.Single(container.Blobs);
        Assert.True(excessive.CanRead);
    }

    /// <summary>
    /// Verifies uploads read only the remaining bytes without rewinding or closing caller-owned streams.
    /// </summary>
    [Fact]
    public async Task UploadAsync_UsesTheCurrentStreamPositionAndRejectsUnreadableStreams()
    {
        await using var input = new MemoryStream(new byte[] { 0 }.Concat(ImageBytes("image/png")).ToArray());
        input.Position = 1;
        Assert.Equal(ImageBytes("image/png").Length, (await Service().UploadAsync(input, "image/png")).SizeBytes);
        var disposed = new MemoryStream();
        disposed.Dispose();
        await Assert.ThrowsAsync<ArgumentException>(() => Service().UploadAsync(disposed, "image/png"));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Service().UploadAsync(null!, "image/png"));
    }

    /// <summary>
    /// Verifies server-side downloads return the correct bytes and metadata, and release their owned stream.
    /// </summary>
    [Fact]
    public async Task DownloadAsync_ReturnsAnOwnedStreamAndMetadata()
    {
        await using var input = new MemoryStream(ImageBytes("image/png"));
        var stored = await Service().UploadAsync(input, "image/png");
        var download = await Service().DownloadAsync(stored.BlobName);
        await using var copied = new MemoryStream();

        await download.Content.CopyToAsync(copied);

        Assert.Equal(ImageBytes("image/png"), copied.ToArray());
        Assert.Equal(stored.ContentType, download.ContentType);
        Assert.Equal(stored.SizeBytes, download.SizeBytes);
        await download.DisposeAsync();
        Assert.False(download.Content.CanRead);
    }

    /// <summary>
    /// Verifies unsafe stored MIME types, empty blobs, and excessive sizes are rejected and streams released.
    /// </summary>
    [Theory]
    [InlineData("text/html", 8)]
    [InlineData("image/png", 0)]
    [InlineData("image/png", 9)]
    public async Task DownloadAsync_RejectsInvalidStoredMetadata(string contentType, int size)
    {
        container.Blobs.Add("selected", new StoredBytes(new byte[size], contentType));

        var failure = await Assert.ThrowsAsync<BlobImageStorageException>(() => Service(8).DownloadAsync("selected"));

        Assert.Equal(BlobImageStorageFailure.InvalidStoredImage, failure.Failure);
        Assert.False(container.LastDownload!.CanRead);
    }

    /// <summary>
    /// Verifies existence checks and idempotent deletion affect only the selected blob.
    /// </summary>
    [Fact]
    public async Task ExistsAndDeleteAsync_PreserveOtherBlobsAndHandleMissingBlobs()
    {
        container.Blobs.Add("selected", new StoredBytes(ImageBytes("image/png"), "image/png"));
        container.Blobs.Add("other", new StoredBytes(ImageBytes("image/jpeg"), "image/jpeg"));
        var service = Service();

        Assert.True(await service.ExistsAsync("selected"));
        Assert.False(await service.ExistsAsync("missing"));
        Assert.True(await service.DeleteAsync("selected"));
        Assert.False(await service.DeleteAsync("selected"));
        Assert.True(await service.ExistsAsync("other"));
        var failure = await Assert.ThrowsAsync<BlobImageStorageException>(() => service.DownloadAsync("selected"));
        Assert.Equal(BlobImageStorageFailure.NotFound, failure.Failure);
        Assert.Single(container.Blobs);
    }

    /// <summary>
    /// Verifies public containers are rejected for every storage operation without touching blob data.
    /// </summary>
    [Theory]
    [InlineData("Upload")]
    [InlineData("Download")]
    [InlineData("Exists")]
    [InlineData("Delete")]
    public async Task Storage_RejectsPublicContainers(string operation)
    {
        foreach (var access in new[] { PublicAccessType.Blob, PublicAccessType.BlobContainer })
        {
            container.PublicAccess = access;
            var failure = await Assert.ThrowsAsync<BlobImageStorageException>(() => InvokeAsync(operation));
            Assert.Equal(BlobImageStorageFailure.ContainerNotPrivate, failure.Failure);
        }
        Assert.Equal(0, container.BlobOperations);
    }

    /// <summary>
    /// Verifies SDK failures remain distinct from missing blobs and cannot expose raw diagnostic secrets.
    /// </summary>
    [Theory]
    [InlineData("Upload", 403, BlobImageStorageFailure.AccessDenied)]
    [InlineData("Download", 401, BlobImageStorageFailure.AccessDenied)]
    [InlineData("Download", 404, BlobImageStorageFailure.NotFound)]
    [InlineData("Exists", 403, BlobImageStorageFailure.AccessDenied)]
    [InlineData("Delete", 503, BlobImageStorageFailure.Unavailable)]
    [InlineData("Upload", 412, BlobImageStorageFailure.Conflict)]
    [InlineData("Delete", 409, BlobImageStorageFailure.Conflict)]
    [InlineData("Upload", 500, BlobImageStorageFailure.Unavailable)]
    public async Task Storage_TranslatesFailuresSafely(string operation, int status, BlobImageStorageFailure expected)
    {
        container.BlobFailure = new RequestFailedException(status, "secret diagnostic details");

        var failure = await Assert.ThrowsAsync<BlobImageStorageException>(() => InvokeAsync(operation));

        Assert.Equal(expected, failure.Failure);
        Assert.DoesNotContain("secret", failure.ToString());
        Assert.Null(failure.InnerException);
    }

    /// <summary>
    /// Verifies a missing or inaccessible container is reported rather than mistaken for an absent image.
    /// </summary>
    [Fact]
    public async Task ExistsAsync_DoesNotHideMissingContainerFailures()
    {
        container.PropertyFailure = new RequestFailedException(404, "Container missing");

        var failure = await Assert.ThrowsAsync<BlobImageStorageException>(() => Service().ExistsAsync("selected"));

        Assert.Equal(BlobImageStorageFailure.NotFound, failure.Failure);
        Assert.Equal(0, container.BlobOperations);
    }

    /// <summary>
    /// Verifies network failures are reported safely and cancellation is never converted into a storage error.
    /// </summary>
    [Theory]
    [InlineData("Upload")]
    [InlineData("Download")]
    [InlineData("Exists")]
    [InlineData("Delete")]
    public async Task Storage_HandlesNetworkFailuresAndCancellation(string operation)
    {
        container.PropertyFailure = new HttpRequestException("secret endpoint details");
        var failure = await Assert.ThrowsAsync<BlobImageStorageException>(() => InvokeAsync(operation));
        Assert.Equal(BlobImageStorageFailure.Unavailable, failure.Failure);
        Assert.DoesNotContain("secret", failure.ToString());
        container.PropertyFailure = null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(operation, cancellation.Token));
        Assert.Equal(0, container.BlobOperations);
    }

    /// <summary>
    /// Verifies metadata operations reject invalid names before reaching Azure.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("bad\nname")]
    public async Task Storage_RejectsInvalidNames(string name)
    {
        var service = Service();
        await Assert.ThrowsAsync<ArgumentException>(() => service.DownloadAsync(name));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ExistsAsync(name));
        await Assert.ThrowsAsync<ArgumentException>(() => service.DeleteAsync(name));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ExistsAsync(new string('a', 1025)));
        Assert.Equal(0, container.PropertyReads);
    }

    /// <summary>
    /// Verifies DI binds nonsecret settings and resolves the singleton service without making storage requests.
    /// </summary>
    [Fact]
    public void Registration_BindsOptionsAndAllowsAnIsolatedClient()
    {
        var settings = Settings();
        settings["AzureBlobStorage:MaxImageSizeBytes"] = "1234";
        using var provider = Provider(settings, container);

        var first = provider.GetRequiredService<IBlobImageStorageService>();

        Assert.Same(first, provider.GetRequiredService<IBlobImageStorageService>());
        Assert.Equal(1234, provider.GetRequiredService<IOptions<BlobImageStorageOptions>>().Value.MaxImageSizeBytes);
        Assert.Equal(0, container.PropertyReads);
    }

    /// <summary>
    /// Verifies the App Service connection string takes priority and blank App Service values retain local settings.
    /// </summary>
    [Theory]
    [InlineData(null, "synthetic-hosted", "synthetic-hosted")]
    [InlineData("", "synthetic-hosted", "synthetic-hosted")]
    [InlineData(" \t", "synthetic-hosted", "synthetic-hosted")]
    [InlineData("synthetic-local", "synthetic-hosted", "synthetic-hosted")]
    [InlineData("synthetic-local", null, "synthetic-local")]
    [InlineData("synthetic-local", "", "synthetic-local")]
    [InlineData("synthetic-local", " \t", "synthetic-local")]
    public void Registration_PrefersAppServiceConnectionString(string? local, string? appService, string expected)
    {
        var settings = Settings();
        settings["AzureBlobStorage:ConnectionString"] = local;
        settings["RentRoadBlobStorage"] = appService;
        using var provider = Provider(settings, container);

        var options = provider.GetRequiredService<IOptions<BlobImageStorageOptions>>().Value;

        Assert.Equal(expected, options.ConnectionString);
        Assert.Equal(0, container.PropertyReads);
    }

    /// <summary>
    /// Verifies explicit local and App Service container names take precedence over the application default.
    /// </summary>
    [Theory]
    [InlineData("rentroad-listing-images", null, "rentroad-listing-images")]
    [InlineData("local-images", "rentroad-listing-images", "local-images")]
    [InlineData("rentroad-listing-images", " ", "rentroad-listing-images")]
    [InlineData("listing-images", "rentroad-listing-images", "listing-images")]
    [InlineData(null, "rentroad-listing-images", "rentroad-listing-images")]
    [InlineData("", "rentroad-listing-images", "rentroad-listing-images")]
    [InlineData(" \t", "rentroad-listing-images", "rentroad-listing-images")]
    [InlineData(null, null, "listing-images")]
    [InlineData(null, "", "listing-images")]
    [InlineData(null, " \t", "listing-images")]
    [InlineData("", null, "listing-images")]
    [InlineData(" \t", "", "listing-images")]
    [InlineData("", " ", "listing-images")]
    public void Registration_ResolvesContainerNameWithApplicationDefaults(string? primary, string? fallback, string expected)
    {
        var settings = Settings();
        settings.Remove("AzureBlobStorage:ContainerName");
        if (primary is not null)
        {
            settings["AzureBlobStorage:ContainerName"] = primary;
        }
        settings["RentRoadBlobContainerName"] = fallback;
        using var provider = Provider(settings, container);

        var options = provider.GetRequiredService<IOptions<BlobImageStorageOptions>>().Value;

        Assert.Equal(expected, options.ContainerName);
        Assert.Equal(0, container.PropertyReads);
    }

    /// <summary>
    /// Verifies App Service container names retain the existing container naming validation.
    /// </summary>
    [Theory]
    [InlineData("UPPERCASE")]
    [InlineData("a--b")]
    public void Registration_ValidatesFallbackContainerName(string fallback)
    {
        var settings = Settings();
        settings.Remove("AzureBlobStorage:ContainerName");
        settings["RentRoadBlobContainerName"] = fallback;
        using var provider = Provider(settings, container);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IBlobImageStorageService>());
    }

    /// <summary>
    /// Verifies missing credentials, invalid container names, and excessive size limits fail at first resolution.
    /// </summary>
    [Theory]
    [InlineData("ConnectionString", "")]
    [InlineData("ContainerName", "UPPERCASE")]
    [InlineData("ContainerName", "a--b")]
    [InlineData("ContainerName", "ab")]
    [InlineData("ContainerName", "-abc")]
    [InlineData("MaxImageSizeBytes", "0")]
    [InlineData("MaxImageSizeBytes", "20971521")]
    public void Registration_ValidatesConfiguration(string key, string value)
    {
        var settings = Settings();
        settings[$"AzureBlobStorage:{key}"] = value;
        using var provider = Provider(settings, container);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IBlobImageStorageService>());
    }

    /// <summary>
    /// Verifies malformed authentication configuration is sanitized without retaining the original exception.
    /// </summary>
    [Theory]
    [InlineData("AzureBlobStorage:ConnectionString")]
    [InlineData("RentRoadBlobStorage")]
    public void Registration_DoesNotExposeMalformedConnectionStrings(string connectionStringKey)
    {
        var settings = Settings();
        var connectionString = settings["AzureBlobStorage:ConnectionString"];
        settings.Remove("AzureBlobStorage:ConnectionString");
        settings[connectionStringKey] = connectionString;
        using var provider = Provider(settings);

        var failure = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IBlobImageStorageService>());

        Assert.DoesNotContain("synthetic-secret", failure.ToString());
        Assert.Null(failure.InnerException);
    }

    /// <summary>
    /// Verifies a syntactically valid synthetic credential can construct the registered client without a request.
    /// </summary>
    [Theory]
    [InlineData("AzureBlobStorage:ConnectionString", "AzureBlobStorage:ContainerName")]
    [InlineData("AzureBlobStorage:ConnectionString", "RentRoadBlobContainerName")]
    [InlineData("RentRoadBlobStorage", "AzureBlobStorage:ContainerName")]
    [InlineData("RentRoadBlobStorage", "RentRoadBlobContainerName")]
    public void Registration_ConstructsAnAuthenticatedClientWithoutNetworkAccess(string connectionStringKey, string containerNameKey)
    {
        var settings = Settings();
        settings.Remove("AzureBlobStorage:ConnectionString");
        settings.Remove("AzureBlobStorage:ContainerName");
        settings[connectionStringKey] =
            $"BlobEndpoint=https://storage.invalid;AccountName=synthetic;AccountKey={Convert.ToBase64String(new byte[32])}";
        settings[containerNameKey] = "rentroad-listing-images";
        using var provider = Provider(settings);

        Assert.IsType<AzureBlobImageStorageService>(provider.GetRequiredService<IBlobImageStorageService>());
        Assert.Equal("rentroad-listing-images", provider.GetRequiredService<BlobContainerClient>().Name);
    }

    /// <summary>
    /// Verifies unencrypted endpoints are rejected before storage can be accessed.
    /// </summary>
    [Fact]
    public void Service_RejectsUnencryptedEndpoints()
    {
        var insecure = new BlobContainerClient(new Uri("http://storage.invalid/listing-images"));

        Assert.Throws<InvalidOperationException>(() => new AzureBlobImageStorageService(insecure,
            Options.Create(new BlobImageStorageOptions())));
    }

    /// <summary>
    /// Constructs the service with an in-memory SDK substitute and a selected byte limit.
    /// </summary>
    private AzureBlobImageStorageService Service(int maxBytes = 1024) => new(container,
        Options.Create(new BlobImageStorageOptions { MaxImageSizeBytes = maxBytes }));

    /// <summary>
    /// Invokes a storage operation for shared private-container and failure tests.
    /// </summary>
    private async Task InvokeAsync(string operation, CancellationToken cancellationToken = default)
    {
        var service = Service();
        await using var input = new MemoryStream(ImageBytes("image/png"));
        switch (operation)
        {
            case "Upload": await service.UploadAsync(input, "image/png", cancellationToken); break;
            case "Download": await using (await service.DownloadAsync("selected", cancellationToken)) { } break;
            case "Exists": await service.ExistsAsync("selected", cancellationToken); break;
            default: await service.DeleteAsync("selected", cancellationToken); break;
        }
    }

    /// <summary>
    /// Creates synthetic header fixtures for signature validation rather than full format decoding.
    /// </summary>
    private static byte[] ImageBytes(string contentType) => contentType switch
    {
        "image/jpeg" => new byte[] { 0xff, 0xd8, 0xff, 0xe0, 0, 0, 0xff, 0xd9 },
        "image/png" => new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a },
        _ => "RIFFxxxxWEBPVP8 "u8.ToArray()
    };

    /// <summary>
    /// Provides deliberately invalid synthetic credentials that cannot authenticate to an Azure account.
    /// </summary>
    private static Dictionary<string, string?> Settings() => new()
    {
        ["AzureBlobStorage:ConnectionString"] = "synthetic-secret-not-a-connection-string",
        ["AzureBlobStorage:ContainerName"] = "listing-images"
    };

    /// <summary>
    /// Layers synthetic configuration over the committed application defaults without loading secrets and
    /// optionally replaces the Azure SDK client before first resolution.
    /// </summary>
    private static ServiceProvider Provider(Dictionary<string, string?> settings, FakeContainer? replacement = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection().AddBlobImageStorage(configuration);
        if (replacement is not null)
        {
            services.AddSingleton<BlobContainerClient>(replacement);
        }
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Holds synthetic bytes in the in-memory fake container.
    /// </summary>
    private sealed record StoredBytes(byte[] Bytes, string ContentType);

    /// <summary>
    /// Substitutes all used container operations so tests cannot make network requests.
    /// </summary>
    private sealed class FakeContainer : BlobContainerClient
    {
        public Dictionary<string, StoredBytes> Blobs { get; } = new(StringComparer.Ordinal);
        public PublicAccessType? PublicAccess { get; set; }
        public Exception? PropertyFailure { get; set; }
        public Exception? BlobFailure { get; set; }
        public int PropertyReads { get; private set; }
        public int BlobOperations { get; set; }
        public BlobUploadOptions? LastUpload { get; set; }
        public Stream? LastDownload { get; set; }

        /// <summary>
        /// Uses a reserved invalid hostname as an additional safeguard against accidental Azure access.
        /// </summary>
        public FakeContainer() : base(new Uri("https://storage.invalid/listing-images"))
        {
        }

        /// <summary>
        /// Supplies access settings or injected failures without reading Azure configuration.
        /// </summary>
        public override Task<Response<BlobContainerProperties>> GetPropertiesAsync(BlobRequestConditions? conditions = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PropertyReads++;
            if (PropertyFailure is not null)
            {
                throw PropertyFailure;
            }
            return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContainerProperties(default, default,
                publicAccess: PublicAccess), null!));
        }

        /// <summary>
        /// Produces a blob substitute scoped to this in-memory container.
        /// </summary>
        public override BlobClient GetBlobClient(string blobName) => new FakeBlob(this, blobName);
    }

    /// <summary>
    /// Substitutes all used blob operations with in-memory state and controllable failures.
    /// </summary>
    private sealed class FakeBlob : BlobClient
    {
        private readonly FakeContainer container;
        private readonly string name;

        /// <summary>
        /// Selects the in-memory blob and retains no real credentials.
        /// </summary>
        public FakeBlob(FakeContainer container, string name) : base(new Uri("https://storage.invalid/listing-images/unused"))
        {
            this.container = container;
            this.name = name;
        }

        /// <summary>
        /// Records upload options and copies bytes, refusing to overwrite any stored blob.
        /// </summary>
        public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options,
            CancellationToken cancellationToken = default)
        {
            CheckFailure(cancellationToken);
            container.LastUpload = options;
            await using var copied = new MemoryStream();
            await content.CopyToAsync(copied, cancellationToken);
            if (!container.Blobs.TryAdd(name, new StoredBytes(copied.ToArray(), options.HttpHeaders.ContentType)))
            {
                throw new RequestFailedException(412, "Blob already exists");
            }
            return Response.FromValue(BlobsModelFactory.BlobContentInfo(default, default, null, null, 0), null!);
        }

        /// <summary>
        /// Opens a disposable in-memory stream with the stored image metadata.
        /// </summary>
        public override Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(BlobDownloadOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CheckFailure(cancellationToken);
            if (!container.Blobs.TryGetValue(name, out var stored))
            {
                throw new RequestFailedException(404, "Blob missing");
            }
            var stream = new MemoryStream(stored.Bytes, writable: false);
            container.LastDownload = stream;
            var details = BlobsModelFactory.BlobDownloadDetails(contentLength: stored.Bytes.Length, contentType: stored.ContentType);
            return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobDownloadStreamingResult(stream, details), null!));
        }

        /// <summary>
        /// Checks in-memory state while preserving injected authorization or connectivity failures.
        /// </summary>
        public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken = default)
        {
            CheckFailure(cancellationToken);
            return Task.FromResult(Response.FromValue(container.Blobs.ContainsKey(name), null!));
        }

        /// <summary>
        /// Removes only the selected in-memory blob and reports whether it existed.
        /// </summary>
        public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption = default,
            BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default)
        {
            CheckFailure(cancellationToken);
            return Task.FromResult(Response.FromValue(container.Blobs.Remove(name), null!));
        }

        /// <summary>
        /// Applies cancellation and configured failures before any simulated data operation.
        /// </summary>
        private void CheckFailure(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            container.BlobOperations++;
            if (container.BlobFailure is not null)
            {
                throw container.BlobFailure;
            }
        }
    }

    /// <summary>
    /// Provides short reads while making length and seeking unavailable to the upload implementation.
    /// </summary>
    private sealed class NonSeekableStream : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>
        /// Wraps synthetic image bytes without exposing a usable length or position.
        /// </summary>
        public NonSeekableStream(byte[] bytes) : base(bytes, writable: false)
        {
        }

        /// <summary>
        /// Reads at most three bytes to exercise complete buffering across partial reads.
        /// </summary>
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
    }
}
