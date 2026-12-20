using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xams.Core.Base;
using Xams.Core.Entities;
using Xams.Core.Services.Auditing;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

/// <summary>
/// Behavior that only the server providers have: real TransactionScope enlistment, and SQL Server's compatibility
/// levels, lock escalation and retrying execution strategy. On other providers these tests pass without running,
/// so they only check something with XAMS_TEST_PROVIDER set to sqlserver or postgres.
/// </summary>
[Collection(FrameworkTestCollection.Name)]
public sealed class AuditServerProviderTests : AuditTestBase
{
    /// <summary>
    /// Fails the next audit insert(s) in the current async flow with a TimeoutException, which SQL Server's retrying
    /// strategy treats as transient.
    /// </summary>
    private sealed class TimeoutOnAuditInsert : DbCommandInterceptor
    {
        public static readonly TimeoutOnAuditInsert Instance = new();
        public static readonly AsyncLocal<StrongBox<int>?> Remaining = new();

        private static void Check(DbCommand command)
        {
            var remaining = Remaining.Value;
            if (remaining is { Value: > 0 } && command.CommandText.Contains("INSERT INTO") &&
                command.CommandText.Contains("AuditHistory"))
            {
                remaining.Value--;
                throw new TimeoutException("Transient failure");
            }
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SqlServerContext(TestDatabase database,
        Action<Microsoft.EntityFrameworkCore.Infrastructure.SqlServerDbContextOptionsBuilder> configure) : XamsDbContext
    {
        public DbSet<TestItem> TestItems { get; set; } = null!;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            optionsBuilder.UseSqlServer(database.ConnectionString, configure)
                .AddInterceptors(TimeoutOnAuditInsert.Instance);
        }
    }

