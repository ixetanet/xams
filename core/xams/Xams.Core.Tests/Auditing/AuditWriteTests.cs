using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Contexts;
using Xams.Core.Dtos.Data;
using Xams.Core.Entities;
using Xams.Core.Pipeline;
using Xams.Core.Services;
using Xams.Core.Services.Auditing;
using Xams.Core.Startup;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AuditWriteTests : AuditTestBase
{
    [Fact]
    public async Task ApiCreate_RecordsFieldValuesUserAndTransaction()
    {
        await GrantTables("TestItem");
        var category = new TestCategory { Name = "Hardware" };
        await Seed(category);
        ConfigureAudit("TestItem", create: true);

        var response = await Service.Create(CallerId, ApiInput("TestItem",
            new { Name = "Widget", Score = 42, Amount = 12.5m, TestCategoryId = category.TestCategoryId }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var item = await reader.TestItems.SingleAsync();
        var row = await SingleAuditRow("TestItem", "Create");
        Assert.Equal(item.TestItemId.ToString(), row.History.EntityId);
        Assert.Equal("Widget", row.History.Name);
        Assert.Equal(CallerId, row.History.UserId);
        Assert.Equal("Caller", row.History.UserName);
        Assert.Equal(Service.GetExecutionId(), row.History.TransactionId);
        Assert.Equal("Widget", row.Fields["Name"].NewValue);
        Assert.Equal("42", row.Fields["Score"].NewValue);
        Assert.Equal("12.5", row.Fields["Amount"].NewValue);
        Assert.Null(row.Fields["Note"].NewValue);
        Assert.All(row.Fields.Values, x => Assert.Null(x.OldValue));

        var lookup = row.Fields["TestCategoryId"];
        Assert.Equal("Lookup", lookup.FieldType);
        Assert.Equal("TestCategory", lookup.TableName);
        Assert.Equal("Hardware", lookup.NewValue);
        Assert.Equal(category.TestCategoryId, lookup.NewValueId);
    }

    [Fact]
    public async Task ApiBatchCreate_RecordsEveryEntity()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestItem", create: true);

        var response = await Service.Create(CallerId, new BatchInput
        {
            entities =
            [
                ApiInput("TestItem", new { Name = "One" }),
                ApiInput("TestItem", new { Name = "Two" }),
                ApiInput("TestItem", new { Name = "Three" })
            ]
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = await AuditRows("TestItem");
        Assert.Equal(new[] { "One", "Three", "Two" }, rows.Select(x => x.History.Name).Order());
        Assert.All(rows, x => Assert.Equal("Create", x.History.Operation));
    }

    [Fact]
    public async Task ApiUpdate_RecordsOnlyChangedFieldsWithOldAndNewValues()
    {
        await GrantTables("TestItem");
        var item = new TestItem { Name = "Before", Score = 10, Note = "Unchanged" };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        var response = await Service.Update(CallerId, ApiInput("TestItem",
            new { item.TestItemId, Name = "After", Score = 11 }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var row = await SingleAuditRow("TestItem", "Update");
        Assert.Equal("After", row.History.Name);
        Assert.Equal(new[] { "Name", "Score" }, row.Fields.Keys.Order());
        Assert.Equal(("Before", "After"), (row.Fields["Name"].OldValue, row.Fields["Name"].NewValue));
        Assert.Equal(("10", "11"), (row.Fields["Score"].OldValue, row.Fields["Score"].NewValue));
    }

    [Fact]
    public async Task ApiUpdateWithoutChanges_WritesNoRecord()
    {
        await GrantTables("TestItem");
        var item = new TestItem { Name = "Same" };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        var response = await Service.Update(CallerId, ApiInput("TestItem", new { item.TestItemId, Name = "Same" }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task ApiDelete_RecordsStoredValues()
    {
        await GrantTables("TestItem");
        var item = new TestItem { Name = "Doomed", Score = 7 };
        await Seed(item);
        ConfigureAudit("TestItem", delete: true);

        var response = await Service.Delete(CallerId, ApiInput("TestItem", new { item.TestItemId }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var row = await SingleAuditRow("TestItem", "Delete");
        Assert.Equal("Doomed", row.History.Name);
        Assert.Equal(item.TestItemId.ToString(), row.History.EntityId);
        Assert.Equal("Doomed", row.Fields["Name"].OldValue);
        Assert.Equal("7", row.Fields["Score"].OldValue);
        Assert.All(row.Fields.Values, x => Assert.Null(x.NewValue));
    }

    [Fact]
    public async Task FieldFlags_ExcludeFieldsFromRecords()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestItem", create: true, excludedFields: ["Note", "Secret"]);

        await Service.Create(CallerId, ApiInput("TestItem", new { Name = "Partial", Note = "hidden" }));

        var row = await SingleAuditRow("TestItem", "Create");
        Assert.Contains("Name", row.Fields.Keys);
        Assert.DoesNotContain("Note", row.Fields.Keys);
        Assert.DoesNotContain("Secret", row.Fields.Keys);
    }

    [Fact]
    public async Task DisabledOperation_WritesNoRecord()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestItem", update: true, delete: true);

        var response = await Service.Create(CallerId, ApiInput("TestItem", new { Name = "Unaudited" }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task TableWithoutAuditConfiguration_SavesWithoutAuditing()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestCategory", create: true);

        var response = await Service.Create(CallerId, ApiInput("TestItem", new { Name = "Unconfigured" }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task CreateThenUpdateInOneTransaction_RecordsOneCreateWithFinalValues()
    {
        ConfigureAudit("TestItem", create: true, update: true);
        var item = new TestItem { Name = "Draft", Score = 1 };

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(item);
            await Db.SaveChangesAsync();
            item.Name = "Final";
            item.Score = 2;
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var row = Assert.Single(await AuditRows("TestItem"));
        Assert.Equal("Create", row.History.Operation);
        Assert.Equal("Final", row.History.Name);
        Assert.Equal("Final", row.Fields["Name"].NewValue);
        Assert.Equal("2", row.Fields["Score"].NewValue);
    }

    [Fact]
    public async Task UpdateOfRowCreatedInSameTransaction_IsNotRecordedAsUpdateWhenCreateIsNotAudited()
    {
        ConfigureAudit("TestItem", update: true);
        var item = new TestItem { Name = "Draft" };

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(item);
            await Db.SaveChangesAsync();
            item.Name = "Final";
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task CreateThenDeleteInOneTransaction_RecordsBothWithoutFailing()
    {
        ConfigureAudit("TestItem", create: true, delete: true);
        var item = new TestItem { Name = "Temporary" };

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(item);
            await Db.SaveChangesAsync();
            Db.TestItems.Remove(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = await AuditRows("TestItem");
        Assert.Equal(new[] { "Create", "Delete" }, rows.Select(x => x.History.Operation).Order());
        Assert.All(rows, x => Assert.Equal(item.TestItemId.ToString(), x.History.EntityId));
        Assert.Equal("Temporary", rows.Single(x => x.History.Operation == "Delete").Fields["Name"].OldValue);
    }

    [Fact]
    public async Task RepeatedUpdatesInOneTransaction_MergeIntoOneRecord()
    {
        var item = new TestItem { Name = "First", Score = 1 };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            item.Name = "Second";
            item.Score = 2;
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            item.Name = "Third";
            item.Score = 1;
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var row = await SingleAuditRow("TestItem", "Update");
        // Score changed and changed back, so only the name has a net change
        Assert.Equal(new[] { "Name" }, row.Fields.Keys);
        Assert.Equal(("First", "Third"), (row.Fields["Name"].OldValue, row.Fields["Name"].NewValue));
        Assert.Equal("Third", row.History.Name);
    }

    [Fact]
    public async Task UpdateThenDeleteInOneTransaction_DeleteRecordsValuesAfterTheUpdate()
    {
        var item = new TestItem { Name = "Original" };
        await Seed(item);
        ConfigureAudit("TestItem", update: true, delete: true);

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            item.Name = "Updated";
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            Db.TestItems.Remove(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var update = await SingleAuditRow("TestItem", "Update");
        Assert.Equal(("Original", "Updated"), (update.Fields["Name"].OldValue, update.Fields["Name"].NewValue));
        var delete = await SingleAuditRow("TestItem", "Delete");
        Assert.Equal("Updated", delete.History.Name);
        Assert.Equal("Updated", delete.Fields["Name"].OldValue);
    }

    [Fact]
    public async Task FailedTransaction_WritesNoAuditAndDoesNotInvokeHook()
    {
        ConfigureAudit("TestItem", create: true);
        var hookCalls = 0;
        Db.OnCreateAudit = _ =>
        {
            hookCalls++;
            return Task.CompletedTask;
        };

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Rolled back" });
            await Db.SaveChangesAsync();
            return ServiceResult.Error("Action failed");
        });

        Assert.False(response.Succeeded);
        Assert.Equal(0, hookCalls);
        Assert.Empty(await AuditRows("TestItem"));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task ExceptionInTransaction_WritesNoAudit()
    {
        ConfigureAudit("TestItem", create: true);

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Rolled back" });
            await Db.SaveChangesAsync();
            throw new InvalidOperationException("Action threw");
        });

        Assert.False(response.Succeeded);
        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task CommittedTransaction_InvokesHookOnceAfterCommit()
    {
        ConfigureAudit("TestItem", create: true);
        var contexts = new List<AuditContext>();
        TestDbContext? hookDb = null;
        var committedRows = -1;
        Db.OnCreateAudit = async context =>
        {
            contexts.Add(context);
            hookDb = context.GetDbContext<TestDbContext>();
            // Another connection only sees the audit record once it is committed
            await using var reader = CreateReader();
            committedRows = await reader.AuditHistories.CountAsync();
        };

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "First" });
            await Db.SaveChangesAsync();
            Db.TestItems.Add(new TestItem { Name = "Second" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var context = Assert.Single(contexts);
        Assert.Equal(2, committedRows);
        Assert.Same(Service, context.DataService);
        Assert.NotNull(hookDb);
        var entities = context.AuditHistoryEntities["TestItem"];
        Assert.Equal(new[] { "First", "Second" }, entities.Select(x => x.AuditHistory.Name).Order());
        Assert.All(entities, x => Assert.Contains("Name", x.AuditHistoryDetails.Keys));
    }

    [Fact]
    public async Task FailingHook_DoesNotFailTheCommittedOperation()
    {
        ConfigureAudit("TestItem", create: true);
        Db.OnCreateAudit = _ => throw new InvalidOperationException("Hook failed");

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Kept" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Single(await AuditRows("TestItem"));
        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task ServiceWritesOutsideATransaction_AreAuditedImmediately()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestItem", create: true, update: true, delete: true);
        var item = new TestItem { Name = "Job item", Score = 1 };

        await Service.Create(CallerId, item);
        Assert.Single(await AuditRows("TestItem"));

        item.Score = 5;
        await Service.Update(CallerId, item);
        await Service.Delete(CallerId, item);

        var rows = await AuditRows("TestItem");
        Assert.Equal("1", rows.Single(x => x.History.Operation == "Create").Fields["Score"].NewValue);
        // The old value is read before the write, not after it was committed
        var update = rows.Single(x => x.History.Operation == "Update");
        Assert.Equal(("1", "5"), (update.Fields["Score"].OldValue, update.Fields["Score"].NewValue));
        Assert.Equal("5", rows.Single(x => x.History.Operation == "Delete").Fields["Score"].OldValue);
        Assert.All(rows, x => Assert.Equal(CallerId, x.History.UserId));
    }

    [Fact]
    public async Task JobWrites_AreAuditedAsSystem()
    {
        await GrantUser(SystemRecords.SystemUserId, "SYSTEM", "TestItem");
        ConfigureAudit("TestItem", create: true);
        var jobContext = new JobServiceContext(new PipelineContext
        {
            UserId = SystemRecords.SystemUserId,
            DataService = Service,
            DataRepository = Repository,
            MetadataRepository = Service.GetMetadataRepository(),
            SecurityRepository = Service.GetSecurityRepository(),
            TransactionBag = Service.GetTransactionBag()
        });

        await jobContext.Create<TestItem>(new TestItem { Name = "From job" });

        var row = await SingleAuditRow("TestItem", "Create");
        Assert.Equal(SystemRecords.SystemUserId, row.History.UserId);
        Assert.Equal("SYSTEM", row.History.UserName);
    }

    [Fact]
    public async Task ServiceLogicActingAsAnotherUser_IsAttributedToThatUserOnly()
    {
        await GrantTables("TestItem");
        var otherUserId = Guid.NewGuid();
        await GrantUser(otherUserId, "Other", "TestItem");
        ConfigureAudit("TestItem", create: true);

        var response = await Service.ExecuteTransaction(CallerId, async context =>
        {
            await Service.Create(otherUserId, new TestItem { Name = "As other" }, parent: context);
            await Service.Create(CallerId, new TestItem { Name = "As caller" }, parent: context);
            Db.TestItems.Add(new TestItem { Name = "Direct" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = (await AuditRows("TestItem")).ToDictionary(x => x.History.Name);
        Assert.Equal(otherUserId, rows["As other"].History.UserId);
        Assert.Equal("Other", rows["As other"].History.UserName);
        Assert.Equal(CallerId, rows["As caller"].History.UserId);
        Assert.Equal(CallerId, rows["Direct"].History.UserId);
    }

    [Fact]
    public async Task TransactionWrites_AreAttributedToTheTransactionUserNotSystem()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestItem", create: true);

        await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Hub change" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        var row = await SingleAuditRow("TestItem", "Create");
        Assert.Equal(CallerId, row.History.UserId);
        Assert.Equal("Caller", row.History.UserName);
    }

    [Fact]
    public async Task UpdatesByDifferentUsersInOneTransaction_AreRecordedSeparately()
    {
        await GrantTables("TestItem");
        var otherUserId = Guid.NewGuid();
        await GrantUser(otherUserId, "Other", "TestItem");
        var item = new TestItem { Name = "Row", Score = 10 };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        var response = await Service.ExecuteTransaction(CallerId, async context =>
        {
            var asOther = new TestItem { TestItemId = item.TestItemId, Name = "Row", Score = 20 };
            await Service.Update(otherUserId, asOther, parent: context);
            asOther.Score = 30;
            Db.TestItems.Update(asOther);
            await Db.SaveChangesAsync();
            asOther.Score = 40;
            Db.TestItems.Update(asOther);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = await AuditRows("TestItem");
        Assert.Equal(2, rows.Count);
        var byOther = rows.Single(x => x.History.UserId == otherUserId).Fields["Score"];
        Assert.Equal(("10", "20"), (byOther.OldValue, byOther.NewValue));
        // The caller's two updates merge with each other, but not with the other user's change
        var byCaller = rows.Single(x => x.History.UserId == CallerId).Fields["Score"];
        Assert.Equal(("20", "40"), (byCaller.OldValue, byCaller.NewValue));
    }

    private IDisposable ActAs(Guid userId)
    {
        var property = typeof(DataService<TestDbContext, User, Team, Role, Setting>)
            .GetProperty("ExecutingUserId", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var previous = property.GetValue(Service);
        property.SetValue(Service, userId);
        return new Restore(() => property.SetValue(Service, previous));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    [Fact]
    public async Task UpdatesAlternatingBetweenUsers_KeepOneRecordPerTurn()
    {
        await GrantTables("TestItem");
        var otherUserId = Guid.NewGuid();
        await GrantUser(otherUserId, "Other", "TestItem");
        var item = new TestItem { Name = "Row", Score = 1 };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        async Task SaveScore(int score)
        {
            item.Score = score;
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
        }

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            await SaveScore(2);
            // SQLite's shared cache blocks the typed update's old-value read on a second connection once the
            // transaction has written the table, so switch the acting user the way ServiceExecute does
            using (ActAs(otherUserId))
            {
                await SaveScore(3);
            }

            await SaveScore(4);
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var turns = (await AuditRows("TestItem"))
            .Select(x => (x.History.UserId, x.Fields["Score"].OldValue, x.Fields["Score"].NewValue))
            .OrderBy(x => x.OldValue)
            .ToList();
        Assert.Equal(new (Guid?, string?, string?)[]
        {
            (CallerId, "1", "2"), (otherUserId, "2", "3"), (CallerId, "3", "4")
        }, turns);
    }

    [Fact]
    public async Task RowCreatedByOneUserAndUpdatedByAnother_KeepsTheCreateAndTheUpdate()
    {
        await GrantTables("TestItem");
        var creatorId = Guid.NewGuid();
        await GrantUser(creatorId, "Creator", "TestItem");
        ConfigureAudit("TestItem", create: true, update: true);
        var item = new TestItem { Name = "Created", Score = 1 };

        var response = await Service.ExecuteTransaction(CallerId, async context =>
        {
            await Service.Create(creatorId, item, parent: context);
            item.Score = 2;
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var create = await SingleAuditRow("TestItem", "Create");
        Assert.Equal(creatorId, create.History.UserId);
        Assert.Equal("1", create.Fields["Score"].NewValue);
        var update = await SingleAuditRow("TestItem", "Update");
        Assert.Equal(CallerId, update.History.UserId);
        Assert.Equal(("1", "2"), (update.Fields["Score"].OldValue, update.Fields["Score"].NewValue));
    }

    [Fact]
    public async Task PartialUpdate_RecordsOnlyThePropertiesWritten()
    {
        var item = new TestItem { Name = "Existing name", Note = "Keep me", Score = 15 };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            var partial = new TestItem { TestItemId = item.TestItemId, Score = 25 };
            db.TestItems.Attach(partial);
            db.Entry(partial).Property(x => x.Score).IsModified = true;
            await db.SaveChangesAsync();
        }

        var row = await SingleAuditRow("TestItem", "Update");
        Assert.Equal(new[] { "Score" }, row.Fields.Keys);
        Assert.Equal(("15", "25"), (row.Fields["Score"].OldValue, row.Fields["Score"].NewValue));
        // The name was not written, so the stored name identifies the record
        Assert.Equal("Existing name", row.History.Name);
    }

    [Fact]
    public async Task PartialUpdateOfRowCreatedInSameTransaction_KeepsTheValuesItDidNotWrite()
    {
        ConfigureAudit("TestItem", create: true, update: true);
        var item = new TestItem { Name = "Created", Note = "Kept", Score = 1 };

        await Repository.BeginTransaction();
        Db.TestItems.Add(item);
        await Db.SaveChangesAsync();
        var partial = new TestItem { TestItemId = item.TestItemId, Score = 5 };
        Db.TestItems.Attach(partial);
        Db.Entry(partial).Property(x => x.Score).IsModified = true;
        await Db.SaveChangesAsync();
        await Repository.CommitTransaction();

        var row = Assert.Single(await AuditRows("TestItem"));
        Assert.Equal("Create", row.History.Operation);
        Assert.Equal("Created", row.History.Name);
        Assert.Equal("5", row.Fields["Score"].NewValue);
        Assert.Equal("Created", row.Fields["Name"].NewValue);
        Assert.Equal("Kept", row.Fields["Note"].NewValue);
    }

    [Fact]
    public async Task ValuesGeneratedByTheDatabase_AreRecordedWithTheChangeThatCausedThem()
    {
        await Seed(new TestComputedRecord { Name = "First" });
        ConfigureAudit("TestComputedRecord", update: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            var tracked = await db.TestComputedRecords.SingleAsync();
            tracked.Name = "Second";
            await db.SaveChangesAsync();
        }

        var row = await SingleAuditRow("TestComputedRecord", "Update");
        Assert.Equal(("First", "Second"), (row.Fields["Name"].OldValue, row.Fields["Name"].NewValue));
        Assert.Equal(("First!", "Second!"), (row.Fields["Label"].OldValue, row.Fields["Label"].NewValue));
    }

    [Fact]
    public async Task ChangeBeyondTheValueLengthLimit_IsStillRecorded()
    {
        var item = new TestItem { Name = "Long", Note = new string('x', 8000) + "before" };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            var tracked = await db.TestItems.SingleAsync();
            tracked.Note = new string('x', 8000) + "after";
            await db.SaveChangesAsync();
        }

        var note = (await SingleAuditRow("TestItem", "Update")).Fields["Note"];
        Assert.Equal(new string('x', 8000), note.OldValue);
        Assert.Equal(new string('x', 8000), note.NewValue);
    }

    [Fact]
    public async Task LongValueChangedAndChangedBack_LeavesNoRecord()
    {
        var original = new string('x', 8000) + "before";
        var item = new TestItem { Name = "Long", Note = original };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            item.Note = new string('x', 8000) + "after";
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            item.Note = original;
            Db.TestItems.Update(item);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task ActingUserWithoutAUserRecord_IsKeptAsTheNameInsteadOfFailingTheWrite()
    {
        ConfigureAudit("TestItem", create: true);
        var unknownUserId = Guid.NewGuid();

        var response = await Service.ExecuteTransaction(unknownUserId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Unknown author" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var history = (await SingleAuditRow("TestItem", "Create")).History;
        Assert.Null(history.UserId);
        Assert.Equal(unknownUserId.ToString(), history.UserName);
    }

    [Fact]
    public async Task NestedReadAsAnotherUser_DoesNotChangeWriteAttribution()
    {
        await GrantTables("TestItem");
        var otherUserId = Guid.NewGuid();
        await GrantUser(otherUserId, "Reader", "TestItem");
        ConfigureAudit("TestItem", create: true);

        await Service.ExecuteTransaction(CallerId, async context =>
        {
            await Service.Read(otherUserId, new ReadInput { tableName = "TestItem", fields = ["Name"] }, context);
            Db.TestItems.Add(new TestItem { Name = "After read" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.Equal(CallerId, (await SingleAuditRow("TestItem", "Create")).History.UserId);
    }

    [Fact]
    public async Task CascadeDelete_AuditsChildrenWithTheirParentLookupName()
    {
        await GrantTables("TestItem", "TestChild");
        var item = new TestItem { Name = "Parent" };
        await Seed(item);
        await Seed(new TestChild { Name = "Kid", TestItemId = item.TestItemId });
        ConfigureAudit("TestItem", delete: true);
        ConfigureAudit("TestChild", delete: true);

        var response = await Service.Delete(CallerId, ApiInput("TestItem", new { item.TestItemId }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Equal("Parent", (await SingleAuditRow("TestItem", "Delete")).History.Name);
        var child = await SingleAuditRow("TestChild", "Delete");
        Assert.Equal("Kid", child.History.Name);
        Assert.Equal("Lookup", child.Fields["TestItemId"].FieldType);
        Assert.Equal("Parent", child.Fields["TestItemId"].OldValue);
        Assert.Equal(item.TestItemId, child.Fields["TestItemId"].OldValueId);
    }

    [Fact]
    public async Task DeletingALookupTarget_AuditsTheClearedReferenceWithItsOldName()
    {
        await GrantTables("TestCategory");
        var category = new TestCategory { Name = "Obsolete" };
        await Seed(category);
        await Seed(new TestItem { Name = "Item", TestCategoryId = category.TestCategoryId });
        ConfigureAudit("TestItem", update: true);

        var response = await Service.Delete(CallerId, ApiInput("TestCategory", new { category.TestCategoryId }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var row = await SingleAuditRow("TestItem", "Update");
        Assert.Equal(new[] { "TestCategoryId" }, row.Fields.Keys);
        var detail = row.Fields["TestCategoryId"];
        Assert.Equal("Obsolete", detail.OldValue);
        Assert.Equal(category.TestCategoryId, detail.OldValueId);
        Assert.Null(detail.NewValue);
        Assert.Null(detail.NewValueId);
    }

    [Fact]
    public async Task ChangedLookup_RecordsOldAndNewNames()
    {
        var before = new TestCategory { Name = "Before" };
        var after = new TestCategory { Name = "After" };
        await Seed(before, after);
        var item = new TestItem { Name = "Item", TestCategoryId = before.TestCategoryId };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        var tracked = await db.TestItems.SingleAsync();
        tracked.TestCategoryId = after.TestCategoryId;
        await db.SaveChangesAsync();

        var detail = (await SingleAuditRow("TestItem", "Update")).Fields["TestCategoryId"];
        Assert.Equal("Before", detail.OldValue);
        Assert.Equal(before.TestCategoryId, detail.OldValueId);
        Assert.Equal("After", detail.NewValue);
        Assert.Equal(after.TestCategoryId, detail.NewValueId);
    }

    [Fact]
    public async Task MissingLookupTarget_IsRecordedWithoutANameInsteadOfFailing()
    {
        ConfigureAudit("TestItem", create: true);
        var missingId = Guid.NewGuid();

        await using var db = CreateStandaloneContext(auditEnabled: true);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync(Provider switch
        {
            TestProvider.SqlServer => "ALTER TABLE [TestItem] NOCHECK CONSTRAINT ALL",
            TestProvider.Postgres =>
                "ALTER TABLE \"TestItem\" DROP CONSTRAINT \"FK_TestItem_TestCategory_TestCategoryId\"",
            _ => "PRAGMA foreign_keys = OFF"
        });
        db.TestItems.Add(new TestItem { Name = "Orphan", TestCategoryId = missingId });
        await db.SaveChangesAsync();

        var detail = (await SingleAuditRow("TestItem", "Create")).Fields["TestCategoryId"];
        Assert.Equal(missingId, detail.NewValueId);
        Assert.Null(detail.NewValue);
    }

    [Fact]
    public async Task LookupNames_AreResolvedWithOneQueryPerLookupTable()
    {
        var categories = Enumerable.Range(1, 3).Select(x => new TestCategory { Name = $"Category {x}" }).ToArray();
        await Seed(categories);
        ConfigureAudit("TestItem", create: true);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        db.TestItems.AddRange(Enumerable.Range(0, 30).Select(x => new TestItem
        {
            Name = $"Item {x}", TestCategoryId = categories[x % 3].TestCategoryId
        }));
        using (var log = CommandLog.Start())
        {
            await db.SaveChangesAsync();
            Assert.Single(log.Commands, x => x.Contains("FROM \"TestCategory\"") || x.Contains("FROM [TestCategory]"));
        }

        var rows = await AuditRows("TestItem");
        Assert.Equal(30, rows.Count);
        Assert.All(rows, x => Assert.StartsWith("Category ", x.Fields["TestCategoryId"].NewValue));
    }

    [Fact]
    public async Task StandaloneContext_IsAuditedWithoutAUser()
    {
        ConfigureAudit("TestItem", create: true, update: true, delete: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Add(new TestItem { Name = "Direct" });
            await db.SaveChangesAsync();
            var tracked = await db.TestItems.SingleAsync();
            tracked.Name = "Renamed";
            await db.SaveChangesAsync();
            db.TestItems.Remove(tracked);
            await db.SaveChangesAsync();
        }

        var rows = await AuditRows("TestItem");
        Assert.Equal(new[] { "Create", "Delete", "Update" }, rows.Select(x => x.History.Operation).Order());
        Assert.All(rows, x => Assert.Null(x.History.UserId));
        Assert.All(rows, x => Assert.Null(x.History.UserName));
        Assert.All(rows, x => Assert.NotEqual(Guid.Empty, x.History.TransactionId));
        // Each save is its own transaction
        Assert.Equal(3, rows.Select(x => x.History.TransactionId).Distinct().Count());
        var update = rows.Single(x => x.History.Operation == "Update");
        Assert.Equal(("Direct", "Renamed"), (update.Fields["Name"].OldValue, update.Fields["Name"].NewValue));
    }

    [Fact]
    public async Task StandaloneContextWithoutAuditConfiguration_Saves()
    {
        await using var db = CreateStandaloneContext(auditEnabled: true);
        db.TestItems.Add(new TestItem { Name = "No audit" });
        await db.SaveChangesAsync();

        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
        Assert.Empty(await reader.AuditHistories.ToListAsync());
    }

    [Fact]
    public async Task SynchronousSave_IsAudited()
    {
        ConfigureAudit("TestItem", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Add(new TestItem { Name = "Sync" });
            db.SaveChanges();
        }

        Assert.Equal("Sync", (await SingleAuditRow("TestItem", "Create")).History.Name);
    }

    [Fact]
    public async Task SaveWithoutAcceptingChanges_IsAudited()
    {
        ConfigureAudit("TestItem", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Add(new TestItem { Name = "Accept later" });
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            Assert.Equal(EntityState.Added, db.ChangeTracker.Entries().Single().State);
            db.ChangeTracker.AcceptAllChanges();
        }

        Assert.Single(await AuditRows("TestItem"));
        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task CommitWritesAuditRecordsWithoutSavingUnrelatedPendingChanges()
    {
        ConfigureAudit("TestItem", create: true);
        ConfigureAudit("TestCategory", create: true);

        await Repository.BeginTransaction();
        Db.TestItems.Add(new TestItem { Name = "Saved" });
        await Db.SaveChangesAsync();
        Db.TestCategories.Add(new TestCategory { Name = "Never saved" });
        await Repository.CommitTransaction();

        Assert.Single(await AuditRows("TestItem"));
        Assert.Empty(await AuditRows("TestCategory"));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestCategories.ToListAsync());
    }

    [Fact]
    public async Task Values_AreFormattedWithTheInvariantCultureAndIso8601()
    {
        ConfigureAudit("TestItem", create: true);
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            await using var db = CreateStandaloneContext(auditEnabled: true);
            db.TestItems.Add(new TestItem
            {
                Name = "Formats",
                Amount = 1234.5m,
                Active = true,
                CreatedOn = new DateTime(2026, 1, 2, 15, 4, 5, DateTimeKind.Utc)
            });
            await db.SaveChangesAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        var row = await SingleAuditRow("TestItem", "Create");
        Assert.Equal("1234.5", row.Fields["Amount"].NewValue);
        Assert.Equal("True", row.Fields["Active"].NewValue);
        Assert.Equal("2026-01-02T15:04:05.0000000Z", row.Fields["CreatedOn"].NewValue);
        Assert.Null(row.Fields["DueOn"].NewValue);
        Assert.Equal("Decimal", row.Fields["Amount"].FieldType);
    }

    [Fact]
    public async Task StoredDates_ReadBackWithoutAKind_FormatLikeTheUtcValuesWritten()
    {
        var item = new TestItem { Name = "Dated", CreatedOn = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        var tracked = await db.TestItems.SingleAsync();
        tracked.CreatedOn = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();

        var detail = (await SingleAuditRow("TestItem", "Update")).Fields["CreatedOn"];
        Assert.Equal("2026-01-01T00:00:00.0000000Z", detail.OldValue);
        Assert.Equal("2026-02-01T00:00:00.0000000Z", detail.NewValue);
    }

    [Fact]
    public async Task LongValues_AreTruncatedToTheColumnLengths()
    {
        ConfigureAudit("TestItem", create: true);
        ConfigureAudit("TestCategory", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Add(new TestItem { Name = "Long note", Note = new string('n', 9000) });
            db.TestCategories.Add(new TestCategory { Name = new string('c', 300) });
            await db.SaveChangesAsync();
        }

        Assert.Equal(8000, (await SingleAuditRow("TestItem", "Create")).Fields["Note"].NewValue!.Length);
        Assert.Equal(250, (await SingleAuditRow("TestCategory", "Create")).History.Name.Length);
    }

    [Fact]
    public void ReadAuditHook_IsNotRegistered_SoTablesWithoutLogicKeepBatchedSaves()
    {
        Assert.DoesNotContain(Cache.Instance.ServiceLogics.SelectMany(x => x.Value), x =>
            x.Type.Namespace == typeof(AuditLogic).Namespace &&
            x.ServiceLogicAttribute.DataOperation.HasFlag(DataOperation.Read));
        Assert.False(Cache.Instance.GetTableMetadata("TestItem").HasPostOpServiceLogic);
    }
}
