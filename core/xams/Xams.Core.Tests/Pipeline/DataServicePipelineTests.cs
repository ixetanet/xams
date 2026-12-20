using Microsoft.EntityFrameworkCore;
using Xams.Core.Dtos.Data;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class DataServicePipelineTests : ServiceTestBase
{
    private List<string> Trace => (List<string>)Service.GetTransactionBag()["HookTrace"];

    [Fact]
    public async Task Create_ExecutesAllHooksAndReturnsPersistedPostHookValues()
    {
        await GrantTables("TestWorkflow");
        var response = await Service.Create(CallerId, new TestWorkflow());
        Assert.True(response.Succeeded);
        var returned = Assert.IsType<TestWorkflow>(response.Data);
        Assert.Equal($"Create:{CallerId}", returned.HookStamp);
        Assert.Equal(new[] { "Create:PreValidation", "Create:PreOperation", "Create:PostOperation" }, Trace);
        await using var reader = CreateReader();
        Assert.Equal(returned.HookStamp, (await reader.Set<TestWorkflow>().SingleAsync()).HookStamp);
    }

    [Fact]
    public async Task PreValidationHook_NormalizesBeforeValidationAndSave()
    {
        await GrantTables("TestWorkflow");
        await Service.Create(CallerId, new TestWorkflow { Name = "  Trimmed  " });
        await using var reader = CreateReader();
        Assert.Equal("Trimmed", (await reader.Set<TestWorkflow>().SingleAsync()).Name);
    }

    [Fact]
    public async Task UpdateHook_ReceivesStoredPreEntity()
    {
        await GrantTables("TestWorkflow");
        var original = new TestWorkflow { Name = "Before" };
        await Seed(original);
        var response = await Service.Update(CallerId, new TestWorkflow { TestWorkflowId = original.TestWorkflowId, Name = "After" });
        var returned = Assert.IsType<TestWorkflow>(response.Data);
        Assert.Equal("Before", returned.PreviousName);
        Assert.Equal($"Update:{CallerId}", returned.HookStamp);
        await using var reader = CreateReader();
        Assert.Equal("After", (await reader.Set<TestWorkflow>().SingleAsync()).Name);
    }

    [Fact]
    public async Task Delete_ExecutesHooksAndRemovesRecord()
    {
        await GrantTables("TestWorkflow");
        var item = new TestWorkflow();
        await Seed(item);
        var response = await Service.Delete(CallerId, item);
        Assert.True(response.Succeeded);
        Assert.Equal(new[] { "Delete:PreValidation", "Delete:PreOperation", "Delete:PostOperation" }, Trace);
        await using var reader = CreateReader();
        Assert.Empty(await reader.Set<TestWorkflow>().ToListAsync());
    }

    [Fact]
    public async Task MissingCreatePermission_PreventsHooksAndWrite()
    {
        await Grant("TABLE_TestWorkflow_READ_SYSTEM");
        var error = await Assert.ThrowsAsync<Exception>(() => Service.Create(CallerId, new TestWorkflow()));
        Assert.Contains("permissions", error.Message);
        Assert.False(Service.GetTransactionBag().ContainsKey("HookTrace"));
        await using var reader = CreateReader();
        Assert.Empty(await reader.Set<TestWorkflow>().ToListAsync());
    }

    [Fact]
    public async Task PreOperationRejection_PreventsSaveAndPostHook()
    {
        await GrantTables("TestWorkflow");
        var error = await Assert.ThrowsAsync<Exception>(() => Service.Create(CallerId, new TestWorkflow { Name = "reject" }));
        Assert.Equal("Hook rejected", error.Message);
        Assert.DoesNotContain("Create:PostOperation", Trace);
        await using var reader = CreateReader();
        Assert.Empty(await reader.Set<TestWorkflow>().ToListAsync());
    }

    [Fact]
    public async Task TypedCreateWithoutOuterTransaction_PostHookFailureLeavesSavedRow()
    {
        await GrantTables("TestWorkflow");
        var error = await Assert.ThrowsAsync<Exception>(() => Service.Create(CallerId, new TestWorkflow { Name = "postfail" }));
        Assert.Equal("Post hook rejected", error.Message);
        await using var reader = CreateReader();
        Assert.Equal("postfail", (await reader.Set<TestWorkflow>().SingleAsync()).Name);
    }

    [Fact]
    public async Task HookException_OuterTransactionRollsBackEarlierWrites()
    {
        await GrantTables("TestWorkflow");
        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            await Service.Create(CallerId, new TestWorkflow { Name = "First" });
            return await Service.Create(CallerId, new TestWorkflow { Name = "throw" });
        });
        Assert.False(response.Succeeded);
        Assert.Contains("Hook threw", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.Set<TestWorkflow>().ToListAsync());
    }

    [Fact]
    public async Task PostHookFailure_OuterTransactionRollsBackSavedRow()
    {
        await GrantTables("TestWorkflow");
        var response = await Service.ExecuteTransaction(CallerId, _ => Service.Create(CallerId, new TestWorkflow { Name = "postfail" }));
        Assert.False(response.Succeeded);
        await using var reader = CreateReader();
        Assert.Empty(await reader.Set<TestWorkflow>().ToListAsync());
    }

    [Fact]
    public async Task SuccessfulOuterTransaction_CommitsHookChanges()
    {
        await GrantTables("TestWorkflow");
        var response = await Service.ExecuteTransaction(CallerId, _ => Service.Create(CallerId, new TestWorkflow()));
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Equal($"Create:{CallerId}", (await reader.Set<TestWorkflow>().SingleAsync()).HookStamp);
    }

    [Fact]
    public async Task TypedUpdate_UsesCompleteEntityRatherThanApiPatchSemantics()
    {
        await GrantTables("TestWorkflow");
        var before = new TestWorkflow { Counter = 9 };
        await Seed(before);
        await Service.Update(CallerId, new TestWorkflow { TestWorkflowId = before.TestWorkflowId, Name = "Replacement" });
        await using var reader = CreateReader();
        var stored = await reader.Set<TestWorkflow>().SingleAsync();
        Assert.Equal(0, stored.Counter);
        Assert.Equal("Replacement", stored.Name);
    }

    [Fact]
    public async Task EmptyPrimaryKey_CreateGeneratesIdentityBeforePostHook()
    {
        await GrantTables("TestWorkflow");
        var response = await Service.Create(CallerId, new TestWorkflow { TestWorkflowId = Guid.Empty });
        var item = Assert.IsType<TestWorkflow>(response.Data);
        Assert.NotEqual(Guid.Empty, item.TestWorkflowId);
        await using var reader = CreateReader();
        Assert.Equal(item.TestWorkflowId, (await reader.Set<TestWorkflow>().SingleAsync()).TestWorkflowId);
    }

    [Fact]
    public async Task RepeatedDelete_InSameServiceDoesNotInvokeHooksTwice()
    {
        await GrantTables("TestWorkflow");
        var item = new TestWorkflow();
        await Seed(item);
        Assert.True((await Service.Delete(CallerId, item)).Succeeded);
        Assert.True((await Service.Delete(CallerId, item)).Succeeded);
        Assert.Equal(3, Trace.Count);
        await using var reader = CreateReader();
        Assert.Empty(await reader.Set<TestWorkflow>().ToListAsync());
    }

    [Fact]
    public async Task FullReadPipeline_ReturnsRowsWithUiPermissions()
    {
        await GrantTables("TestWorkflow");
        await Seed(new TestWorkflow { Name = "Visible" });
        var response = await Service.Read(CallerId, new ReadInput { tableName = "TestWorkflow", fields = ["TestWorkflowId", "Name"] });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        var row = Row(Assert.Single(response.Data!.results));
        Assert.Equal("Visible", row["Name"]);
        Assert.Contains("_ui_info_", row.Keys);
    }
}