    // A host mapping AuditHistory.Name to jsonb, with a converter storing the name as a JSON string
    private sealed class JsonbNameContext(TestDatabase database) : XamsDbContext
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AuditHistory>().Property(x => x.Name).HasColumnType("jsonb")
                .HasConversion(v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<string>(v, (JsonSerializerOptions?)null)!);
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            optionsBuilder.UseTestDatabase(database.Provider, database.ConnectionString);
        }
    }

    private static List<AuditHistory> Histories(int count) => Enumerable.Range(0, count)
        .Select(i => new AuditHistory
        {
            AuditHistoryId = Guid.NewGuid(), Name = $"History {i}", TableName = "TestItem", EntityId = i.ToString(),
            Operation = "Create", CreatedDate = DateTime.UtcNow, TransactionId = Guid.NewGuid()
        })
        .ToList();

    private static List<TestItem> NewItems(int count) => Enumerable.Range(0, count)
        .Select(i => new TestItem { Name = $"Item {i}", Score = i })
        .ToList();

    private async Task<(int Items, int AuditRecords)> Committed()
    {
        await using var reader = CreateReader();
        return (await reader.TestItems.CountAsync(), await reader.AuditHistories.CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LargeWriteInATransactionScope_CommitsOrRollsBackWithIt(bool complete)
    {
        if (Provider == TestProvider.Sqlite)
        {
            return; // SQLite cannot enlist in a TransactionScope
        }

        ConfigureAudit("TestItem", create: true);
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var db = CreateStandaloneContext(auditEnabled: true);
            // Enough rows for the bulk load, which has to join the enlisted connection's transaction
            db.TestItems.AddRange(NewItems(60));
            await db.SaveChangesAsync();
            if (complete)
            {
                scope.Complete();
            }
        }

        Assert.Equal(complete ? (60, 60) : (0, 0), await Committed());
    }

    private async Task SetCompatibilityLevel(int level)
    {
        await using var setup = CreateReader();
        await setup.Database.ExecuteSqlRawAsync(
            "DECLARE @sql nvarchar(300) = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + " +
            $"N' SET COMPATIBILITY_LEVEL = {level}'; EXEC (@sql);");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(AuditRowWriter.BulkLoadThreshold)]
    public async Task Postgres_CustomStoreType_IsWrittenOnBothWritePaths(int count)
    {
        if (Provider != TestProvider.Postgres)
        {
            return;
        }

        await using (var setup = CreateReader())
        {
            await setup.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"AuditHistory\" ALTER COLUMN \"Name\" TYPE jsonb USING to_jsonb(\"Name\")");
        }

        var histories = Histories(count);
        await using (var db = new JsonbNameContext(TestDatabase.Current))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            // COPY above the threshold must encode the value as jsonb, as the INSERT statements' parameters do
            await AuditRowWriter.WriteAsync(db, histories, [], async: true, CancellationToken.None);
            await transaction.CommitAsync();
        }

        await using var reader = new JsonbNameContext(TestDatabase.Current);
        Assert.Equal(histories.Select(x => x.Name).Order(),
            (await reader.Set<AuditHistory>().Select(x => x.Name).ToListAsync()).Order());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(60, false)]
    [InlineData(1, true)]
    [InlineData(60, true)]
    public async Task AuditWrites_UseTheContextsCommandTimeout(int count, bool longerThanTheConnections)
    {
        if (Provider == TestProvider.Sqlite)
        {
            return; // SQLite has no way to make the write slow
        }

        ConfigureAudit("TestItem", create: true);
        await using (var setup = CreateReader())
        {
            if (Provider == TestProvider.SqlServer)
            {
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER slow_audit ON [AuditHistory] AFTER INSERT AS WAITFOR DELAY '00:00:02';");
            }
            else
            {
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE FUNCTION slow_audit() RETURNS trigger AS $$ BEGIN PERFORM pg_sleep(2); RETURN NULL; END; " +
                    "$$ LANGUAGE plpgsql;");
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER slow_audit AFTER INSERT ON \"AuditHistory\" FOR EACH STATEMENT " +
                    "EXECUTE FUNCTION slow_audit();");
            }
        }

        // The write takes about two seconds. Either the context allows less than that, or the connection does and
        // the context allows more.
        var connectionString = TestDatabase.Current.ConnectionString;
        if (longerThanTheConnections)
        {
            connectionString = Provider == TestProvider.SqlServer
                ? new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString) { CommandTimeout = 1 }
                    .ToString()
                : new Npgsql.NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = 1 }.ToString();
        }

        await using (var db = new TestDbContext(connectionString, Provider, auditEnabled: true))
        {
            db.Database.SetCommandTimeout(longerThanTheConnections ? 30 : 1);
            db.TestItems.AddRange(NewItems(count));
            if (longerThanTheConnections)
            {
                await db.SaveChangesAsync();
            }
            else
            {
                await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
            }
        }

        Assert.Equal(longerThanTheConnections ? (count, count) : (0, 0), await Committed());
    }

    [Fact]
    public async Task SqlServer_BelowCompatibilityLevel130_AuditsWhenTheHostSetsTheLevel()
    {
        if (Provider != TestProvider.SqlServer)
        {
            return;
        }

        var category = new TestCategory { Name = "Category" };
        var item = new TestItem { Name = "Before", TestCategoryId = category.TestCategoryId };
        await Seed(category);
        await Seed(item);
        ConfigureAudit("TestItem", update: true);
        await SetCompatibilityLevel(120);

        // Without the setting EF reads the ids with OPENJSON, which level 120 does not have
        await using (var unconfigured = new SqlServerContext(TestDatabase.Current, _ => { }))
        {
            var tracked = await unconfigured.TestItems.SingleAsync();
            tracked.Name = "Not saved";
            await Assert.ThrowsAnyAsync<Exception>(() => unconfigured.SaveChangesAsync());
        }

        // With it EF lists the ids in the SQL, and the change is audited
        await using (var db = new SqlServerContext(TestDatabase.Current, x => x.UseCompatibilityLevel(120)))
        {
            var tracked = await db.TestItems.SingleAsync();
            tracked.Name = "After";
            tracked.Score = 99;
            await db.SaveChangesAsync();
        }

        // The test's own queries need OPENJSON
        await SetCompatibilityLevel(160);
        var update = await SingleAuditRow("TestItem", "Update");
        Assert.Equal(("Before", "After"), (update.Fields["Name"].OldValue, update.Fields["Name"].NewValue));
    }

    [Fact]
    public async Task SqlServer_RenameBatch_LocksRowsNotTheTable()
    {
        if (Provider != TestProvider.SqlServer)
        {
            return;
        }

        var ids = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid().ToString()).ToList();
        await Seed(ids.SelectMany(id => Enumerable.Range(0, 3).Select(_ => (object)new AuditHistory
        {
            AuditHistoryId = Guid.NewGuid(), Name = "Old", TableName = "TestTitledRecord", EntityId = id,
            Operation = "Update", CreatedDate = DateTime.UtcNow, TransactionId = Guid.NewGuid()
        })).ToArray());

        await using var db = CreateStandaloneContext(auditEnabled: false);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AuditHistoryNames.ApplyAsync(db,
            ids.Select(id => new AuditRename("TestTitledRecord", id, "New")).ToList());

        async Task<int> Locks(string resourceType) => await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks WHERE request_session_id = @@SPID " +
                $"AND request_mode = 'X' AND resource_type = '{resourceType}'")
            .SingleAsync();

        // 600 rows renamed in one statement stay below SQL Server's escalation threshold of about 5,000 locks
        Assert.True(await Locks("KEY") >= 600);
        Assert.Equal(0, await Locks("OBJECT"));
        await transaction.CommitAsync();
        await using var reader = CreateReader();
        Assert.All(await reader.AuditHistories.ToListAsync(), x => Assert.Equal("New", x.Name));
    }

    [Fact]
    public async Task SqlServer_BulkLoad_LocksRowsNotTheTable()
    {
        if (Provider != TestProvider.SqlServer)
        {
            return;
        }

        ConfigureAudit("TestItem", create: true);
        await using var db = CreateStandaloneContext(auditEnabled: true);
        await using var transaction = await db.Database.BeginTransactionAsync();
        // 6,400 detail rows: more than the 5,000 row locks at which SQL Server escalates a statement to a table
        // lock, but a bulk load of new rows locks pages
        db.TestItems.AddRange(NewItems(400));
        await db.SaveChangesAsync();

        var tableLocks = await db.Database.SqlQueryRaw<string>(
                "SELECT OBJECT_NAME(resource_associated_entity_id) AS [Value] FROM sys.dm_tran_locks " +
                "WHERE request_session_id = @@SPID AND resource_type = 'OBJECT' AND request_mode = 'X'")
            .ToListAsync();
        Assert.Empty(tableLocks);
        await transaction.CommitAsync();
        Assert.Equal((400, 400), await Committed());
    }

    [Fact]
    public async Task SqlServer_EnableRetryOnFailure_RetriesATransientAuditFailure()
    {
        if (Provider != TestProvider.SqlServer)
        {
            return;
        }

        ConfigureAudit("TestItem", create: true);
        TimeoutOnAuditInsert.Remaining.Value = new StrongBox<int>(1);
        await using (var db = new SqlServerContext(TestDatabase.Current,
                         x => x.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10), null)))
        {
            db.TestItems.Add(new TestItem { Name = "Retried" });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, TimeoutOnAuditInsert.Remaining.Value!.Value);
        Assert.Equal((1, 1), await Committed());
    }
}
