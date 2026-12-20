using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Dtos.Data;
using Xams.Core.Pipeline.Stages;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class MultiSelectRelationshipTests : ServiceTestBase
{
    private readonly TestBoard _board = new();
    private readonly TestTag _first = new() { Name = "First" };
    private readonly TestTag _second = new() { Name = "Second" };

    private async Task Setup(bool grantJunction = true)
    {
        if (grantJunction) await GrantTables("TestBoard", "TestTag", "TestBoardTag");
        else await GrantTables("TestBoard", "TestTag");
        await Seed(_board, _first, _second);
    }

    private async Task Apply(Dictionary<string, dynamic> fields, DataOperation operation = DataOperation.Update)
    {
        var context = Context(_board, operation, _board, fields, CallerId);
        context.CreateServiceContext();
        var response = await Run(context, new PipeMultiSelectFields());
        Assert.True(response.Succeeded, response.FriendlyMessage);
    }

    private async Task AssertTargets(params Guid[] expected)
    {
        await using var reader = CreateReader();
        Assert.Equal(expected.Order(), (await reader.Set<TestBoardTag>().Where(x => x.TestBoardId == _board.TestBoardId)
            .Select(x => x.TestTagId).ToArrayAsync()).Order());
    }

    [Theory]
    [InlineData("json strings")]
    [InlineData("json objects")]
    [InlineData("guid objects")]
    [InlineData("dictionary objects")]
    public async Task CreateSelections_AcceptsSupportedPayloadFormats(string format)
    {
        await Setup();
        object payload = format switch
        {
            "json strings" => JsonSerializer.SerializeToElement(new[] { _first.TestTagId, _second.TestTagId }),
            "json objects" => JsonSerializer.SerializeToElement(new[] { new { id = _first.TestTagId }, new { id = _second.TestTagId } }),
            "guid objects" => new object[] { _first.TestTagId, _second.TestTagId },
            _ => new object[] { new Dictionary<string, object> { ["id"] = _first.TestTagId.ToString() },
                new Dictionary<string, object> { ["id"] = _second.TestTagId } }
        };
        await Apply(new() { ["Tags"] = payload }, DataOperation.Create);
        await AssertTargets(_first.TestTagId, _second.TestTagId);
    }

    [Fact]
    public async Task UpdateSelections_AddsNewAndRemovesDeselectedRelationship()
    {
        await Setup();
        await Seed(new TestBoardTag { TestBoardId = _board.TestBoardId, TestTagId = _first.TestTagId });
        await Apply(new() { ["Tags"] = JsonSerializer.SerializeToElement(new[] { _second.TestTagId }) });
        await AssertTargets(_second.TestTagId);
        Assert.Equal(2, await Db.Set<TestTag>().CountAsync());
    }

    [Fact]
    public async Task OmittedField_PreservesExistingRelationships()
    {
        await Setup();
        var link = new TestBoardTag { TestBoardId = _board.TestBoardId, TestTagId = _first.TestTagId };
        await Seed(link);
        await Apply(new() { ["Name"] = "Unrelated update" });
        await AssertTargets(_first.TestTagId);
        Assert.Equal(link.TestBoardTagId, (await Db.Set<TestBoardTag>().SingleAsync()).TestBoardTagId);
    }

    [Fact]
    public async Task EmptyArray_ClearsAllSelectionsWithoutDeletingTargets()
    {
        await Setup();
        await Seed(new TestBoardTag { TestBoardId = _board.TestBoardId, TestTagId = _first.TestTagId });
        await Apply(new() { ["Tags"] = JsonSerializer.SerializeToElement(Array.Empty<Guid>()) });
        await AssertTargets();
        Assert.Equal(2, await Db.Set<TestTag>().CountAsync());
    }

    [Fact]
    public async Task DuplicateSelections_CreateOnlyOneJunctionPerTarget()
    {
        await Setup();
        await Apply(new() { ["Tags"] = JsonSerializer.SerializeToElement(new[] { _first.TestTagId, _first.TestTagId }) });
        await AssertTargets(_first.TestTagId);
    }

    [Fact]
    public async Task ReadSelections_ReturnsTargetIdsAndDisplayNames()
    {
        await Setup();
        await Seed(new TestBoardTag { TestBoardId = _board.TestBoardId, TestTagId = _first.TestTagId });
        var output = await Read(new ReadInput { tableName = "TestBoard", fields = ["TestBoardId", "Tags"] },
            ["TABLE_TestBoard_READ_SYSTEM"]);
        var tags = Assert.IsAssignableFrom<IEnumerable<object>>(Row(Assert.Single(output.results))["Tags"]);
        var tag = Row(Assert.Single(tags));
        Assert.Equal(_first.TestTagId.ToString(), tag["id"]);
        Assert.Equal("First", tag["name"]);
    }

    [Fact]
    public async Task ReadBoardWithoutSelections_ReturnsEmptyArray()
    {
        await Setup();
        var output = await Read(new ReadInput { tableName = "TestBoard", fields = ["TestBoardId", "Tags"] },
            ["TABLE_TestBoard_READ_SYSTEM"]);
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<object>>(Row(Assert.Single(output.results))["Tags"]));
    }

    [Fact]
    public async Task ClearingOneBoard_DoesNotRemoveAnotherBoardsSelections()
    {
        await Setup();
        var other = new TestBoard { Name = "Other" };
        await Seed(other);
        await Seed(new TestBoardTag { TestBoardId = _board.TestBoardId, TestTagId = _first.TestTagId },
            new TestBoardTag { TestBoardId = other.TestBoardId, TestTagId = _first.TestTagId });
        await Apply(new() { ["Tags"] = JsonSerializer.SerializeToElement(Array.Empty<Guid>()) });
        await AssertTargets();
        await using var reader = CreateReader();
        Assert.Equal(other.TestBoardId, (await reader.Set<TestBoardTag>().SingleAsync()).TestBoardId);
    }

    [Fact]
    public async Task MissingJunctionCreatePermission_PreventsRelationshipWrite()
    {
        await Setup(grantJunction: false);
        var context = Context(_board, DataOperation.Create, fields: new()
        {
            ["Tags"] = JsonSerializer.SerializeToElement(new[] { _first.TestTagId })
        }, userId: CallerId);
        context.CreateServiceContext();
        var error = await Assert.ThrowsAsync<Exception>(() => Run(context, new PipeMultiSelectFields()));
        Assert.Contains("permissions", error.Message);
        await AssertTargets();
    }
}
