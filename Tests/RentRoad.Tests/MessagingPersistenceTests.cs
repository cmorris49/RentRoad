using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using RentRoad.Data;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Exercises actual constraint failures, transaction rollback, fresh retries and committed-write verification without external services.</summary>
public sealed class MessagingPersistenceTests
{
    /// <summary>Recovers an actual expected unique violation after a deliberately stale existence read, preserving the original row.</summary>
    [Theory]
    [InlineData("Conversation")]
    [InlineData("SameMessage")]
    [InlineData("ChangedMessage")]
    public async Task ExpectedUniqueViolation_RereadsOnlyTheAuthorizedWinningRow(string kind)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid();
        if (kind != "Conversation") await fixture.AddMessageAsync(1, "renter-a", "Original", token);
        var stale = new HideFirstLookup(kind == "Conversation");
        await using var context = fixture.NewContext(stale); var service = fixture.For(context);
        if (kind == "Conversation")
        {
            var result = await service.GetOrCreateForListingAsync(1, MessagingTestDatabase.User());
            Assert.True(result.IsSuccess && result.AlreadyExists); Assert.Equal(1, result.Value!.ConversationId);
            Assert.Equal(3, await fixture.Context.Conversations.CountAsync());
        }
        else
        {
            var result = await service.SendAsync(1, MessagingTestDatabase.User(), new(kind == "ChangedMessage" ? "Different" : "Original", token));
            Assert.Equal(kind == "ChangedMessage" ? MessagingServiceStatus.Conflict : MessagingServiceStatus.Success, result.Status);
            Assert.Equal(kind != "ChangedMessage", result.AlreadyApplied);
            Assert.Equal("Original", (await fixture.Context.Messages.AsNoTracking().SingleAsync()).Content);
        }
        Assert.True(stale.Hidden); Assert.Empty(context.ChangeTracker.Entries());
    }

    /// <summary>Never labels an unrelated constraint failure as a duplicate, even when a matching stored retry token exists.</summary>
    [Fact]
    public async Task UnrelatedConstraint_DoesNotTriggerDuplicateRecoveryOrLogPrivateText()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid();
        await fixture.AddMessageAsync(1, "renter-a", "PRIVATE-BODY", token);
        var logger = new SafeLogger();
        await using var context = fixture.NewContext(new HideFirstLookup(false), new FailSave(false, beforeSave: true));
        var service = new MessagingService(context, fixture.Clock, logger);
        var result = await service.SendAsync(1, MessagingTestDatabase.User(), new("PRIVATE-BODY", token));
        Assert.Equal(MessagingServiceStatus.PersistenceFailed, result.Status); Assert.False(result.AlreadyApplied);
        Assert.Equal("Messages.PersistenceUnconfirmed", Assert.Single(result.Errors).ResourceKey);
        Assert.Single(await fixture.Context.Messages.ToListAsync());
        Assert.NotEmpty(logger.Messages); Assert.All(logger.Messages, message => Assert.DoesNotContain("PRIVATE-BODY", message));
    }

    /// <summary>Verifies a lost commit response by durable pair/token/read state instead of repeating a blind write.</summary>
    [Theory]
    [InlineData("Start")]
    [InlineData("Send")]
    [InlineData("Read")]
    public async Task LostCommitAcknowledgment_ReturnsConfirmedStoredState(string operation)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync();
        var observed = operation == "Read" ? (await fixture.AddMessageAsync(1)).MessageId : 0;
        var fault = new LostCommit(); await using var context = fixture.NewContext(fault); var service = fixture.For(context);
        var token = Guid.NewGuid();
        if (operation == "Start")
        {
            var result = await service.GetOrCreateForListingAsync(2, MessagingTestDatabase.User());
            Assert.True(result.IsSuccess && result.AlreadyExists); Assert.Equal(4, await fixture.Context.Conversations.CountAsync());
        }
        else if (operation == "Send")
        {
            var result = await service.SendAsync(1, MessagingTestDatabase.User(), new("Saved", token));
            Assert.True(result.IsSuccess && result.AlreadyApplied); Assert.Equal(token, result.Value!.ClientMessageId);
            Assert.Single(await fixture.Context.Messages.ToListAsync());
        }
        else
        {
            var result = await service.MarkReadThroughAsync(1, MessagingTestDatabase.User(), observed);
            Assert.True(result.IsSuccess && result.AlreadyApplied); Assert.Equal(0, result.Value!.NewlyReadCount);
            Assert.NotNull((await fixture.Context.Messages.AsNoTracking().SingleAsync()).ReadAtUtc);
        }
        Assert.True(fault.Failed);
    }

    /// <summary>Rolls back failed inserts and gives each provider retry its own clean tracker and stable submission token.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFailure_RollsBackOrRetriesWithFreshContext(bool retry)
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid(); var fault = new FailSave(retry);
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(fixture.Connection,
            sqlite => { if (retry) sqlite.ExecutionStrategy(dependencies => new OneRetry(dependencies)); }).AddInterceptors(fault);
        await using var context = new ListingTestDbContext(builder.Options);
        var result = await fixture.For(context).SendAsync(1, MessagingTestDatabase.User(), new("Retried", token));
        if (retry)
        {
            Assert.True(result.IsSuccess); Assert.Equal(2, fault.Contexts.Distinct().Count());
        }
        else
        {
            Assert.Equal(MessagingServiceStatus.PersistenceFailed, result.Status); Assert.False(await fixture.Context.Messages.AnyAsync());
            Assert.True((await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Retried", token))).IsSuccess);
        }
        var stored = await fixture.Context.Messages.AsNoTracking().SingleAsync(); Assert.Equal(token, stored.ClientMessageId);
        Assert.Empty(context.ChangeTracker.Entries());
    }

    /// <summary>Leaves a committed-but-unverifiable outcome uncertain, allowing a later same-token retry to recover it safely.</summary>
    [Fact]
    public async Task VerificationOutage_ReturnsUnconfirmedThenAllowsLaterRecovery()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var token = Guid.NewGuid(); var commit = new LostCommit();
        await using var context = fixture.NewContext(commit, new ReadFailure(() => commit.Failed));
        var result = await fixture.For(context).SendAsync(1, MessagingTestDatabase.User(), new("Saved once", token));
        Assert.Equal(MessagingServiceStatus.PersistenceFailed, result.Status); Assert.Null(result.Value);
        var retry = await fixture.Service.SendAsync(1, MessagingTestDatabase.User(), new("Saved once", token));
        Assert.True(retry.IsSuccess && retry.AlreadyApplied); Assert.Single(await fixture.Context.Messages.ToListAsync());
    }

    /// <summary>Returns resource-backed dependency failures without exposing SQL error text or private content in logs/results.</summary>
    [Fact]
    public async Task ReadOutage_ReturnsSafeStructuredFailure()
    {
        await using var fixture = await MessagingTestDatabase.OpenAsync(); var logger = new SafeLogger();
        await using var context = fixture.NewContext(new ReadFailure(() => true));
        var result = await new MessagingService(context, fixture.Clock, logger).GetInboxAsync(MessagingTestDatabase.User());
        Assert.Equal(MessagingServiceStatus.PersistenceFailed, result.Status);
        Assert.Equal("Messages.ReadUnavailable", Assert.Single(result.Errors).ResourceKey);
        Assert.NotEmpty(logger.Messages); Assert.All(logger.Messages, message => Assert.DoesNotContain("PRIVATE-BODY", message));
    }

    /// <summary>Hides one existence result to reproduce a real unique-index collision during the following insertion.</summary>
    private sealed class HideFirstLookup(bool conversation) : DbCommandInterceptor
    {
        public bool Hidden { get; private set; }

        /// <summary>Substitutes one empty lookup reader but allows the actual insert and recovery read to execute normally.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Hidden && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
                && (conversation ? command.CommandText.Contains("FROM \"Conversations\"", StringComparison.Ordinal)
                    : command.CommandText.Contains("FROM \"Messages\"", StringComparison.Ordinal) && command.CommandText.Contains("\"ClientMessageId\"", StringComparison.Ordinal)))
            {
                Hidden = true;
                return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Fails once before commit, optionally as a provider-retryable synthetic timeout.</summary>
    private sealed class FailSave(bool transient, bool beforeSave = false) : SaveChangesInterceptor
    {
        private bool failed;
        public List<Guid> Contexts { get; } = new();

        /// <summary>Injects an unrelated unique constraint before saving when that branch is selected.</summary>
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (beforeSave && !failed)
            {
                failed = true;
                throw new DbUpdateException("PRIVATE-BODY", new SqliteException("UNIQUE constraint failed: Messages.MessageId PRIVATE-BODY", 19));
            }
            return ValueTask.FromResult(result);
        }

        /// <summary>Records tracker identities and fails only the first actual save after SQL has executed.</summary>
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Contexts.Add(eventData.Context!.ContextId.InstanceId);
            if (!failed)
            {
                failed = true;
                throw transient ? new TimeoutException("PRIVATE-BODY transient failure") : new SqliteException("PRIVATE-BODY save failure", 19);
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Simulates lost acknowledgment after the transaction really committed, without discarding its persisted data.</summary>
    private sealed class LostCommit : DbTransactionInterceptor
    {
        public bool Failed { get; private set; }

        /// <summary>Throws once after successful commit to force token/pair/read verification.</summary>
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!Failed) { Failed = true; throw new TimeoutException("PRIVATE-BODY lost commit response"); }
            return Task.CompletedTask;
        }
    }

    /// <summary>Prevents verification reads only after the chosen fault condition becomes true.</summary>
    private sealed class ReadFailure(Func<bool> fail) : DbCommandInterceptor
    {
        /// <summary>Fails reads with a diagnostic that must never appear in user results or application log text.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) => fail()
                ? throw new SqliteException("PRIVATE-BODY synthetic unavailable database", 19) : ValueTask.FromResult(result);
    }

    /// <summary>Retries one deliberate test timeout without changing the production execution strategy.</summary>
    private sealed class OneRetry(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
    {
        /// <summary>Retries only the synthetic transient exception used by this test.</summary>
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    /// <summary>Captures sanitized application diagnostics and rejects attached exception objects that could expose message contents.</summary>
    private sealed class SafeLogger : ILogger<MessagingService>
    {
        public List<string> Messages { get; } = new();

        /// <summary>Does not allocate scopes in this isolated logger.</summary>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <summary>Enables diagnostic capture at every level.</summary>
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <summary>Captures formatted safe state without raw exception details.</summary>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Messages.Add(formatter(state, exception));
        }
    }
}
