using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Pipeline.Stages;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class DefaultFieldTests : PipelineTestBase
{
    [Fact]
    public async Task CreateWithoutOwner_AssignsCallerAndActivatesRecord()
    {
        var user = Guid.NewGuid();
        var item = new TestTrackedRecord();
        var response = await Run(Context(item, userId: user), new PipeSetDefaultFields(), new PipeEntityCreate());
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var stored = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal(user, stored.OwningUserId);
        Assert.Null(stored.OwningTeamId);
        Assert.True(stored.IsActive);
    }

    [Fact]
    public async Task CreateWithTeam_PreservesExplicitTeamOwnership()
    {
        var team = Guid.NewGuid();
        var item = new TestTrackedRecord { OwningTeamId = team };
        var response = await Run(Context(item, userId: Guid.NewGuid()), new PipeSetDefaultFields(), new PipeEntityCreate());
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var stored = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal(team, stored.OwningTeamId);
        Assert.Null(stored.OwningUserId);
    }

    [Fact]
    public async Task Create_StampsActorAndCurrentUtcTimes()
    {
        var user = Guid.NewGuid();
        var start = DateTime.UtcNow;
        var item = new TestTrackedRecord();
        var response = await Run(Context(item, userId: user), new PipeSetDefaultFields(), new PipeEntityCreate());
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var stored = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal(user, stored.CreatedById);
        Assert.Equal(user, stored.UpdatedById);
        Assert.InRange(stored.CreatedDate, start, DateTime.UtcNow);
        Assert.InRange(stored.UpdatedDate, start, DateTime.UtcNow);
    }

    [Fact]
    public async Task Update_PreservesCreatorAndOriginalOwnerWhileStampingModifier()
    {
        var before = new TestTrackedRecord { CreatedById = Guid.NewGuid(), CreatedDate = new(2020, 1, 1), OwningUserId = Guid.NewGuid() };
        await Seed(before);
        var modifier = Guid.NewGuid();
        var changed = new TestTrackedRecord { TestTrackedRecordId = before.TestTrackedRecordId, CreatedById = modifier, CreatedDate = DateTime.UtcNow };
        var response = await Run(Context(changed, DataOperation.Update, before, userId: modifier), new PipeSetDefaultFields(), new PipeEntityUpdate());
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var stored = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal(before.CreatedDate, stored.CreatedDate);
        Assert.Equal(before.CreatedById, stored.CreatedById);
        Assert.Equal(before.OwningUserId, stored.OwningUserId);
        Assert.Equal(modifier, stored.UpdatedById);
        Assert.True(stored.UpdatedDate > before.CreatedDate);
    }

    [Fact]
    public async Task LookupDefault_CopiesNameFromRelatedDatabaseRecord()
    {
        var category = new TestCategory { Name = "Related label" };
        await Seed(category);
        var item = new TestTrackedRecord { TestCategoryId = category.TestCategoryId };
        var response = await Run(Context(item, userId: Guid.NewGuid()), new PipeSetDefaultFields(), new PipeEntityCreate());
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Equal(category.Name, (await reader.TestTrackedRecords.SingleAsync()).CategoryLabel);
    }

    [Fact]
    public async Task MissingLookup_RejectsCreationBeforePersistence()
    {
        var item = new TestTrackedRecord { TestCategoryId = Guid.NewGuid() };
        var response = await Run(Context(item, userId: Guid.NewGuid()), new PipeSetDefaultFields(), new PipeEntityCreate());
        Assert.False(response.Succeeded);
        Assert.Contains("Could not find TestCategory", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestTrackedRecords.ToListAsync());
    }
}
