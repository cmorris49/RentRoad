using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RentRoad.Data.Migrations;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies approval-event schema compatibility without connecting to SQL Server.
/// </summary>
public sealed partial class MessagingSchemaTests
{
    /// <summary>
    /// Preserves existing submission identities and foreign keys while allowing one message for each rental action.
    /// </summary>
    [Fact]
    public void ApprovalMigration_PreservesLegacySubmissionEvents()
    {
        var operations = new AddRentalApprovalMessageEvents().UpOperations;
        Assert.Equal(4, operations.Count);
        var column = Assert.Single(operations.OfType<AddColumnOperation>());
        Assert.Equal("Messages", column.Table);
        Assert.Equal("RentalEventType", column.Name);
        Assert.Equal(0, column.DefaultValue);
        Assert.False(column.IsNullable);
        var replacement = Assert.Single(operations.OfType<CreateIndexOperation>());
        Assert.True(replacement.IsUnique);
        Assert.Equal(new[] { "RentalRequestId", "RentalEventType" }, replacement.Columns);
        Assert.Equal("[RentalRequestId] IS NOT NULL", replacement.Filter);
        Assert.Equal("IX_Messages_RentalRequestId", Assert.Single(operations.OfType<DropIndexOperation>()).Name);
        var check = Assert.Single(operations.OfType<AddCheckConstraintOperation>());
        Assert.Equal("[RentalEventType] IN (0, 1) AND ([RentalRequestId] IS NOT NULL OR [RentalEventType] = 0)", check.Sql);
        Assert.DoesNotContain(operations, operation => operation is DropColumnOperation or DropTableOperation
            or DropForeignKeyOperation or AlterColumnOperation or UpdateDataOperation or DeleteDataOperation or SqlOperation);
        using var context = OfflineContext();
        var sql = context.GetService<IMigrator>().GenerateScript(RENTAL_EVENT_MIGRATION, APPROVAL_EVENT_MIGRATION,
            MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("ADD [RentalEventType] int NOT NULL DEFAULT 0", sql);
        Assert.Contains("CREATE UNIQUE INDEX [IX_Messages_RentalRequestId_RentalEventType]", sql);
        Assert.Contains("IF NOT EXISTS", sql);
        Assert.DoesNotMatch(@"(?im)^\s*(DELETE|UPDATE|MERGE|TRUNCATE)\b", sql);
        Assert.DoesNotContain("DROP TABLE", sql);
        Assert.DoesNotContain("DROP COLUMN", sql);
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>
    /// Refuses downgrade before dropping type information if any approval message exists.
    /// </summary>
    [Fact]
    public void ApprovalMigration_DownPreservesApprovalHistory()
    {
        var operations = new AddRentalApprovalMessageEvents().DownOperations;
        var guard = Assert.IsType<SqlOperation>(operations[0]);
        Assert.Contains("[RentalEventType] <> 0", guard.Sql);
        Assert.Contains("TABLOCKX, HOLDLOCK", guard.Sql);
        Assert.Contains("THROW 51013", guard.Sql);
        using var context = OfflineContext();
        var sql = context.GetService<IMigrator>().GenerateScript(APPROVAL_EVENT_MIGRATION, RENTAL_EVENT_MIGRATION);
        Assert.True(sql.IndexOf("THROW 51013", StringComparison.Ordinal) < sql.IndexOf("DROP COLUMN", StringComparison.Ordinal));
        Assert.DoesNotContain("DELETE FROM [Messages]", sql);
        Assert.DoesNotContain("UPDATE [Messages]", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
