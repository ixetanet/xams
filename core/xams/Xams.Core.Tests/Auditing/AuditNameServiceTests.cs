using Microsoft.EntityFrameworkCore;
using Xams.Core.Dtos.Data;
using Xams.Core.Entities;
using Xams.Core.Services.Auditing;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AuditNameServiceTests : AuditTestBase
{
    private async Task<TestTitledRecord> CreateAuditedRecord()
    {
        await GrantTables("TestTitledRecord");
        ConfigureAudit("TestTitledRecord", create: true);
        var record = new TestTitledRecord { Title = "Old title", Name = "Internal" };
        await Service.Create(CallerId, record);
        Assert.Equal("Old title", (await SingleAuditRow("TestTitledRecord", "Create")).History.Name);
        return record;
    }

    [Fact]
    public async Task RenamingTheNameField_UpdatesExistingHistory()
    {
        var record = await CreateAuditedRecord();

        record.Title = "New title";
        await Service.Update(CallerId, record);

        Assert.Equal("New title", (await SingleAuditRow("TestTitledRecord", "Create")).History.Name);
    }

    [Fact]
    public async Task ChangingAnotherPropertyCalledName_LeavesHistoryNamesAlone()
    {
        var record = await CreateAuditedRecord();

        record.Name = "Changed internal";
        await Service.Update(CallerId, record);

        Assert.Equal("Old title", (await SingleAuditRow("TestTitledRecord", "Create")).History.Name);
    }

    [Fact]
    public async Task LongNames_AreTruncatedWhenCopiedToHistory()
    {
        var record = await CreateAuditedRecord();

        record.Title = new string('t', 300);
        await Service.Update(CallerId, record);

        Assert.Equal(new string('t', 250), (await SingleAuditRow("TestTitledRecord", "Create")).History.Name);
    }

    private static AuditHistory History(string tableName, string entityId, string name) => new()
    {
        AuditHistoryId = Guid.NewGuid(), Name = name, TableName = tableName, EntityId = entityId,
        Operation = "Create", CreatedDate = DateTime.UtcNow, TransactionId = Guid.NewGuid()
    };

    private async Task<Dictionary<string, string>> HistoryNames(string tableName)
    {
        await using var reader = CreateReader();
        return await reader.AuditHistories.Where(x => x.TableName == tableName)
            .ToDictionaryAsync(x => x.EntityId!, x => x.Name);
    }

    [Fact]
    public async Task RenamesInATransaction_AreAppliedTogetherAtTheCommit()
    {
        await GrantTables("TestTitledRecord");
        var records = Enumerable.Range(0, 250).Select(i => new TestTitledRecord { Title = $"Old {i}" }).ToList();
        await Seed(records.Cast<object>().ToArray());
        await Seed(records.Select(x => (object)History("TestTitledRecord", x.TestTitledRecordId.ToString(), x.Title))
            .ToArray());
        // The same id under another table is someone else's history
        var otherTable = records[0].TestTitledRecordId.ToString();
        await Seed(History("TestItem", otherTable, "Not renamed"));

        using var log = CommandLog.Start();
        var response = await Service.Update(CallerId, new BatchInput
        {
            entities = records.Select((x, i) =>
                (Input)ApiInput("TestTitledRecord", new { x.TestTitledRecordId, Title = $"New {i}" })).ToArray()
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        // One statement per batch of 200 records rather than one per record
        Assert.Equal(2, log.Executed.Count(x => x.UpdatesAuditHistory));
        var names = await HistoryNames("TestTitledRecord");
        Assert.Equal(250, names.Count);
        Assert.All(records.Select((x, i) => (Record: x, Index: i)),
            x => Assert.Equal($"New {x.Index}", names[x.Record.TestTitledRecordId.ToString()]));
        Assert.Equal("Not renamed", (await HistoryNames("TestItem"))[otherTable]);
    }

    [Fact]
    public async Task NameSavedAfterAPipelineRename_IsTheNameHistoryKeeps()
    {
        var record = await CreateAuditedRecord();
        ConfigureAudit("TestTitledRecord", create: true, update: true);
        var published = new List<string>();

        var response = await Service.ExecuteTransaction(CallerId, async context =>
        {
            Db.OnCreateAudit = audit =>
            {
                published.AddRange(audit.AuditHistoryEntities.SelectMany(x => x.Value).Select(x => x.AuditHistory.Name));
                return Task.CompletedTask;
            };
            record.Title = "Intermediate";
            var update = await Service.Update(CallerId, record, null, context);
            Assert.True(update.Succeeded, update.FriendlyMessage);
            // A later save in the same transaction writes the name again, directly
            record.Title = "Final";
            Db.Update(record);
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = await AuditRows("TestTitledRecord");
        Assert.Equal(new[] { "Create", "Update" }, rows.Select(x => x.History.Operation).Order());
        Assert.All(rows, x => Assert.Equal("Final", x.History.Name));
        Assert.Equal("Final", rows.Single(x => x.History.Operation == "Update").Fields["Title"].NewValue);
        Assert.Equal(new[] { "Final" }, published);
    }

    [Fact]
    public async Task RenamingARecordWithoutHistory_ChangesNothing()
    {
        await GrantTables("TestTitledRecord");
        var record = new TestTitledRecord { Title = "Unaudited" };
        await Service.Create(CallerId, record);

        record.Title = "Renamed";
        var response = await Service.Update(CallerId, record);

        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.AuditHistories.ToListAsync());
        Assert.Equal("Renamed", (await reader.TestTitledRecords.SingleAsync()).Title);
    }

    [Fact]
    public async Task RenameInARolledBackTransaction_LeavesHistoryAlone()
    {
        var record = await CreateAuditedRecord();

        var response = await Service.ExecuteTransaction(CallerId, async context =>
        {
            record.Title = "Never committed";
            var update = await Service.Update(CallerId, record, null, context);
            Assert.True(update.Succeeded, update.FriendlyMessage);
            return ServiceResult.Error("Rolled back");
        });

        Assert.False(response.Succeeded);
        Assert.Equal("Old title", (await SingleAuditRow("TestTitledRecord", "Create")).History.Name);
    }

    [Fact]
    public async Task RenamedTwiceInATransaction_HistoryGetsTheLastName()
    {
        var record = await CreateAuditedRecord();
        var id = record.TestTitledRecordId.ToString();

        // Queued directly: a second pipeline update of the same record in one transaction would read its
        // pre-entity on another connection, which SQLite's table locks (and SQL Server's row locks) block
        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            await AuditHistoryNames.RenameAsync(Db, "TestTitledRecord", id, "Second title");
            await AuditHistoryNames.RenameAsync(Db, "TestTitledRecord", id, "Third title");
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Equal("Third title", (await SingleAuditRow("TestTitledRecord", "Create")).History.Name);
    }

    [Fact]
    public async Task RecordByRecordRename_SkipsRecordsWithoutHistory()
    {
        var withHistory = Guid.NewGuid().ToString();
        await Seed(History("TestTitledRecord", withHistory, "Old"));

        using var log = CommandLog.Start();
        await AuditHistoryNames.UpdateEachAsync(Db, "TestTitledRecord",
        [
            new AuditRename("TestTitledRecord", withHistory, "New"),
            new AuditRename("TestTitledRecord", Guid.NewGuid().ToString(), "No history")
        ], CancellationToken.None);

        Assert.Single(log.Executed, x => x.UpdatesAuditHistory);
        Assert.Equal("New", (await HistoryNames("TestTitledRecord"))[withHistory]);
    }
}
