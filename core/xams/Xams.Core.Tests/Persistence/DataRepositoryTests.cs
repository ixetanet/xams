using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

public sealed class DataRepositoryTests
{
    [Fact]
    public async Task CreateUpdateDelete_PersistsAcrossRepositoryContexts()
    {
        using var database = new TestDatabase();
        using var service = database.CreateDataService();
        var repository = service.GetDataRepository();
        var setting = new Setting { SettingId = Guid.NewGuid(), Name = "Local test", Value = "before" };

        var created = await repository.Create(setting, preventSave: false);

        Assert.True(created.Succeeded, created.FriendlyMessage);
        var reader = repository.CreateNewDbContext<TestDbContext>();
        var stored = await reader.Settings.SingleAsync(x => x.SettingId == setting.SettingId);
        Assert.Equal("before", stored.Value);

        stored.Value = "after";
        var updated = await repository.Update(stored, preventSave: false);

        Assert.True(updated.Succeeded, updated.FriendlyMessage);
        Assert.Equal("after", (await reader.Settings.SingleAsync()).Value);

        var deleted = await repository.Delete(stored, preventSave: false);

        Assert.True(deleted.Succeeded, deleted.FriendlyMessage);
        Assert.Empty(await reader.Settings.ToListAsync());
    }

    [Fact]
    public async Task Create_WithPreventSave_WaitsForExplicitSave()
    {
        using var database = new TestDatabase();
        using var service = database.CreateDataService();
        var repository = service.GetDataRepository();
        var setting = new Setting { SettingId = Guid.NewGuid(), Name = "Deferred" };

        var response = await repository.Create(setting, preventSave: true);

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var reader = repository.CreateNewDbContext<TestDbContext>();
        Assert.Empty(await reader.Settings.ToListAsync());

        await repository.SaveChangesAsync();

        Assert.Equal(setting.SettingId, (await reader.Settings.SingleAsync()).SettingId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transaction_CommitsOrRollsBackSavedChanges(bool commit)
    {
        using var database = new TestDatabase();
        using var service = database.CreateDataService();
        var repository = service.GetDataRepository();
        await repository.BeginTransaction();

        var response = await repository.Create(new Setting
        {
            SettingId = Guid.NewGuid(), Name = "Transactional"
        }, preventSave: false);

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Single(await repository.GetDbContext<TestDbContext>().Settings.ToListAsync());

        if (commit)
        {
            await repository.CommitTransaction();
        }
        else
        {
            await repository.RollbackTransaction();
        }

        var reader = repository.CreateNewDbContext<TestDbContext>();
        Assert.Equal(commit ? 1 : 0, await reader.Settings.CountAsync());
    }
}
