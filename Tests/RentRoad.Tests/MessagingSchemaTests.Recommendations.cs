using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RentRoad.Data.Migrations;
using RentRoad.Models;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Reviews Task 14 SQL Server changes without opening a database connection.</summary>
public sealed partial class MessagingSchemaTests
{
    /// <summary>Limits the migration to activity retention indexing and account-deletion cleanup.</summary>
    [Fact]
    public void RecommendationMigration_PreservesExistingApplicationRecordsAndMatchesSnapshot()
    {
        var migration = new AddRecommendationActivityRetention();
        Assert.Equal(3, migration.UpOperations.Count);
        var drop = Assert.IsType<DropForeignKeyOperation>(migration.UpOperations[0]);
        Assert.Equal("UserActivities", drop.Table);
        var index = Assert.IsType<CreateIndexOperation>(migration.UpOperations[1]);
        Assert.Equal(new[] {"CreatedAtUtc"}, index.Columns);
        Assert.Equal("UserActivities", index.Table);
        var foreignKey = Assert.IsType<AddForeignKeyOperation>(migration.UpOperations[2]);
        Assert.Equal("AspNetUsers", foreignKey.PrincipalTable);
        Assert.Equal(ReferentialAction.Cascade, foreignKey.OnDelete);
        Assert.Equal(3, migration.DownOperations.Count);
        Assert.Equal(ReferentialAction.Restrict, Assert.IsType<AddForeignKeyOperation>(migration.DownOperations[2]).OnDelete);
        using var context = OfflineContext();
        Assert.False(context.Database.HasPendingModelChanges());
        var activity = context.Model.FindEntityType(typeof(UserActivity))!;
        Assert.Equal(DeleteBehavior.Cascade, activity.GetForeignKeys().Single(key => key.PrincipalEntityType.ClrType == typeof(ApplicationUser)).DeleteBehavior);
        Assert.Equal(DeleteBehavior.Restrict, activity.GetForeignKeys().Single(key => key.PrincipalEntityType.ClrType == typeof(Listing)).DeleteBehavior);
        var sql = context.GetService<IMigrator>().GenerateScript(OUTBOX_MIGRATION, RECOMMENDATION_MIGRATION,
            MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("IF NOT EXISTS", sql);
        Assert.Contains("CREATE INDEX [IX_UserActivities_CreatedAtUtc]", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(DELETE|UPDATE|MERGE|TRUNCATE|DROP TABLE|CREATE TABLE)\b", sql);
        Assert.DoesNotContain("DROP COLUMN", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
    /// <summary>Checks actual production candidate and card query translation using SQL Server without connecting.</summary>
    [Fact]
    public void RecommendationQueries_TranslateToBoundedSqlServerCommands()
    {
        using var context = OfflineContext();
        var eligible = context.Listings.Where(item => item.Status == RentRoad.Models.Enums.ListingStatus.Published
            && item.OwnerId != "synthetic-account");
        var method = typeof(RentRoad.Services.Recommendations.ListingRecommendationService).GetMethod("CandidateIds",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var query = (IQueryable<int>)method.Invoke(null, [eligible])!;
        var sql = query.ToQueryString();
        Assert.Contains("UNION ALL", sql);
        Assert.Contains("TOP(", sql);
        Assert.Contains("ORDER BY", sql);
        var projection = typeof(RentRoad.Services.Listings.ListingService).GetMethod("ProjectSummaries",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var cards = (IQueryable<RentRoad.Services.Listings.ListingSummary>)projection.Invoke(null,
            [eligible.Where(item => new[] {8, 12}.Contains(item.ListingId))])!;
        Assert.Contains("ListingImages", cards.ToQueryString());
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
