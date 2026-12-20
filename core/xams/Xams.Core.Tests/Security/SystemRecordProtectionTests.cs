using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Base;
using Xams.Core.Entities;
using Xams.Core.Pipeline;
using Xams.Core.Pipeline.Stages;
using Xams.Core.Startup;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class SystemRecordProtectionTests : PipelineTestBase
{
    private sealed class DeleteStage : BasePipelineStage
    {
        public override Task<Xams.Core.Dtos.Response<object?>> Execute(PipelineContext context) =>
            context.DataRepository.Delete(context.Entity, preventSave: false);
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Team")]
    [InlineData("Role")]
    public async Task BuiltInIdentity_DeleteIsRejectedAndRowRemains(string table)
    {
        object entity = table switch
        {
            "User" => new User { UserId = SystemRecords.SystemUserId, Name = "SYSTEM" },
            "Team" => new Team { TeamId = SystemRecords.SystemAdministratorTeamId, Name = "Admins" },
            _ => new Role { RoleId = SystemRecords.SystemAdministratorRoleId, Name = "Admin" }
        };
        await Seed(entity);
        var response = await Run(Context(entity, DataOperation.Delete, entity), new PipeProtectSystemRecords(), new DeleteStage());
        Assert.False(response.Succeeded);
        Assert.Contains("system record", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.NotNull(await reader.FindAsync(entity.GetType(), Cache.Instance.GetTableMetadata(table).PrimaryKeyProperty.GetValue(entity)));
    }

    [Theory]
    [InlineData(DataOperation.Update)]
    [InlineData(DataOperation.Delete)]
    public async Task SystemPermission_CannotBeChangedEvenWhenSubmittedTagIsChanged(DataOperation operation)
    {
        var original = new Permission { PermissionId = Guid.NewGuid(), Name = "TABLE_TestItem_READ_SYSTEM", Tag = "System" };
        await Seed(original);
        var changed = new Permission { PermissionId = original.PermissionId, Name = "Changed", Tag = "Custom" };
        var response = await Run(Context(changed, operation, original), new PipeProtectSystemRecords(),
            operation == DataOperation.Delete ? new DeleteStage() : new PipeEntityUpdate());
        Assert.False(response.Succeeded);
        await using var reader = CreateReader();
        var stored = await reader.Permissions.SingleAsync();
        Assert.Equal(original.Name, stored.Name);
        Assert.Equal(original.Tag, stored.Tag);
    }

    [Theory]
    [InlineData(DataOperation.Create)]
    [InlineData(DataOperation.Delete)]
    public async Task JobRows_CannotBeCreatedOrDeletedThroughCrud(DataOperation operation)
    {
        var job = new Job { JobId = Guid.NewGuid(), Name = "Scheduled" };
        if (operation == DataOperation.Delete) await Seed(job);
        var response = await Run(Context(job, operation, job), new PipeProtectSystemRecords(),
            operation == DataOperation.Delete ? new DeleteStage() : new PipeEntityCreate());
        Assert.False(response.Succeeded);
        await using var reader = CreateReader();
        Assert.Equal(operation == DataOperation.Delete ? 1 : 0, await reader.Jobs.CountAsync());
    }

    [Fact]
    public async Task CustomPermission_CanBeDeletedWithoutAffectingSystemPermission()
    {
        var custom = new Permission { PermissionId = Guid.NewGuid(), Name = "CUSTOM_Example", Tag = "Custom" };
        var system = new Permission { PermissionId = Guid.NewGuid(), Name = "TABLE_TestItem_READ_SYSTEM", Tag = "System" };
        await Seed(custom, system);
        var response = await Run(Context(custom, DataOperation.Delete, custom), new PipeProtectSystemRecords(), new DeleteStage());
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Equal(system.PermissionId, (await reader.Permissions.SingleAsync()).PermissionId);
    }

    [Theory]
    [InlineData("TABLE_TestItem_READ_USER")]
    [InlineData("ACTION_Example")]
    [InlineData("JOB_Example")]
    [InlineData("HUB_Example")]
    public async Task ReservedPermissionPrefix_CannotBeCreatedThroughPermissionRules(string name)
    {
        var response = await Run(Context(new Permission { PermissionId = Guid.NewGuid(), Name = name }),
            new PipePermissionRules(), new PipeEntityCreate());
        Assert.False(response.Succeeded);
        Assert.Contains("Cannot create permissions", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.Permissions.ToListAsync());
    }
}
