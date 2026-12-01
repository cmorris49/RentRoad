using Microsoft.EntityFrameworkCore;
using RentRoad.Data;
using RentRoad.Models;

namespace RentRoad.Tests;

/// <summary>
/// Adapts only the SQL Server computed blob index for isolated SQLite service tests.
/// </summary>
internal sealed class ListingTestDbContext : ApplicationDbContext
{
    /// <summary>
    /// Initializes the test context with an explicitly supplied in-memory connection.
    /// </summary>
    public ListingTestDbContext(DbContextOptions<ApplicationDbContext> options) : base(options)
    {
    }

    /// <summary>
    /// Retains production relationships and checks while replacing the SQL Server-only computed index.
    /// </summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        var images = modelBuilder.Entity<ListingImage>();
        foreach (var index in images.Metadata.GetIndexes()
            .Where(index => index.Properties.Any(property => property.Name == "BlobNameHash")).ToList())
        {
            images.Metadata.RemoveIndex(index);
        }
        images.Ignore("BlobNameHash");
        images.HasIndex(image => new { image.ContainerName, image.BlobName }).IsUnique();
    }
}
