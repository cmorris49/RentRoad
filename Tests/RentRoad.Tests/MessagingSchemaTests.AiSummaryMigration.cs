using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RentRoad.Data.Migrations;
using RentRoad.Models;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies the additive AI cache schema using the production SQL Server model without a database connection.
/// </summary>
public sealed partial class MessagingSchemaTests
{
    /// <summary>
    /// Confirms that the migration creates only the new cache and retains all historical entities and records.
    /// </summary>
    [Fact]
    public void AiSummaryMigrationIsAdditiveAndSnapshotMatches()
    {
        var migration = new AddListingAiReviewSummaries();
        var table = Assert.IsType<CreateTableOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal("ListingReviewSummaries", table.Name);
        Assert.Equal("ListingId", Assert.Single(table.PrimaryKey!.Columns));
        var foreignKey = Assert.Single(table.ForeignKeys);
        Assert.Equal("Listings", foreignKey.PrincipalTable);
        Assert.Equal(ReferentialAction.Restrict, foreignKey.OnDelete);
        Assert.Equal(3, table.CheckConstraints.Count);
        var down = Assert.IsType<DropTableOperation>(Assert.Single(migration.DownOperations));
        Assert.Equal("ListingReviewSummaries", down.Name);
        using var context = OfflineContext();
        Assert.False(context.Database.HasPendingModelChanges());
        var entity = context.Model.FindEntityType(typeof(ListingReviewSummary))!;
        Assert.Equal(DeleteBehavior.Restrict, Assert.Single(entity.GetForeignKeys()).DeleteBehavior);
        Assert.Equal(1000, entity.FindProperty(nameof(ListingReviewSummary.SummaryText))!.GetMaxLength());
        var sql = context.GetService<IMigrator>().GenerateScript(APPROVAL_EVENT_MIGRATION, AI_SUMMARY_MIGRATION,
            MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("CREATE TABLE [ListingReviewSummaries]", sql);
        Assert.Contains("IF NOT EXISTS", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(DELETE|UPDATE|MERGE|TRUNCATE|DROP|ALTER)\b", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
