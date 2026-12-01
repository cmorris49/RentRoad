using System.Data;
using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Compiles actual messaging reads and locking queries with SQL Server while suppressing every connection and command execution.</summary>
public sealed class MessagingSqlTranslationTests
{
    /// <summary>Compiles sender-only routing as a narrow committed-read join without selecting private message text or tokens.</summary>
    [Fact]
    public async Task NotificationRoute_CompilesNarrowAuthorizedSqlServerJoin()
    {
        var commands = new OfflineCommands(); await using var context = Context(commands);
        var result = await Service(context).GetMessageNotificationRouteAsync(1, 42, MessagingTestDatabase.User());
        Assert.Equal(MessagingServiceStatus.NotFound, result.Status);
        var sql = commands.Sql[^1];
        Assert.Contains("JOIN", sql); Assert.Contains("[SenderId] =", sql); Assert.Contains("[RenterId]", sql); Assert.Contains("[OwnerId]", sql);
        Assert.DoesNotContain("[Content]", sql); Assert.DoesNotContain("[ClientMessageId]", sql); Assert.DoesNotContain("[Email]", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Compiles the inbox's scoped count/page, correlated latest/image/unread projections and bounded deterministic ordering.</summary>
    [Fact]
    public async Task Inbox_CompilesNarrowBoundedSqlServerProjection()
    {
        var commands = new OfflineCommands(); await using var context = Context(commands);
        var result = await Service(context).GetInboxAsync(MessagingTestDatabase.User(), new(2, 3));
        Assert.True(result.IsSuccess); Assert.Equal(3, commands.Sql.Count);
        var sql = commands.Sql[^1];
        Assert.Contains("OFFSET", sql); Assert.Contains("FETCH NEXT", sql); Assert.Contains("DESC", sql);
        Assert.Contains("TOP(1)", sql); Assert.Contains("[MessageId] DESC", sql); Assert.Contains("[ReadAtUtc] IS NULL", sql);
        Assert.Contains("[OwnerId]", sql); Assert.Contains("[RenterId]", sql); Assert.Contains("[ListingImageId]", sql);
        Assert.DoesNotContain("[Email]", sql); Assert.DoesNotContain("[SecurityStamp]", sql); Assert.DoesNotContain("[BlobName]", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Compiles latest and cursor history using TOP and deterministic message-ID ordering instead of offset pagination.</summary>
    [Theory]
    [InlineData("Latest")]
    [InlineData("Older")]
    [InlineData("Newer")]
    public async Task History_CompilesKeysetSql(string direction)
    {
        var commands = new OfflineCommands(); await using var context = Context(commands);
        var page = direction switch { "Older" => new MessageHistoryParameters(3, 42), "Newer" => new MessageHistoryParameters(3, AfterMessageId: 42), _ => new(3) };
        var result = await Service(context).GetHistoryAsync(1, MessagingTestDatabase.User(), page);
        Assert.True(result.IsSuccess); var sql = commands.Sql[^1];
        Assert.Contains("TOP(", sql); Assert.DoesNotContain("OFFSET", sql);
        Assert.Contains(direction == "Newer" ? "[MessageId] >" : direction == "Older" ? "[MessageId] <" : "[MessageId] DESC", sql);
        Assert.Contains("[ConversationId] =", sql); Assert.DoesNotContain("[Email]", sql);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Compiles the scoped unread aggregate and context lookup without loading Identity/storage graphs.</summary>
    [Fact]
    public async Task CountsAndContext_CompileParticipantScopesWithoutConnecting()
    {
        var commands = new OfflineCommands(); await using var context = Context(commands);
        var count = await Service(context).GetUnreadCountAsync(MessagingTestDatabase.User()); Assert.True(count.IsSuccess);
        var sql = commands.Sql[^1]; Assert.Contains("COUNT(*)", sql); Assert.Contains("[ReadAtUtc] IS NULL", sql);
        Assert.Contains("[SenderId] <>", sql); Assert.Contains("[OwnerId]", sql); Assert.Contains("[RenterId]", sql);
        var conversation = await Service(context).GetConversationAsync(1, MessagingTestDatabase.User());
        Assert.Equal(MessagingServiceStatus.NotFound, conversation.Status);
        Assert.Contains("[DisplayName]", commands.Sql[^1]); Assert.DoesNotContain("[Email]", commands.Sql[^1]);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Confirms both lock statements are parameterized, key-scoped and independent of listing booking locks.</summary>
    [Theory]
    [InlineData("ConversationLockQuery")]
    [InlineData("PairLockQuery")]
    public void Locks_AreParameterizedScopedSqlServerQueries(string method)
    {
        using var context = Context(new());
        var query = (IQueryable<int>)typeof(MessagingService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { context, 42, "renter-a" })!;
        var sql = query.ToQueryString(); Assert.Contains("UPDLOCK, HOLDLOCK, ROWLOCK", sql); Assert.Contains("@p0", sql); Assert.Contains("@p1", sql);
        Assert.DoesNotContain("TABLOCK", sql);
        Assert.Contains(method == "PairLockQuery" ? "[ListingId] = @p0" : "[c].[ConversationId] = @p0", sql);
        if (method == "ConversationLockQuery") { Assert.Contains("[c].[RenterId]", sql); Assert.Contains("[l].[OwnerId]", sql); }
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Creates production messaging over an intentionally unreachable test-only SQL Server configuration.</summary>
    private static MessagingService Service(ApplicationDbContext context) => new(context, TimeProvider.System, NullLogger<MessagingService>.Instance);

    /// <summary>Registers command replacement and connection suppression so provider compilation cannot access any external server.</summary>
    private static ApplicationDbContext Context(OfflineCommands commands) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlServer("Server=messaging-sql.invalid;Database=OfflineOnly;Integrated Security=true;TrustServerCertificate=true")
        .AddInterceptors(new NoConnection(), commands).Options);

    /// <summary>Suppresses opening the deliberately invalid SQL Server connection.</summary>
    private sealed class NoConnection : DbConnectionInterceptor
    {
        /// <summary>Suppresses asynchronous connection opening before any network access.</summary>
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    /// <summary>Supplies synthetic scalar/empty readers only to drive the real service through SQL Server query compilation.</summary>
    private sealed class OfflineCommands : DbCommandInterceptor
    {
        public List<string> Sql { get; } = new();

        /// <summary>Captures SQL and replaces all command execution, supplying only an actor, authorized membership and empty data.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText); var data = new DataTable();
            if (command.CommandText.Contains("FROM [AspNetUsers] AS", StringComparison.Ordinal) && !command.CommandText.Contains("JOIN", StringComparison.Ordinal))
            {
                data.Columns.Add("Id", typeof(string)); data.Rows.Add("renter-a");
            }
            else if (command.CommandText.StartsWith("SELECT CASE", StringComparison.Ordinal)) { data.Columns.Add("Exists", typeof(bool)); data.Rows.Add(true); }
            else if (command.CommandText.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal)) { data.Columns.Add("Count", typeof(int)); data.Rows.Add(0); }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(data.CreateDataReader()));
        }
    }
}
