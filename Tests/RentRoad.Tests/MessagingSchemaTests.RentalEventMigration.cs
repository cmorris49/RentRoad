using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RentRoad.Data.Migrations;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Inspects the Task 12E migration and SQL without creating, updating or connecting to a database.</summary>
public sealed partial class MessagingSchemaTests
{
    /// <summary>Limits the upgrade to nullable fields, unchanged author storage, filtered uniqueness and restrictive event retention.</summary>
    [Fact]
    public void RentalEventMigration_UpPreservesAllHistoricalData()
    {
        var operations = new AddRentalRequestSystemMessages().UpOperations;
        Assert.Equal(7, operations.Count);
        var additions = operations.OfType<AddColumnOperation>().ToArray();
        Assert.Equal(2, additions.Length);
        Assert.All(additions, column =>
        {
            Assert.True(column.IsNullable);
            Assert.Null(column.DefaultValue);
            Assert.Null(column.DefaultValueSql);
            Assert.Null(column.ComputedColumnSql);
        });
        var token = Assert.Single(additions, column => column.Table == "RentalRequests");
        Assert.Equal("ClientRequestId", token.Name);
        Assert.Equal("uniqueidentifier", token.ColumnType);
        var rental = Assert.Single(additions, column => column.Table == "Messages");
        Assert.Equal("RentalRequestId", rental.Name);
        Assert.Equal("int", rental.ColumnType);
        var author = Assert.Single(operations.OfType<AlterColumnOperation>());
        Assert.Equal("Messages", author.Table);
        Assert.Equal("SenderId", author.Name);
        Assert.Equal(author.OldColumn.ColumnType, author.ColumnType);
        Assert.Equal("nvarchar(450)", author.ColumnType);
        Assert.False(author.OldColumn.IsNullable);
        Assert.True(author.IsNullable);
        var indexes = operations.OfType<CreateIndexOperation>().ToArray();
        Assert.Equal(2, indexes.Length);
        Assert.All(indexes, index => Assert.True(index.IsUnique));
        var requestIndex = Assert.Single(indexes, index => index.Table == "RentalRequests");
        Assert.Equal(new[] { "RenterId", "ClientRequestId" }, requestIndex.Columns);
        Assert.Equal("[ClientRequestId] IS NOT NULL", requestIndex.Filter);
        var eventIndex = Assert.Single(indexes, index => index.Table == "Messages");
        Assert.Equal(new[] { "RentalRequestId" }, eventIndex.Columns);
        Assert.Equal("[RentalRequestId] IS NOT NULL", eventIndex.Filter);
        var foreignKey = Assert.Single(operations.OfType<AddForeignKeyOperation>());
        Assert.Equal("Messages", foreignKey.Table);
        Assert.Equal("RentalRequests", foreignKey.PrincipalTable);
        Assert.Equal(new[] { "RentalRequestId" }, foreignKey.Columns);
        Assert.Equal(new[] { "RentalRequestId" }, foreignKey.PrincipalColumns);
        Assert.Equal(ReferentialAction.Restrict, foreignKey.OnDelete);
        var constraint = Assert.Single(operations.OfType<AddCheckConstraintOperation>());
        Assert.Equal("CK_Messages_Authorship", constraint.Name);
        Assert.Equal("([RentalRequestId] IS NULL AND [SenderId] IS NOT NULL) OR ([RentalRequestId] IS NOT NULL AND [SenderId] IS NULL AND [ClientMessageId] IS NULL)", constraint.Sql);
        Assert.DoesNotContain(operations, operation => operation is DropTableOperation or DropColumnOperation
            or DeleteDataOperation or UpdateDataOperation or InsertDataOperation or SqlOperation);
    }

