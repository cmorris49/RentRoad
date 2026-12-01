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
/// Verifies outbox schema and guarded SQL without opening any SQL Server connection.
/// </summary>
public sealed partial class MessagingSchemaTests
{
    /// <summary>
    /// Allows only one additive table with restrictive historical foreign keys and no backfill.
    /// </summary>
    [Fact]
    public void RentalOutboxMigration_IsAdditive_AndSnapshotMatches()
    {
        var migration=new AddRentalEmailNotificationOutbox();
        var table=Assert.Single(migration.UpOperations.OfType<CreateTableOperation>());
        Assert.Equal(3,migration.UpOperations.Count);
        Assert.Equal("RentalEmailNotifications",table.Name);
        Assert.Equal("MessageId",Assert.Single(table.PrimaryKey!.Columns));
        Assert.Equal(2,table.ForeignKeys.Count);
        Assert.All(table.ForeignKeys,key=>Assert.Equal(ReferentialAction.Restrict,key.OnDelete));
        Assert.Equal(3,table.CheckConstraints.Count);
        Assert.All(migration.UpOperations,operation=>Assert.True(operation is CreateTableOperation or CreateIndexOperation));
        Assert.Equal("RentalEmailNotifications",Assert.IsType<DropTableOperation>(Assert.Single(migration.DownOperations)).Name);
        using var context=OfflineContext();
        Assert.False(context.Database.HasPendingModelChanges());
        var entity=context.Model.FindEntityType(typeof(RentalEmailNotification))!;
        Assert.All(entity.GetForeignKeys(),key=>Assert.Equal(DeleteBehavior.Restrict,key.DeleteBehavior));
        var sql=context.GetService<IMigrator>().GenerateScript(AI_SUMMARY_MIGRATION,OUTBOX_MIGRATION,MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("IF NOT EXISTS",sql);
        Assert.Contains("CREATE TABLE [RentalEmailNotifications]",sql);
        Assert.DoesNotMatch(@"(?im)^\s*(DELETE|UPDATE|MERGE|TRUNCATE|DROP|ALTER)\b",sql);
        Assert.DoesNotContain("INSERT INTO [RentalEmailNotifications]",sql);
        Assert.Equal(ConnectionState.Closed,context.Database.GetDbConnection().State);
    }
}
