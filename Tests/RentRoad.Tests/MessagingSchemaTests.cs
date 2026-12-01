using System.Data;
using System.Data.Common;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Data.Migrations;
using RentRoad.Models;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies the production SQL Server model and migration SQL without opening a database connection.</summary>
public sealed partial class MessagingSchemaTests : IDisposable
{
    private readonly ServiceProvider services = CreateServices();
    private const string RECOMMENDATION_MIGRATION = "20261130000520_AddRecommendationActivityRetention";
    private const string OUTBOX_MIGRATION = "20261128205437_AddRentalEmailNotificationOutbox";
    private const string INITIAL_MIGRATION = "20261108065139_InitialRentRoadSqlServer";
    private const string AI_SUMMARY_MIGRATION = "20261124080614_AddListingAiReviewSummaries";
    private const string APPROVAL_EVENT_MIGRATION = "20261121231843_AddRentalApprovalMessageEvents";
    private const string RENTAL_EVENT_MIGRATION = "20261121225931_AddRentalRequestSystemMessages";
    private const string MESSAGING_MIGRATION = "20261112014946_AddMessagingRetryAndHistoryIndexes";
    private const string RETRY_INDEX = "IX_Messages_ConversationId_SenderId_ClientMessageId";
    private const string HISTORY_INDEX = "IX_Messages_ConversationId_MessageId";

    /// <summary>Confirms optional GUID storage with no automatic identifier generation or database default.</summary>
    [Fact]
    public void SqlServerModel_MapsNullableSubmissionIdentifierWithoutGeneration()
    {
        using var context = OfflineContext();
        var message = context.Model.FindEntityType(typeof(Message))!;
        var property = message.FindProperty(nameof(Message.ClientMessageId))!;

        Assert.Equal(typeof(Guid?), property.ClrType);
        Assert.True(property.IsNullable);
        Assert.Equal("uniqueidentifier", property.GetColumnType());
        Assert.Equal(ValueGenerated.Never, property.ValueGenerated);
        Assert.Null(property.GetDefaultValue());
        Assert.Null(property.GetDefaultValueSql());
        Assert.Equal(nameof(Message.MessageId), Assert.Single(message.FindPrimaryKey()!.Properties).Name);
        Assert.Equal(2000, message.FindProperty(nameof(Message.Content))!.GetMaxLength());
        Assert.False(message.FindProperty(nameof(Message.Content))!.IsNullable);
        Assert.False(message.FindProperty(nameof(Message.SentAtUtc))!.IsNullable);
        Assert.True(message.FindProperty(nameof(Message.ReadAtUtc))!.IsNullable);
        Assert.Null(new Message().ClientMessageId);
    }

    /// <summary>Confirms scoped filtered uniqueness and a separate deterministic message-ID history index.</summary>
    [Fact]
    public void SqlServerModel_PreservesExistingIndexesAndAddsUniqueRentalEventIndex()
    {
        using var context = OfflineContext();
        var message = context.Model.FindEntityType(typeof(Message))!;
        var indexes = message.GetIndexes().ToDictionary(index => index.GetDatabaseName()!);

        Assert.Equal(5, indexes.Count);
        Assert.True(indexes["IX_Messages_RentalRequestId_RentalEventType"].IsUnique);
        Assert.Equal("[RentalRequestId] IS NOT NULL", indexes["IX_Messages_RentalRequestId_RentalEventType"].GetFilter());
        var retry = indexes[RETRY_INDEX];
        Assert.True(retry.IsUnique);
        Assert.Equal(new[] { "ConversationId", "SenderId", "ClientMessageId" }, retry.Properties.Select(property => property.Name));
        Assert.Equal("[ClientMessageId] IS NOT NULL", retry.GetFilter());
        var history = indexes[HISTORY_INDEX];
        Assert.False(history.IsUnique);
        Assert.Null(history.GetFilter());
        Assert.Equal(new[] { "ConversationId", "MessageId" }, history.Properties.Select(property => property.Name));
        Assert.False(indexes["IX_Messages_ConversationId_SentAtUtc"].IsUnique);
        Assert.False(indexes["IX_Messages_SenderId"].IsUnique);
    }