    /// <summary>Proves the latest snapshot and target model differ from the preceding migration only by the reviewed operations.</summary>
    [Fact]
    public void RentalEventMigration_SnapshotExactlyMatchesCurrentModel()
    {
        using var context = OfflineContext();
        Assert.False(context.Database.HasPendingModelChanges());
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.Database.ProviderName!;
        var previous = assembly.CreateMigration(assembly.Migrations[MESSAGING_MIGRATION], provider);
        var current = assembly.CreateMigration(assembly.Migrations[RENTAL_EVENT_MIGRATION], provider);
        var initializer = context.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IModelRuntimeInitializer>();
        var oldModel = initializer.Initialize(previous.TargetModel, designTime: true);
        var newModel = initializer.Initialize(current.TargetModel, designTime: true);
        var differences = context.GetService<IMigrationsModelDiffer>().GetDifferences(oldModel.GetRelationalModel(), newModel.GetRelationalModel());
        Assert.Equal(7, differences.Count);
        Assert.All(differences, operation => Assert.True(operation is AddColumnOperation or AlterColumnOperation
            or CreateIndexOperation or AddForeignKeyOperation or AddCheckConstraintOperation));
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Checks forward SQL is guarded and transactional without backfills, destructive data operations or unrelated table changes.</summary>
    [Fact]
    public void RentalEventMigration_IdempotentSqlPreservesOriginalAuthorsAndRows()
    {
        using var context = OfflineContext();
        var sql = context.GetService<IMigrator>().GenerateScript(MESSAGING_MIGRATION, RENTAL_EVENT_MIGRATION,
            MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("BEGIN TRANSACTION", sql);
        Assert.Contains("COMMIT", sql);
        Assert.Contains("IF NOT EXISTS", sql);
        Assert.Contains(RENTAL_EVENT_MIGRATION, sql);
        Assert.Contains("ALTER TABLE [Messages] ALTER COLUMN [SenderId] nvarchar(450) NULL", sql);
        Assert.Contains("ALTER TABLE [Messages] ADD [RentalRequestId] int NULL", sql);
        Assert.Contains("ALTER TABLE [RentalRequests] ADD [ClientRequestId] uniqueidentifier NULL", sql);
        Assert.Contains("CREATE UNIQUE INDEX [IX_Messages_RentalRequestId]", sql);
        Assert.Contains("CREATE UNIQUE INDEX [IX_RentalRequests_RenterId_ClientRequestId]", sql);
        Assert.Contains("ADD CONSTRAINT [FK_Messages_RentalRequests_RentalRequestId]", sql);
        Assert.DoesNotContain("ON DELETE CASCADE", sql);
        Assert.Contains("ADD CONSTRAINT [CK_Messages_Authorship]", sql);
        Assert.DoesNotContain("DROP COLUMN", sql);
        Assert.DoesNotContain("DROP TABLE", sql);
        Assert.DoesNotContain("UPDATE ", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(DELETE|UPDATE|MERGE|TRUNCATE)\b", sql);
        Assert.DoesNotContain("INSERT INTO [Messages]", sql);
        Assert.DoesNotContain("INSERT INTO [RentalRequests]", sql);
        foreach (var table in new[] { "AspNetUsers", "Listings", "Reviews", "AvailabilityWindows", "AvailabilityBlocks", "ListingImages", "Conversations" })
        {
            Assert.DoesNotContain("ALTER TABLE [" + table + "]", sql);
            Assert.DoesNotContain("DROP TABLE [" + table + "]", sql);
        }
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Rejects rollback before removing fields when any system event or persisted retry identity would be lost.</summary>
    [Fact]
    public void RentalEventMigration_DownGuardsBeforeDroppingNewFields()
    {
        var operations = new AddRentalRequestSystemMessages().DownOperations;
        var guard = Assert.IsType<SqlOperation>(operations[0]);
        Assert.False(guard.SuppressTransaction);
        Assert.Contains("[SenderId] IS NULL OR [RentalRequestId] IS NOT NULL", guard.Sql);
        Assert.Contains("[ClientRequestId] IS NOT NULL", guard.Sql);
        Assert.Contains("TABLOCKX, HOLDLOCK", guard.Sql);
        Assert.Contains("THROW 51012", guard.Sql);
        var author = Assert.Single(operations.OfType<AlterColumnOperation>());
        Assert.Equal("SenderId", author.Name);
        Assert.False(author.IsNullable);
        Assert.Null(author.DefaultValue);
        Assert.Equal("nvarchar(450)", author.ColumnType);
        Assert.Equal(new[] { "ClientRequestId", "RentalRequestId" }, operations.OfType<DropColumnOperation>().Select(column => column.Name));
        Assert.DoesNotContain(operations, operation => operation is DropTableOperation or DeleteDataOperation or UpdateDataOperation);
        using var context = OfflineContext();
        var sql = context.GetService<IMigrator>().GenerateScript(RENTAL_EVENT_MIGRATION, MESSAGING_MIGRATION);
        Assert.True(sql.IndexOf("THROW 51012", StringComparison.Ordinal) < sql.IndexOf("DROP COLUMN", StringComparison.Ordinal));
        Assert.DoesNotContain("UPDATE [Messages]", sql);
        Assert.DoesNotContain("DEFAULT N''", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
