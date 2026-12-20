using Microsoft.EntityFrameworkCore;
using Xams.Core.Contexts;
using Xams.Core.Entities;
using Xams.Core.Pipeline;
using Xams.Core.Services.Auditing;
using Xams.Core.Startup;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AuditRetentionTests : AuditTestBase
{
    private JobServiceContext JobContext() => new(new PipelineContext
    {
        UserId = SystemRecords.SystemUserId,
        DataService = Service,
        DataRepository = Repository,
        MetadataRepository = Service.GetMetadataRepository(),
        SecurityRepository = Service.GetSecurityRepository(),
        TransactionBag = Service.GetTransactionBag()
    });

    private static AuditHistory History(int ageInDays) => new()
    {
        AuditHistoryId = Guid.NewGuid(), Name = $"{ageInDays} days", Operation = "Update", TableName = "TestItem",
        CreatedDate = DateTime.UtcNow.AddDays(-ageInDays)
    };

    private static AuditHistoryDetail Detail(AuditHistory history) => new()
    {
        AuditHistoryDetailId = Guid.NewGuid(), AuditHistoryId = history.AuditHistoryId, FieldName = "Name"
    };

    private async Task<(List<string> Histories, int Details)> Remaining()
    {
        await using var reader = CreateReader();
        return (await reader.AuditHistories.Select(x => x.Name).ToListAsync(),
            await reader.AuditHistoryDetails.CountAsync());
    }

    [Fact]
    public async Task Job_DeletesExpiredHistoryWithItsDetailsAndKeepsRecentHistory()
    {
        var expired = History(40);
        var recent = History(5);
        await Seed(expired, recent, Detail(expired), Detail(expired), Detail(recent));

        var response = await new AuditHistoryRetentionJob().Execute(JobContext());

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var (histories, details) = await Remaining();
        Assert.Equal(new[] { "5 days" }, histories);
        Assert.Equal(1, details);
    }

    [Fact]
    public async Task Purge_DeletesMoreRowsThanOneBatch()
    {
        var histories = Enumerable.Range(0, AuditHistoryRetentionJob.BatchSize + 250).Select(_ => History(60)).ToList();
        await Seed(histories.Cast<object>().Concat(histories.Select(Detail)).ToArray());

        var deleted = await AuditHistoryRetentionJob.Purge(Db, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(histories.Count, deleted);
        var (remaining, details) = await Remaining();
        Assert.Empty(remaining);
        Assert.Equal(0, details);
    }

    [Fact]
    public async Task RetentionSetting_ControlsTheCutoff()
    {
        await Seed(new Setting
        {
            SettingId = Guid.NewGuid(), Name = AuditStartupService.AuditRetentionSetting, Value = "7"
        });
        await Seed(History(10), History(3));

        await new AuditHistoryRetentionJob().Execute(JobContext());

        Assert.Equal(new[] { "3 days" }, (await Remaining()).Histories);
    }

    [Theory]
    [InlineData("not a number")]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task InvalidRetentionSetting_UsesTheDefaultRetention(string value)
    {
        await Seed(new Setting
        {
            SettingId = Guid.NewGuid(), Name = AuditStartupService.AuditRetentionSetting, Value = value
        });
        await Seed(History(AuditHistoryRetentionJob.DefaultRetentionDays + 5),
            History(AuditHistoryRetentionJob.DefaultRetentionDays - 5));

        var response = await new AuditHistoryRetentionJob().Execute(JobContext());

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Equal(new[] { $"{AuditHistoryRetentionJob.DefaultRetentionDays - 5} days" },
            (await Remaining()).Histories);
    }
}