    /// <summary>Confirms the existing two-person conversation uniqueness and all messaging retention relationships.</summary>
    [Fact]
    public void SqlServerModel_PreservesConversationUniquenessAndRestrictiveForeignKeys()
    {
        using var context = OfflineContext();
        var conversation = context.Model.FindEntityType(typeof(Conversation))!;
        var unique = Assert.Single(conversation.GetIndexes(), index => index.IsUnique);
        Assert.Equal(new[] { "ListingId", "RenterId" }, unique.Properties.Select(property => property.Name));
        Assert.Equal(2, conversation.GetForeignKeys().Count());
        Assert.All(conversation.GetForeignKeys(), key => Assert.Equal(DeleteBehavior.Restrict, key.DeleteBehavior));
        var message = context.Model.FindEntityType(typeof(Message))!;
        Assert.Equal(3, message.GetForeignKeys().Count());
        Assert.All(message.GetForeignKeys(), key => Assert.Equal(DeleteBehavior.Restrict, key.DeleteBehavior));
        Assert.Equal(new[] { "ConversationId", "RentalRequestId", "SenderId" }, message.GetForeignKeys()
            .SelectMany(key => key.Properties).Select(property => property.Name).Order());
        Assert.DoesNotContain(conversation.GetProperties(), property => property.Name is "OwnerId" or "RentalRequestId");
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.True(message.FindProperty(nameof(Message.SenderId))!.IsNullable);
        Assert.True(message.FindProperty(nameof(Message.RentalRequestId))!.IsNullable);
        Assert.Equal(new[] { INITIAL_MIGRATION, MESSAGING_MIGRATION, RENTAL_EVENT_MIGRATION, APPROVAL_EVENT_MIGRATION, AI_SUMMARY_MIGRATION, OUTBOX_MIGRATION, RECOMMENDATION_MIGRATION }, context.Database.GetMigrations());
    }

    /// <summary>Confirms existing validation accepts a legacy null identifier without weakening message content requirements.</summary>
    [Fact]
    public void MessageValidation_PreservesLegacyNullAndExistingContentRules()
    {
        var message = new Message { SenderId = "renter", Content = "Existing message" };
        Assert.True(Validator.TryValidateObject(message, new ValidationContext(message), new List<ValidationResult>(), true));
        message.Content = new string('x', 2001);
        Assert.False(Validator.TryValidateObject(message, new ValidationContext(message), new List<ValidationResult>(), true));
        message.Content = string.Empty;
        Assert.False(Validator.TryValidateObject(message, new ValidationContext(message), new List<ValidationResult>(), true));
    }

    /// <summary>Limits forward migration operations to one nullable column and two indexes on the existing Messages table.</summary>
    [Fact]
    public void Migration_UpIsAdditiveAndDoesNotBackfillOrChangeRelationships()
    {
        var operations = new AddMessagingRetryAndHistoryIndexes().UpOperations;
        Assert.Equal(3, operations.Count);
        var column = Assert.IsType<AddColumnOperation>(operations[0]);
        Assert.Equal("Messages", column.Table);
        Assert.Equal("ClientMessageId", column.Name);
        Assert.Equal(typeof(Guid), column.ClrType);
        Assert.Equal("uniqueidentifier", column.ColumnType);
        Assert.True(column.IsNullable);
        Assert.Null(column.DefaultValue);
        Assert.Null(column.DefaultValueSql);
        var indexes = operations.Skip(1).Select(operation => Assert.IsType<CreateIndexOperation>(operation)).ToList();
        Assert.All(indexes, index => Assert.Equal("Messages", index.Table));
        Assert.Equal(new[] { HISTORY_INDEX, RETRY_INDEX }, indexes.Select(index => index.Name));
        Assert.Equal("[ClientMessageId] IS NOT NULL", indexes.Single(index => index.IsUnique).Filter);
        Assert.DoesNotContain(operations, operation => operation.IsDestructiveChange);
    }

