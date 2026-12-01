using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RentRoad.Data;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Compiles the actual history queries with the SQL Server provider while suppressing every connection and execution.</summary>
public sealed class RentalManagementSqlTranslationTests
{
    /// <summary>Both scoped queries translate with bounded deterministic pagination and narrow correlated image projections.</summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Histories_TranslateWithoutConnecting(bool incoming)
    {
        var commands = new OfflineCommands();
        await using var context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=sql-translation.invalid;Database=OfflineOnly;Integrated Security=true;TrustServerCertificate=true")
            .AddInterceptors(new NoConnection(), commands).Options);
        var service = new RentalManagementReadService(context, TimeProvider.System, NullLogger<RentalManagementReadService>.Instance);
        var result = incoming ? await service.GetIncomingAsync(OwnerMvcTestContext.Principal(), new(2, 3)) : await service.GetMineAsync(OwnerMvcTestContext.Principal("renter"), new(2, 3));
        Assert.True(result.IsSuccess); Assert.Equal(2, commands.Sql.Count); Assert.Empty(result.Value!.Items);
        var page = commands.Sql[1];
        Assert.Contains("OFFSET", page); Assert.Contains("FETCH NEXT", page); Assert.Contains("ORDER BY [r].[CreatedAtUtc] DESC, [r].[RentalRequestId] DESC", page);
        Assert.Contains("TOP(1)", page); Assert.Contains(incoming ? "[OwnerId] = @" : "[RenterId] = @", page);
        Assert.Contains("[Conversations]", page); Assert.Contains("[ConversationId]", page);
        Assert.DoesNotContain("[Messages]", page);
        Assert.DoesNotContain("Email", page); Assert.DoesNotContain("BlobName", page); Assert.DoesNotContain("SecurityStamp", page);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    /// <summary>Prevents all network access during provider SQL compilation.</summary>
    private sealed class NoConnection : DbConnectionInterceptor
    {
        /// <summary>Suppresses opening the deliberately invalid offline connection.</summary>
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    /// <summary>Records generated commands and supplies synthetic empty readers without executing SQL.</summary>
    private sealed class OfflineCommands : DbCommandInterceptor
    {
        public List<string> Sql { get; } = new();
        /// <summary>Supplies count and empty-page readers after translation, replacing actual command execution.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            var data = new DataTable();
            if (Sql.Count == 1) { data.Columns.Add("Count", typeof(int)); data.Rows.Add(0); }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(data.CreateDataReader()));
        }
    }
}
