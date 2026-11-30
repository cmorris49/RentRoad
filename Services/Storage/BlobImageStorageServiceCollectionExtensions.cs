using Azure.Storage.Blobs;
using Microsoft.Extensions.Options;

namespace RentRoad.Services.Storage;

/// <summary>
/// Registers listing image storage without contacting Azure or provisioning resources.
/// </summary>
public static class BlobImageStorageServiceCollectionExtensions
{
    /// <summary>
    /// Prefers the App Service connection string with the section connection string as a fallback, resolves the
    /// container name and validates configuration when storage is first resolved.
    /// </summary>
    /// <param name="services">The application service collection to configure.</param>
    /// <param name="configuration">The application configuration containing image storage settings.</param>
    /// <returns>The service collection with the registrations added.</returns>
    public static IServiceCollection AddBlobImageStorage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<BlobImageStorageOptions>()
            .Bind(configuration.GetSection(BlobImageStorageOptions.SECTION_NAME))
            .Configure(options =>
            {
                var connectionString = configuration["RentRoadBlobStorage"];
                if (!string.IsNullOrWhiteSpace(connectionString))
                {
                    options.ConnectionString = connectionString;
                }

                var containerName = configuration[$"{BlobImageStorageOptions.SECTION_NAME}:ContainerName"];
                if (string.IsNullOrWhiteSpace(containerName))
                {
                    containerName = configuration["RentRoadBlobContainerName"];
                }

                options.ContainerName = string.IsNullOrWhiteSpace(containerName)
                    ? BlobImageStorageOptions.DEFAULT_CONTAINER_NAME
                    : containerName;
            })
            .ValidateDataAnnotations();
        services.AddSingleton(provider => CreateContainerClient(provider.GetRequiredService<IOptions<BlobImageStorageOptions>>().Value));
        services.AddSingleton<IBlobImageStorageService, AzureBlobImageStorageService>();
        return services;
    }

    /// <summary>
    /// Constructs an authenticated client without including malformed connection strings in error messages.
    /// </summary>
    /// <param name="options">The image storage configuration and validation limits.</param>
    /// <returns>The client for the configured image storage container.</returns>
    private static BlobContainerClient CreateContainerClient(BlobImageStorageOptions options)
    {
        try
        {
            return new BlobContainerClient(options.ConnectionString, options.ContainerName);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("The Blob Storage connection string is invalid. Configure AzureBlobStorage:ConnectionString or RentRoadBlobStorage through User Secrets or environment variables.");
        }
    }
}
