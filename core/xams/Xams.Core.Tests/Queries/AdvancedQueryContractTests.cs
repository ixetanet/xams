using System.Text.Json;
using Xams.Core.Dtos.Data;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AdvancedQueryContractTests : FrameworkTestBase
{
    private static Join CategoryJoin(string type = "left", string? alias = "category") => new()
    {
        fromTable = "TestItem", fromField = "TestCategoryId", toTable = "TestCategory",
        toField = "TestCategoryId", alias = alias, type = type, fields = ["Name"]
    };

    [Theory]
    [InlineData("left")]
    [InlineData("LEFT")]
    [InlineData("Left")]
    public async Task LeftJoinType_IsCaseInsensitiveAndKeepsUnmatchedRows(string type)
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin(type)];
        var output = await Read(input);
        Assert.Equal(4, output.results.Count);
        Assert.Null(Row(output.results[3])["category.Name"]);
    }

    [Fact]
    public async Task DefaultJoinAlias_UsesTargetTableName()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin(alias: null)];
        Assert.Equal("First", Row((await Read(input)).results[0])["TestCategory.Name"]);
    }

    [Fact]
    public async Task JoinOnlyProjection_OmitsRootBusinessFields()
    {
        await SeedItems();
        var input = ItemsRead();
        input.fields = [];
        input.joins = [CategoryJoin("inner")];
        var output = await Read(input);
        Assert.Equal(3, output.results.Count);
        Assert.All(output.results, row =>
        {
            Assert.Contains("category.Name", Row(row).Keys);
            Assert.DoesNotContain("Name", Row(row).Keys);
        });
    }

    [Fact]
    public async Task NestedJoinFilters_AliasEveryLeafAndApplyBooleanGroup()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin("inner")];
        input.joins[0].filters = [new() { logicalOperator = "OR", filters =
            [Filter("Name", "==", "Second"), Filter("Name", "==", "Absent")] }];
        Assert.Equal(["Alpine"], Names(await Read(input)));
    }

    [Fact]
    public async Task ReusingReadRequest_DoesNotAccumulateJoinAliases()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin("inner")];
        input.joins[0].filters = [Filter("Name", "==", "First")];
        var before = JsonSerializer.Serialize(input);
        Assert.Equal(["Alpha", "Bravo"], Names(await Read(input)));
        Assert.Equal(["Alpha", "Bravo"], Names(await Read(input)));
        // Page defaults are applied by the repository; nested query definitions must remain unchanged.
        Assert.Equal("Name", input.joins[0].filters![0].field);
        Assert.Equal(JsonSerializer.Deserialize<ReadInput>(before)!.joins![0].fields, input.joins[0].fields);
    }

    [Fact]
    public async Task EmptyExclusionSubquery_LeavesAllRootRows()
    {
        await SeedItems();
        var input = ItemsRead();
        input.except = [new() { fromField = "TestItemId", query = new()
        {
            tableName = "TestItem", fields = ["TestItemId"], filters = [Filter("Score", ">", "100")]
        } }];
        Assert.Equal(["Alpha", "Bravo", "Alpine", "Delta"], Names(await Read(input)));
    }

    [Fact]
    public async Task ExclusionSubquery_MustHaveReadPermissionForItsTable()
    {
        await SeedItems();
        var input = ItemsRead();
        input.except = [new() { fromField = "TestCategoryId", query = new()
        {
            tableName = "TestCategory", fields = ["TestCategoryId"]
        } }];
        var response = await ReadRaw(input, ["TABLE_TestItem_READ_SYSTEM"]);
        Assert.False(response.Succeeded);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task DistinctPagination_CountsDistinctValuesBeforeApplyingPage()
    {
        await SeedItems();
        var input = new ServiceQuery("Active").From("TestItem").OrderBy("Active").Distinct().Top(1).Page(2).ToReadInput();
        var output = await Read(input);
        Assert.Equal(2, output.totalResults);
        Assert.Equal(2, output.pages);
        Assert.True((bool)Row(Assert.Single(output.results))["Active"]!);
    }

    [Fact]
    public async Task AndGroupFollowingOr_UsesAndPrecedenceForRightOperand()
    {
        await SeedItems();
        var query = new ServiceQuery("Name").From("TestItem").OrderBy("Score")
            .Where("Name", "==", "Alpha").Or("Active", "==", false)
            .And(ServiceQuery.Exp("Score", ">", 20));
        Assert.Equal(["Alpha", "Delta"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task AndAfterGroupedOr_TreatsExplicitGroupAsOneOperand()
    {
        await SeedItems();
        var query = new ServiceQuery("Name").From("TestItem").OrderBy("Score")
            .Where("Name", "==", "Alpha").Or(ServiceQuery.Exp("Name", "==", "Bravo").Or("Name", "==", "Delta"))
            .And("Score", ">", 20);
        Assert.Equal(["Alpha", "Delta"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task NullableDateFilter_ReturnsOnlyMissingDates()
    {
        await Seed(new TestItem { Name = "Missing" }, new TestItem { Name = "Present", DueOn = new(2025, 1, 1) });
        var input = ItemsRead();
        input.filters = [Filter("DueOn", "==", null)];
        Assert.Equal(["Missing"], Names(await Read(input)));
    }

    [Fact]
    public async Task TwoIndependentExclusions_CombineWithoutOverwritingEachOther()
    {
        await SeedItems();
        var query = new ServiceQuery("Name").From("TestItem").OrderBy("Score")
            .Except("TestItemId", new ServiceQuery("TestItemId").From("TestItem").Where("Name", "==", "Alpha"))
            .Except("TestItemId", new ServiceQuery("TestItemId").From("TestItem").Where("Name", "==", "Delta"));
        Assert.Equal(["Bravo", "Alpine"], Names(await Read(query.ToReadInput())));
    }
}
