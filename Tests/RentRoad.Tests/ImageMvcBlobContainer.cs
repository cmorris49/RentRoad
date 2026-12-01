using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace RentRoad.Tests;

/// <summary>
/// Substitutes every used Azure SDK operation while retaining the real storage service's validation and metadata logic.
/// </summary>
internal sealed class ImageMvcBlobContainer : BlobContainerClient
{
    internal sealed record ImageBytes(byte[] Bytes, string ContentType);
    public Dictionary<string, ImageBytes> Blobs { get; } = new(StringComparer.Ordinal);
    public int Downloads { get; private set; }
    public int Deletes { get; private set; }
    public int DeleteFailures { get; set; }
    public int? DownloadFailureStatus { get; set; }
    public Func<Task>? BeforeDownloadReturns { get; set; }
    public MemoryStream? LastDownload { get; private set; }

    /// <summary>
    /// Selects a reserved invalid endpoint without credentials; all used methods are overridden to prohibit requests.
    /// </summary>
    public ImageMvcBlobContainer() : base(new Uri("https://storage.invalid/listing-images"))
    {
    }

    /// <summary>
    /// Supplies an existing private container without provisioning resources or reading settings.
    /// </summary>
    public override Task<Response<BlobContainerProperties>> GetPropertiesAsync(BlobRequestConditions? conditions = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContainerProperties(default, default, publicAccess: null), null!));
    }

    /// <summary>
    /// Creates a blob substitute backed exclusively by this in-memory dictionary.
    /// </summary>
    public override BlobClient GetBlobClient(string blobName) => new ImageBlob(this, blobName);

    /// <summary>
    /// Implements blob operations entirely in memory, with controlled faults and visibility-change hooks.
    /// </summary>
    private sealed class ImageBlob : BlobClient
    {
        private readonly ImageMvcBlobContainer container;
        private readonly string name;

        /// <summary>
        /// Associates a server-generated blob name with its in-memory container.
        /// </summary>
        public ImageBlob(ImageMvcBlobContainer container, string name) : base(new Uri("https://storage.invalid/listing-images/unused"))
        {
            this.container = container;
            this.name = name;
        }

        /// <summary>
        /// Stores already-validated upload bytes without overwriting existing state or issuing network requests.
        /// </summary>
        public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options,
            CancellationToken cancellationToken = default)
        {
            await using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            if (!container.Blobs.TryAdd(name, new ImageBytes(copy.ToArray(), options.HttpHeaders.ContentType)))
            {
                throw new RequestFailedException(412, "Synthetic no-overwrite conflict");
            }
            return Response.FromValue(BlobsModelFactory.BlobContentInfo(default, default, null, null, 0), null!);
        }

        /// <summary>
        /// Opens a tracked memory stream and optionally changes test state before the caller can authorize the completed open.
        /// </summary>
        public override async Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(BlobDownloadOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            container.Downloads++;
            if (container.DownloadFailureStatus.HasValue)
            {
                throw new RequestFailedException(container.DownloadFailureStatus.Value, "private-storage-diagnostic");
            }
            if (!container.Blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Synthetic absent blob");
            }
            var stream = new MemoryStream(blob.Bytes, writable: false);
            container.LastDownload = stream;
            try
            {
                if (container.BeforeDownloadReturns is not null) await container.BeforeDownloadReturns();
                return Response.FromValue(BlobsModelFactory.BlobDownloadStreamingResult(stream,
                    BlobsModelFactory.BlobDownloadDetails(contentLength: blob.Bytes.Length, contentType: blob.ContentType)), null!);
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Simulates idempotent deletion or temporary storage failures without touching an Azure account.
        /// </summary>
        public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption = default,
            BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            container.Deletes++;
            if (container.DeleteFailures-- > 0) throw new RequestFailedException(503, "Synthetic deletion outage");
            return Task.FromResult(Response.FromValue(container.Blobs.Remove(name), null!));
        }

        /// <summary>
        /// Checks only private in-memory state.
        /// </summary>
        public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(container.Blobs.ContainsKey(name), null!));
    }
}
