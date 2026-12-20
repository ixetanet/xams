using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class RepositoryContractTests : FrameworkTestBase
{
    [Fact]
    public async Task CreateNull_ReturnsFailureWithoutTrackedChanges()
    {
        var response = await Repository.Create<TestItem>(null, preventSave: false);
        Assert.False(response.Succeeded);
        Assert.Contains("null", response.FriendlyMessage);
        Assert.Empty(Db.ChangeTracker.Entries());
        Assert.Empty(await Db.TestItems.ToListAsync());
    }

    [Fact]
    public async Task UpdateNull_DoesNotChangeExistingRows()
    {
        await Seed(new TestItem { Name = "Retained" });
        var response = await Repository.Update<TestItem>(null, preventSave: false);
        Assert.False(response.Succeeded);
        Assert.Equal("Retained", (await Db.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task DuplicatePrimaryKey_DoesNotOverwriteStoredRow()
    {
        var original = new TestItem { Name = "Original" };
        await Seed(original);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Repository.Create(
            new TestItem { TestItemId = original.TestItemId, Name = "Duplicate" }, preventSave: false));
        Assert.IsType<SqliteException>(error.InnerException);
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task UpdatingMissingRow_ReportsConcurrencyFailureWithoutInserting()
    {
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Repository.Update(new TestItem(), preventSave: false));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task FindById_ReturnsPersistedEntity()
    {
        var item = new TestItem { Name = "Requested" };
        await Seed(item, new TestItem { Name = "Other" });
        var result = await Repository.Find("TestItem", item.TestItemId, newDataContext: true);
        Assert.True(result.Succeeded);
        var found = Assert.IsType<TestItem>(result.Data);
        Assert.Equal(item.TestItemId, found.TestItemId);
        Assert.Equal(item.Name, found.Name);
    }

    [Fact]
    public async Task FindMissingId_ReturnsSuccessfulNull()
    {
        await Seed(new TestItem());
        var result = await Repository.Find("TestItem", Guid.NewGuid(), newDataContext: true);
        Assert.True(result.Succeeded);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task DynamicBatchRequest_ReturnsRecordsFromEveryBatch()
    {
        var items = Enumerable.Range(0, 501).Select(i => new TestItem { Name = $"Item {i}" }).ToArray();
        await Seed(items.Cast<object>().ToArray());
        var ids = items.Select(x => (object)x.TestItemId).ToList();
        var results = await DynamicLinq.BatchRequest(Db, typeof(TestItem), ids);
        Assert.Equal(items.Select(x => x.TestItemId).Order(), results.Cast<TestItem>().Select(x => x.TestItemId).Order());
        Assert.Equal(501, ids.Count);
    }

    [Fact]
    public async Task GetCreateSetting_InsertsDefaultOnlyOnce()
    {
        Assert.Equal("default", await Queries.GetCreateSetting(Db, "New setting", "default"));
        Assert.Equal("default", await Queries.GetCreateSetting(Db, "New setting", "different"));
        await using var reader = CreateReader();
        var stored = await reader.Settings.SingleAsync();
        Assert.Equal("New setting", stored.Name);
        Assert.Equal("default", stored.Value);
    }

    [Fact]
    public async Task GetCreateSetting_PreservesExistingNullValue()
    {
        await Seed(new Setting { SettingId = Guid.NewGuid(), Name = "Existing", Value = null });
        Assert.Null(await Queries.GetCreateSetting(Db, "Existing", "fallback"));
        await using var reader = CreateReader();
        Assert.Null((await reader.Settings.SingleAsync()).Value);
    }

    [Fact]
    public async Task ExecuteTransaction_CommitsSuccessAndReturnsPayload()
    {
        var response = await Service.ExecuteTransaction(Guid.NewGuid(), async context =>
        {
            await context.DataRepository.Create(new TestItem { Name = "Committed" }, preventSave: false);
            return ServiceResult.Success((object)"payload");
        });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Equal("payload", response.Data);
        await using var reader = CreateReader();
        Assert.Equal("Committed", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task ExecuteTransaction_RollsBackDeclaredFailure()
    {
        var response = await Service.ExecuteTransaction(Guid.NewGuid(), async context =>
        {
            await context.DataRepository.Create(new TestItem(), preventSave: false);
            return ServiceResult.Error("Rejected");
        });
        Assert.False(response.Succeeded);
        Assert.Equal("Rejected", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task ExecuteTransaction_RollsBackExceptionAndReturnsFailure()
    {
        var response = await Service.ExecuteTransaction(Guid.NewGuid(), async context =>
        {
            await context.DataRepository.Create(new TestItem(), preventSave: false);
            throw new InvalidOperationException("Callback failed");
        });
        Assert.False(response.Succeeded);
        Assert.Equal("Callback failed", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }
}
