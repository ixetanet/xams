using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xams.Core.Base;
using Xams.Core.Contexts;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AuditTransactionTests : AuditTestBase
{
    private sealed class TransientTestException() : Exception("Transient failure");

    private sealed class RetryOnTransient(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, 3, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;
    }

    /// <summary>
    /// Fails the next audit insert(s) in the current async flow with a transient exception.
    /// </summary>
    private sealed class FailAuditInserts : DbCommandInterceptor
    {
        public static readonly FailAuditInserts Instance = new();
        public static readonly AsyncLocal<StrongBox<int>?> Remaining = new();

        private static void Check(DbCommand command)
        {
            var remaining = Remaining.Value;
            if (remaining is { Value: > 0 } && command.CommandText.Contains("INSERT INTO") &&
                command.CommandText.Contains("AuditHistory"))
            {
                remaining.Value--;
                throw new TransientTestException();
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Check(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Check(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class StrongBox<T>(T value)
    {
        public T Value { get; set; } = value;
    }

    private sealed class RetryingContext(TestDatabase database) : XamsDbContext
    {
        public DbSet<TestItem> TestItems { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            optionsBuilder.UseTestDatabase(database.Provider, database.ConnectionString, d => new RetryOnTransient(d))
                .AddInterceptors(FailAuditInserts.Instance);
        }
    }

    // A host context whose OnConfiguring does not call the base implementation
    private sealed class UnregisteredContext(TestDatabase database) : XamsDbContext
    {
        public DbSet<TestItem> TestItems { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.UseTestDatabase(database.Provider, database.ConnectionString);
        }
    }

    // SQLite cannot enlist in a TransactionScope; ignoring the warning lets the test observe publication timing.
    // The server providers enlist for real.
    private sealed class AmbientContext(TestDatabase database) : XamsDbContext
    {
        public DbSet<TestItem> TestItems { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            optionsBuilder.UseTestDatabase(database.Provider, database.ConnectionString)
                .ConfigureWarnings(x => x.Ignore(RelationalEventId.AmbientTransactionWarning));
        }
    }

    private async Task<(int Items, int AuditRecords)> Committed()
    {
        await using var reader = CreateReader();
        return (await reader.TestItems.CountAsync(), await reader.AuditHistories.CountAsync());
    }

    [Fact]
    public async Task RetryingStrategy_FailedAuditWrite_RollsBackTheChange()
    {
        ConfigureAudit("TestItem", create: true);
        await BlockAuditInserts();

        await using (var db = new RetryingContext(TestDatabase.Current))
        {
            db.TestItems.Add(new TestItem { Name = "Not committed" });
            await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        Assert.Equal((0, 0), await Committed());
    }

    [Fact]
    public async Task RetryingStrategy_TransientAuditFailure_RetriesTheChangeAndItsAuditTogether()
    {
        ConfigureAudit("TestItem", create: true);
        FailAuditInserts.Remaining.Value = new StrongBox<int>(1);

        await using (var db = new RetryingContext(TestDatabase.Current))
        {
            var item = new TestItem { Name = "Retried" };
            db.TestItems.Add(item);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: true);
            Assert.Equal(EntityState.Unchanged, db.Entry(item).State);
        }

        Assert.Equal(0, FailAuditInserts.Remaining.Value!.Value);
        Assert.Equal((1, 1), await Committed());
        Assert.Equal("Retried", (await SingleAuditRow("TestItem", "Create")).History.Name);
    }

    [Fact]
    public async Task RetryingStrategy_SynchronousSave_RetriesTheChangeAndItsAuditTogether()
    {
        ConfigureAudit("TestItem", create: true);
        FailAuditInserts.Remaining.Value = new StrongBox<int>(1);

        using (var db = new RetryingContext(TestDatabase.Current))
        {
            db.TestItems.Add(new TestItem { Name = "Retried" });
            db.SaveChanges();
        }

        Assert.Equal(0, FailAuditInserts.Remaining.Value!.Value);
        Assert.Equal((1, 1), await Committed());
    }

    [Fact]
    public async Task RetryingStrategy_RetriedPartialUpdate_StillWritesOnlyTheModifiedProperties()
    {
        var seeded = new TestItem { Name = "Existing name", Note = "Keep me", Score = 15 };
        await Seed(seeded);
        ConfigureAudit("TestItem", update: true);
        FailAuditInserts.Remaining.Value = new StrongBox<int>(1);

        await using (var db = new RetryingContext(TestDatabase.Current))
        {
            var partial = new TestItem { TestItemId = seeded.TestItemId, Score = 25 };
            db.TestItems.Attach(partial);
            db.Entry(partial).Property(x => x.Score).IsModified = true;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, FailAuditInserts.Remaining.Value!.Value);
        await using var reader = CreateReader();
        var stored = await reader.TestItems.SingleAsync();
        Assert.Equal(("Existing name", "Keep me", 25), (stored.Name, stored.Note, stored.Score));
        Assert.Equal(new[] { "Score" }, (await SingleAuditRow("TestItem", "Update")).Fields.Keys);
    }

    [Fact]
    public async Task RetryingStrategy_WithoutAcceptingChanges_LeavesEntriesPending()
    {
        ConfigureAudit("TestItem", create: true);

        await using (var db = new RetryingContext(TestDatabase.Current))
        {
            var item = new TestItem { Name = "Pending" };
            db.TestItems.Add(item);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            Assert.Equal(EntityState.Added, db.Entry(item).State);
        }

        Assert.Equal((1, 1), await Committed());
    }

    [Fact]
    public async Task CallerOwnedTransaction_PublishesOnlyAfterCommit()
    {
        ConfigureAudit("TestItem", create: true);
        var published = new List<AuditContext>();
        var committedWhenPublished = -1;

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.OnCreateAudit = async context =>
            {
                published.Add(context);
                await using var reader = CreateReader();
                committedWhenPublished = await reader.AuditHistories.CountAsync();
            };
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.TestItems.Add(new TestItem { Name = "First" });
            await db.SaveChangesAsync();
            db.TestItems.Add(new TestItem { Name = "Second" });
            await db.SaveChangesAsync();
            Assert.Empty(published);

            await transaction.CommitAsync();
        }

        Assert.Equal(new[] { "First", "Second" },
            published.SelectMany(x => x.AuditHistoryEntities["TestItem"]).Select(x => x.AuditHistory.Name).Order());
        Assert.Equal(2, committedWhenPublished);
    }

    [Fact]
    public async Task CallerOwnedTransaction_RolledBack_DoesNotPublish()
    {
        ConfigureAudit("TestItem", create: true);
        var calls = 0;

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.OnCreateAudit = _ =>
            {
                calls++;
                return Task.CompletedTask;
            };
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.TestItems.Add(new TestItem { Name = "Rolled back" });
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        Assert.Equal(0, calls);
        Assert.Equal((0, 0), await Committed());
    }

    [Fact]
    public async Task CallerOwnedTransaction_DisposedWithoutCommit_IsNotPublishedByTheNextCommit()
    {
        ConfigureAudit("TestItem", create: true);
        var published = new List<string>();

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.OnCreateAudit = context =>
            {
                published.AddRange(context.AuditHistoryEntities["TestItem"].Select(x => x.AuditHistory.Name));
                return Task.CompletedTask;
            };
            await using (await db.Database.BeginTransactionAsync())
            {
                db.TestItems.Add(new TestItem { Name = "Abandoned" });
                await db.SaveChangesAsync();
            }

            await using var transaction = await db.Database.BeginTransactionAsync();
            db.TestItems.Add(new TestItem { Name = "Committed" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal(new[] { "Committed" }, published);
    }

    [Fact]
    public async Task ContextWithoutBaseOnConfiguring_SkipsPublicationInsteadOfPublishingEarly()
    {
        ConfigureAudit("TestItem", create: true);
        var calls = 0;

        await using (var db = new UnregisteredContext(TestDatabase.Current))
        {
            db.OnCreateAudit = _ =>
            {
                calls++;
                return Task.CompletedTask;
            };
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.TestItems.Add(new TestItem { Name = "Committed" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal(0, calls);
        Assert.Equal((1, 1), await Committed());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmbientTransaction_PublishesOnlyWhenTheScopeCommits(bool complete)
    {
        ConfigureAudit("TestItem", create: true);
        var calls = 0;

        await using var db = new AmbientContext(TestDatabase.Current);
        db.OnCreateAudit = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            db.TestItems.Add(new TestItem { Name = "Ambient" });
            await db.SaveChangesAsync();
            Assert.Equal(0, calls);
            if (complete)
            {
                scope.Complete();
            }
        }

        Assert.Equal(complete ? 1 : 0, calls);
    }

    [Fact]
    public async Task ActorDeletedLaterInTheTransaction_CommitsAndKeepsTheirName()
    {
        var actorId = Guid.NewGuid();
        await Seed(new User { UserId = actorId, Name = "Actor", CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        ConfigureAudit("TestItem", create: true);

        var response = await Service.ExecuteTransaction(actorId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "By actor" });
            await Db.SaveChangesAsync();
            Db.Remove(new User { UserId = actorId });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var history = (await SingleAuditRow("TestItem", "Create")).History;
        Assert.Null(history.UserId);
        Assert.Equal("Actor", history.UserName);
        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
        Assert.False(await reader.Users.AnyAsync(x => x.UserId == actorId));
    }
}
