using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Entities;
using Xams.Core.Services.Auditing;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AuditConfigurationTests : AuditTestBase
{
    private async Task<string?> RefreshMarker()
    {
        await using var reader = CreateReader();
        return (await reader.Systems.SingleAsync(x => x.Name == AuditStartupService.AuditRefreshSystemRecord)).Value;
    }

    private static AuditField Field(Audit audit, string name, bool create = false, bool update = false,
        bool delete = false) => new()
    {
        AuditFieldId = Guid.NewGuid(), AuditId = audit.AuditId, Name = name,
        IsCreate = create, IsUpdate = update, IsDelete = delete
    };

    [Fact]
    public async Task Load_MergesDuplicateAuditAndFieldRecordsKeepingEnabledFlags()
    {
        var first = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem", IsUpdate = true };
        var second = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem", IsDelete = true };
        await Seed(first, second);
        await Seed(Field(first, "Name"), Field(first, "Name", update: true), Field(second, "Score", delete: true));

        var response = await AuditStartupService.CacheAuditRecords(Db);

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var auditInfo = Cache.Instance.GetAuditInfo("TestItem")!;
        Assert.False(auditInfo.IsCreateAuditEnabled);
        Assert.True(auditInfo.IsUpdateAuditEnabled);
        Assert.True(auditInfo.IsDeleteAuditEnabled);
        Assert.True(auditInfo.FieldAuditInfos["Name"].IsUpdateAuditEnabled);
        Assert.True(auditInfo.FieldAuditInfos["Score"].IsDeleteAuditEnabled);
    }

    [Fact]
    public async Task Refresh_ReplacesTheConfigurationWithoutChangingTheOneReadersHold()
    {
        ConfigureAudit("TestCategory", create: true);
        var before = Cache.Instance.TableAuditInfo;
        await Seed(new Audit { AuditId = Guid.NewGuid(), Name = "TestItem", IsCreate = true });

        await AuditStartupService.CacheAuditRecords(Db);

        var after = Cache.Instance.TableAuditInfo;
        Assert.NotSame(before, after);
        Assert.True(before.ContainsKey("TestCategory"));
        Assert.False(before.ContainsKey("TestItem"));
        Assert.True(after["TestItem"].IsCreateAuditEnabled);
        Assert.False(after.ContainsKey("TestCategory"));
    }

    [Fact]
    public async Task Refresh_ReloadsOnlyWhenTheMarkerChanges()
    {
        var audit = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem" };
        await Seed(audit);
        await AuditStartupService.CacheAuditRecords(Db);
        Assert.False(Cache.Instance.GetAuditInfo("TestItem")!.IsCreateAuditEnabled);

        audit.IsCreate = true;
        Db.Update(audit);
        await Db.SaveChangesAsync();
        await AuditStartupService.CacheAuditRecords(Db);
        Assert.False(Cache.Instance.GetAuditInfo("TestItem")!.IsCreateAuditEnabled);

        await Queries.UpdateSystemRecord(Db, AuditStartupService.AuditRefreshSystemRecord,
            DateTime.UtcNow.AddMinutes(1).ToString("O"));
        await AuditStartupService.CacheAuditRecords(Db);
        Assert.True(Cache.Instance.GetAuditInfo("TestItem")!.IsCreateAuditEnabled);
    }

    [Fact]
    public async Task Refresh_WithAnUnreadableMarker_StillLoads()
    {
        await Seed(new Audit { AuditId = Guid.NewGuid(), Name = "TestItem", IsDelete = true });
        await Queries.UpdateSystemRecord(Db, AuditStartupService.AuditRefreshSystemRecord, "not a date");

        var response = await AuditStartupService.CacheAuditRecords(Db);

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.True(Cache.Instance.GetAuditInfo("TestItem")!.IsDeleteAuditEnabled);
    }

    [Fact]
    public async Task ApiChangeToAuditSettings_RefreshesThisServerAfterCommit()
    {
        await GrantTables("Audit");
        var audit = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem" };
        await Seed(audit);
        await AuditStartupService.CacheAuditRecords(Db);
        var marker = await RefreshMarker();

        var response = await Service.Update(CallerId, ApiInput("Audit", new { audit.AuditId, IsCreate = true }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.True(Cache.Instance.GetAuditInfo("TestItem")!.IsCreateAuditEnabled);
        Assert.NotEqual(marker, await RefreshMarker());
    }

    [Fact]
    public async Task RolledBackChangeToAuditSettings_LeavesTheCacheAndMarkerUnchanged()
    {
        await GrantTables("Audit");
        var audit = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem" };
        await Seed(audit);
        await AuditStartupService.CacheAuditRecords(Db);
        var marker = await RefreshMarker();

        var response = await Service.ExecuteTransaction(CallerId, async context =>
        {
            audit.IsCreate = true;
            await Service.Update(CallerId, audit, parent: context);
            await Service.TryExecuteBulkServiceLogic(BulkStage.Post, CallerId);
            return ServiceResult.Error("Rolled back");
        });

        Assert.False(response.Succeeded);
        Assert.False(Cache.Instance.GetAuditInfo("TestItem")!.IsCreateAuditEnabled);
        Assert.Equal(marker, await RefreshMarker());
    }

    [Fact]
    public void RefreshJob_RunsOnEveryServer()
    {
        Assert.Equal(ExecuteJobOn.All,
            typeof(AuditCacheRefreshJob).GetCustomAttribute<JobServerAttribute>()!.ExecuteJobOn);
    }

    [Fact]
    public async Task Sync_CreatesRecordsForMappedFieldsOnlyAndIsRepeatable()
    {
        await AuditStartupService.SyncAuditRecords(Db);
        await AuditStartupService.SyncAuditRecords(Db);

        await using var reader = CreateReader();
        Assert.Equal(Cache.Instance.TableMetadata.Count, await reader.Audits.CountAsync());
        var audit = await reader.Audits.SingleAsync(x => x.Name == "TestItem");
        Assert.True(audit.IsTable);
        var fields = await reader.AuditFields.Where(x => x.AuditId == audit.AuditId).Select(x => x.Name!)
            .ToListAsync();
        var mapped = Db.Model.FindEntityType(typeof(TestItem))!.GetProperties().Select(x => x.Name);
        Assert.Equal(mapped.Order(), fields.Order());
        Assert.Contains("TestCategoryId", fields);
        Assert.DoesNotContain("TestCategory", fields);
    }

    [Fact]
    public async Task Sync_MergesDuplicatesAndRemovesRecordsForMissingTablesAndFields()
    {
        var first = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem" };
        var duplicate = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem", IsDelete = true };
        var missingTable = new Audit { AuditId = Guid.NewGuid(), Name = "NoSuchTable", IsCreate = true };
        await Seed(first, duplicate, missingTable);
        await Seed(Field(first, "Name"), Field(first, "Name", update: true), Field(duplicate, "Score", create: true),
            Field(first, "TestCategory", create: true), Field(first, "Removed", create: true),
            Field(missingTable, "Name"));

        await AuditStartupService.SyncAuditRecords(Db);

        await using var reader = CreateReader();
        var audit = await reader.Audits.SingleAsync(x => x.Name == "TestItem");
        Assert.True(audit.IsDelete);
        Assert.False(await reader.Audits.AnyAsync(x => x.Name == "NoSuchTable"));
        var fields = await reader.AuditFields.Where(x => x.AuditId == audit.AuditId).ToListAsync();
        Assert.True(Assert.Single(fields, x => x.Name == "Name").IsUpdate);
        Assert.True(Assert.Single(fields, x => x.Name == "Score").IsCreate);
        Assert.DoesNotContain(fields, x => x.Name is "TestCategory" or "Removed");
        Assert.False(await reader.AuditFields.AnyAsync(x => x.AuditId == missingTable.AuditId));
    }
}
