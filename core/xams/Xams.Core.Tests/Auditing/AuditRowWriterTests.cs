using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Services.Auditing;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

/// <summary>
/// Audit records are inserted without the change tracker: INSERT statements for small writes, the provider's bulk
/// load for large ones.
/// </summary>
[Collection(FrameworkTestCollection.Name)]
public sealed class AuditRowWriterTests : AuditTestBase
{
    private static readonly DateTime CreatedOn = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static List<TestItem> NewItems(int count, Guid? categoryId = null) => Enumerable.Range(0, count)
        .Select(i => new TestItem
        {
            Name = $"Item {i}", Score = i, Note = i % 2 == 0 ? null : $"Note {i}", Amount = i * 1.25m,
            CreatedOn = CreatedOn, TestCategoryId = categoryId
        })
        .ToList();

    private int AuditedFieldCount => Db.Model.FindEntityType(typeof(TestItem))!.GetProperties()
        .Count(x => x.PropertyInfo != null);

    [Fact]
    public async Task SmallWrite_IsOneInsertCommand()
    {
        ConfigureAudit("TestItem", create: true);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        db.TestItems.AddRange(NewItems(3));
        using (var log = CommandLog.Start())
        {
            await db.SaveChangesAsync();
            // Histories and details together
            Assert.Single(log.Executed, x => x.InsertsAuditRecords);
        }

        var rows = await AuditRows("TestItem");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, x => Assert.Equal(AuditedFieldCount, x.Fields.Count));
    }

    [Fact]
    public async Task WriteOverTheParameterLimit_IsSplitIntoCommandsWithinIt()
    {
        ConfigureAudit("TestItem", create: true);

        // Below the bulk load threshold, but more parameters than SQL Server and SQLite take in one command
        await using var db = CreateStandaloneContext(auditEnabled: true);
        var items = NewItems(20);
        Assert.InRange(items.Count * (AuditedFieldCount + 1), 1, AuditRowWriter.BulkLoadThreshold - 1);
        db.TestItems.AddRange(items);
        using (var log = CommandLog.Start())
        {
            await db.SaveChangesAsync();
            var inserts = log.Executed.Where(x => x.InsertsAuditRecords).ToList();
            var limit = AuditRowWriter.MaxParameters(db.Database.ProviderName);
            Assert.All(inserts, x => Assert.InRange(x.ParameterCount, 1, limit));
            // As few commands as the limit allows; whole rows per command can take one more
            var fewest = (inserts.Sum(x => x.ParameterCount) + limit - 1) / limit;
            Assert.InRange(inserts.Count, fewest, fewest + 1);
            Assert.Equal(Provider != TestProvider.Postgres, inserts.Count > 1);
        }

        var rows = await AuditRows("TestItem");
        Assert.Equal(20, rows.Count);
        Assert.All(rows, x => Assert.Equal(AuditedFieldCount, x.Fields.Count));
    }

    [Fact]
    public async Task LargeWrite_UsesTheBulkLoadAndKeepsEveryValue()
    {
        var category = new TestCategory { Name = "Bulk category" };
        await Seed(category);
        ConfigureAudit("TestItem", create: true);
        var started = DateTime.UtcNow.AddMinutes(-1);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.AddRange(NewItems(200, category.TestCategoryId));
            using var log = CommandLog.Start();
            await db.SaveChangesAsync();
            // SqlBulkCopy, COPY and SQLite's prepared insert run outside EF's commands
            Assert.Empty(log.Executed.Where(x => x.InsertsAuditRecords));
        }

        var rows = await AuditRows("TestItem");
        Assert.Equal(200, rows.Count);
        Assert.All(rows, x => Assert.Equal(AuditedFieldCount, x.Fields.Count));
        var odd = rows.Single(x => x.History.Name == "Item 7");
        Assert.Equal(("Create", "TestItem"), (odd.History.Operation, odd.History.TableName));
        Assert.InRange(odd.History.CreatedDate, started, DateTime.UtcNow.AddMinutes(1));
        Assert.NotEqual(Guid.Empty, odd.History.TransactionId);
        Assert.Equal("Note 7", odd.Fields["Note"].NewValue);
        Assert.Equal(AuditLogic.FormatValue(7 * 1.25m), odd.Fields["Amount"].NewValue);
        Assert.Equal(AuditLogic.FormatValue(CreatedOn), odd.Fields["CreatedOn"].NewValue);
        Assert.Equal(("Bulk category", category.TestCategoryId),
            (odd.Fields["TestCategoryId"].NewValue, odd.Fields["TestCategoryId"].NewValueId));
        Assert.Equal(("Lookup", "TestCategory"),
            (odd.Fields["TestCategoryId"].FieldType, odd.Fields["TestCategoryId"].TableName));
        var even = rows.Single(x => x.History.Name == "Item 8");
        Assert.Null(even.Fields["Note"].NewValue);
        Assert.Null(even.Fields["OptionalScore"].NewValue);

        if (Provider == TestProvider.SqlServer)
        {
            // SqlBulkCopy checked the foreign keys, so SQL Server still trusts them
            await using var reader = CreateReader();
            var untrusted = await reader.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM sys.foreign_keys WHERE is_not_trusted = 1 " +
                    "AND OBJECT_NAME(parent_object_id) IN ('AuditHistory', 'AuditHistoryDetail')")
                .SingleAsync();
            Assert.Equal(0, untrusted);
        }
    }

    [Fact]
    public async Task FailedLargeWrite_RollsBackTheChange()
    {
        ConfigureAudit("TestItem", create: true);
        await BlockAuditInserts();

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.AddRange(NewItems(60));
            // The bulk load fires the trigger, as INSERT statements do
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        await using var reader = CreateReader();
        Assert.Equal(0, await reader.TestItems.CountAsync());
        Assert.Equal(0, await reader.AuditHistories.CountAsync());
    }

    /// <summary>
    /// Makes the database reject the detail rows of the Score field, so an audit write fails after its histories
    /// and some of its details are in.
    /// </summary>
    private async Task RejectScoreDetails()
    {
        await using var setup = CreateReader();
        switch (Provider)
        {
            case TestProvider.SqlServer:
                await setup.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE [AuditHistoryDetail] ADD CONSTRAINT [reject_score] CHECK ([FieldName] <> 'Score')");
                break;
            case TestProvider.Postgres:
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE FUNCTION reject_score() RETURNS trigger AS $$ BEGIN IF NEW.\"FieldName\" = 'Score' THEN " +
                    "RAISE EXCEPTION 'detail rejected'; END IF; RETURN NEW; END; $$ LANGUAGE plpgsql;");
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER reject_score BEFORE INSERT ON \"AuditHistoryDetail\" FOR EACH ROW " +
                    "EXECUTE FUNCTION reject_score();");
                break;
            default:
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER reject_score BEFORE INSERT ON AuditHistoryDetail WHEN NEW.FieldName = 'Score' " +
                    "BEGIN SELECT RAISE(ABORT, 'detail rejected'); END;");
                break;
        }
    }

    private Task AllowScoreDetails(DbContext db) => db.Database.ExecuteSqlRawAsync(Provider switch
    {
        TestProvider.SqlServer => "ALTER TABLE [AuditHistoryDetail] DROP CONSTRAINT [reject_score]",
        TestProvider.Postgres => "DROP TRIGGER reject_score ON \"AuditHistoryDetail\"",
        _ => "DROP TRIGGER reject_score"
    });

    [Theory]
    [InlineData(1, false)]
    [InlineData(60, false)]
    [InlineData(1, true)]
    [InlineData(60, true)]
    public async Task FailedAuditWriteInACallerTransaction_LeavesNothingAndTheTransactionUsable(int count,
        bool synchronous)
    {
        ConfigureAudit("TestItem", create: true);
        await RejectScoreDetails();

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var items = NewItems(count);
            db.TestItems.AddRange(items);
            if (synchronous)
            {
                Assert.Throws<DbUpdateException>(() => db.SaveChanges());
            }
            else
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            }

            // Like a failed SaveChanges: nothing of it remains, its changes are still pending, and the transaction
            // can still be used
            Assert.Equal((0, 0, 0), (await db.TestItems.CountAsync(), await db.AuditHistories.CountAsync(),
                await db.AuditHistoryDetails.CountAsync()));
            Assert.All(items, x => Assert.Equal(EntityState.Added, db.Entry(x).State));

            await AllowScoreDetails(db);
            if (synchronous)
            {
                db.SaveChanges();
            }
            else
            {
                await db.SaveChangesAsync();
            }

            await transaction.CommitAsync();
        }

        await using var reader = CreateReader();
        Assert.Equal((count, count, count * AuditedFieldCount), (await reader.TestItems.CountAsync(),
            await reader.AuditHistories.CountAsync(), await reader.AuditHistoryDetails.CountAsync()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public async Task SynchronousSave_RunsEveryCommandSynchronously(int count)
    {
        ConfigureAudit("TestItem", create: true, update: true, delete: true);
        var published = 0;

        using (var log = CommandLog.Start())
        {
            using var db = CreateStandaloneContext(auditEnabled: true);
            db.OnCreateAudit = _ =>
            {
                published++;
                return Task.CompletedTask;
            };
            var items = NewItems(count);
            db.TestItems.AddRange(items);
            db.SaveChanges();
            foreach (var item in items)
            {
                db.TestItems.Attach(item);
                item.Score += 100;
            }

            db.SaveChanges();
            db.TestItems.RemoveRange(items);
            db.SaveChanges();

            // The asynchronous path would run its commands through the async interceptor methods
            Assert.NotEmpty(log.Executed);
            Assert.All(log.Executed, x => Assert.False(x.IsAsync, x.Text));
        }

        Assert.Equal(3, published);
        var rows = await AuditRows("TestItem");
        Assert.Equal((count, count, count), (rows.Count(x => x.History.Operation == "Create"),
            rows.Count(x => x.History.Operation == "Update"), rows.Count(x => x.History.Operation == "Delete")));
    }

    [Fact]
    public async Task LargeWriteInACallerTransaction_IsRolledBackWithIt()
    {
        ConfigureAudit("TestItem", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.TestItems.AddRange(NewItems(60));
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        await using var reader = CreateReader();
        Assert.Equal(0, await reader.TestItems.CountAsync());
        Assert.Equal(0, await reader.AuditHistories.CountAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public async Task LongValues_AreKeptUpToTheValueLimit(int count)
    {
        ConfigureAudit("TestItem", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            var items = NewItems(count);
            items.ForEach(x => x.Note = new string('n', AuditLogic.ValueMaxLength + 1000));
            db.TestItems.AddRange(items);
            await db.SaveChangesAsync();
        }

        var rows = await AuditRows("TestItem");
        Assert.Equal(count, rows.Count);
        Assert.All(rows, x => Assert.Equal(new string('n', AuditLogic.ValueMaxLength), x.Fields["Note"].NewValue));
    }

    [Fact]
    public async Task LargeWriteInADataServiceTransaction_IsWrittenAtTheCommit()
    {
        ConfigureAudit("TestItem", create: true);

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.AddRange(NewItems(60));
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = await AuditRows("TestItem");
        Assert.Equal(60, rows.Count);
        Assert.Single(rows.Select(x => x.History.TransactionId).Distinct());
    }

    [Fact]
    public async Task Write_LeavesTheContextsPendingChangesAsTheyWere()
    {
        var seeded = new TestItem { Name = "Seeded", Score = 1, Note = "Keep me" };
        await Seed(seeded);
        ConfigureAudit("TestItem", update: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var partial = new TestItem { TestItemId = seeded.TestItemId, Score = 2 };
            db.TestItems.Attach(partial);
            db.Entry(partial).Property(x => x.Score).IsModified = true;

            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);

            var entry = db.Entry(partial);
            Assert.Equal(EntityState.Modified, entry.State);
            Assert.Equal(new[] { nameof(TestItem.Score) },
                entry.Properties.Where(x => x.IsModified).Select(x => x.Metadata.Name));
            await transaction.CommitAsync();
        }

        await using var reader = CreateReader();
        var stored = await reader.TestItems.SingleAsync();
        Assert.Equal(("Seeded", "Keep me", 2), (stored.Name, stored.Note, stored.Score));
        Assert.Equal(new[] { "Score" }, (await SingleAuditRow("TestItem", "Update")).Fields.Keys);
    }
}