    /// <summary>Limits rollback to removing this migration's two indexes and optional identifier column.</summary>
    [Fact]
    public void Migration_DownRemovesOnlyItsOwnChanges()
    {
        var operations = new AddMessagingRetryAndHistoryIndexes().DownOperations;
        Assert.Equal(3, operations.Count);
        var indexes = operations.Take(2).Select(operation => Assert.IsType<DropIndexOperation>(operation)).ToList();
        Assert.All(indexes, index => Assert.Equal("Messages", index.Table));
        Assert.Equal(new[] { HISTORY_INDEX, RETRY_INDEX }, indexes.Select(index => index.Name));
        var column = Assert.IsType<DropColumnOperation>(operations[2]);
        Assert.Equal("Messages", column.Table);
        Assert.Equal("ClientMessageId", column.Name);
    }

    /// <summary>Inspects actual provider-generated SQL, including the filtered unique index, without executing it.</summary>
    [Fact]
    public void Migration_SqlServerForwardScriptContainsOnlyExpectedSchemaStatements()
    {
        using var context = OfflineContext();
        var script = context.GetService<IMigrator>().GenerateScript(INITIAL_MIGRATION, MESSAGING_MIGRATION);

        Assert.Contains("ALTER TABLE [Messages] ADD [ClientMessageId] uniqueidentifier NULL;", script);
        Assert.Contains($"CREATE INDEX [{HISTORY_INDEX}] ON [Messages] ([ConversationId], [MessageId]);", script);
        Assert.Contains($"CREATE UNIQUE INDEX [{RETRY_INDEX}] ON [Messages] ([ConversationId], [SenderId], [ClientMessageId]) WHERE [ClientMessageId] IS NOT NULL;", script);
        Assert.DoesNotContain("DROP ", script);
        Assert.DoesNotContain("CREATE TABLE", script);
        Assert.DoesNotContain("FOREIGN KEY", script);
        Assert.DoesNotContain("NEWID", script);
        Assert.DoesNotContain("DEFAULT", script);
        Assert.DoesNotContain("UPDATE ", script);
        Assert.DoesNotContain("DELETE FROM", script);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Inspects the provider's rollback and idempotent scripts without applying either to any database.</summary>
    [Fact]
    public void Migration_SqlServerRollbackAndIdempotentScriptsAreScoped()
    {
        using var context = OfflineContext();
        var migrator = context.GetService<IMigrator>();
        var rollback = migrator.GenerateScript(MESSAGING_MIGRATION, INITIAL_MIGRATION);
        Assert.Contains($"DROP INDEX [{HISTORY_INDEX}] ON [Messages];", rollback);
        Assert.Contains($"DROP INDEX [{RETRY_INDEX}] ON [Messages];", rollback);
        Assert.Contains("ALTER TABLE [Messages] DROP COLUMN [ClientMessageId];", rollback);
        Assert.DoesNotContain("DROP TABLE", rollback);
        Assert.DoesNotContain("[Conversations]", rollback);
        Assert.DoesNotContain("[AspNetUsers]", rollback);
        var idempotent = migrator.GenerateScript(INITIAL_MIGRATION, MESSAGING_MIGRATION, MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("IF NOT EXISTS", idempotent);
        Assert.Contains(MESSAGING_MIGRATION, idempotent);
        Assert.Contains("WHERE [ClientMessageId] IS NOT NULL", idempotent);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Disposes the test's private dependency injection container.</summary>
    public void Dispose() => services.Dispose();

    /// <summary>Resolves the SQL Server context with the same Identity store conventions as production.</summary>
    private ApplicationDbContext OfflineContext() => services.GetRequiredService<ApplicationDbContext>();

    /// <summary>Registers production Identity conventions and rejects any SQL Server connection attempt.</summary>
    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options
            .UseSqlServer("Server=migration-schema.invalid;Database=OfflineOnly;Integrated Security=true;TrustServerCertificate=true")
            .AddInterceptors(new RejectConnection()));
        services.AddDefaultIdentity<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        return services.BuildServiceProvider();
    }

    /// <summary>Fails immediately if a supposedly offline metadata or SQL generation check attempts database access.</summary>
    private sealed class RejectConnection : DbConnectionInterceptor
    {
        /// <summary>Rejects synchronous connection opening before any network work.</summary>
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            throw new InvalidOperationException("Messaging schema tests must not open SQL Server connections.");

        /// <summary>Rejects asynchronous connection opening before any network work.</summary>
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Messaging schema tests must not open SQL Server connections.");
    }
}
