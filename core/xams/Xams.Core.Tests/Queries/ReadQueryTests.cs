using System.Text.Json;
using Xams.Core.Dtos.Data;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ReadQueryTests : FrameworkTestBase
{
    [Fact]
    public async Task Equality_ReturnsOnlyExactMatches()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Name", "==", "Alpha")];
        Assert.Equal(["Alpha"], Names(await Read(input)));
    }

    [Fact]
    public async Task Contains_MatchesWithoutCaseSensitivity()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Name", "contains", "ALP")];
        Assert.Equal(["Alpha", "Alpine"], Names(await Read(input)));
    }

    [Fact]
    public async Task NumericComparison_IncludesBoundaryAndExcludesSmallerValues()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Score", ">=", "30")];
        Assert.Equal(["Alpine", "Delta"], Names(await Read(input)));
    }

    [Fact]
    public async Task BooleanFilter_ExcludesFalseValues()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Active", "==", "true")];
        Assert.Equal(["Alpha", "Alpine"], Names(await Read(input)));
    }

    [Fact]
    public async Task NullFilter_SelectsMissingRelationships()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("TestCategoryId", "==", null)];
        Assert.Equal(["Delta"], Names(await Read(input)));
    }

    [Fact]
    public async Task NestedFilters_CombineAndWithOr()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters =
        [
            new() { logicalOperator = "OR", filters =
            [
                new() { logicalOperator = "AND", filters = [Filter("Active", "==", "true"), Filter("Score", ">", "10")] },
                Filter("Name", "==", "Bravo")
            ] }
        ];
        Assert.Equal(["Bravo", "Alpine"], Names(await Read(input)));
    }

    [Fact]
    public async Task IdRead_ReturnsRequestedRecord()
    {
        var items = await SeedItems();
        var input = ItemsRead();
        input.id = JsonSerializer.SerializeToElement(items[2].TestItemId);
        Assert.Equal(["Alpine"], Names(await Read(input)));
    }

    [Fact]
    public async Task MultipleSortFields_ApplySecondaryOrderWithinTies()
    {
        await SeedItems();
        var input = ItemsRead();
        input.orderBy = [new() { field = "Active", order = "desc" }, new() { field = "Score", order = "desc" }];
        Assert.Equal(["Alpine", "Alpha", "Delta", "Bravo"], Names(await Read(input)));
    }

    [Fact]
    public async Task Pagination_ReturnsRequestedPageAndFilteredTotals()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Score", ">=", "20")];
        input.maxResults = 2;
        input.page = 2;
        var output = await Read(input);
        Assert.Equal(["Delta"], Names(output));
        Assert.Equal(3, output.totalResults);
        Assert.Equal(2, output.pages);
        Assert.Equal(2, output.currentPage);
        Assert.Equal(2, output.maxResults);
    }

    [Fact]
    public async Task PageBeyondResults_ReturnsEmptyPageWithTotals()
    {
        await SeedItems();
        var input = ItemsRead();
        input.maxResults = 2;
        input.page = 3;
        var output = await Read(input);
        Assert.Empty(output.results);
        Assert.Equal(4, output.totalResults);
        Assert.Equal(2, output.pages);
    }

    [Fact]
    public async Task OmittedPageSizeAndNegativePage_UseDefaults()
    {
        await SeedItems();
        var input = ItemsRead();
        input.page = -1;
        var output = await Read(input);
        Assert.Equal(1, output.currentPage);
        Assert.Equal(50, output.maxResults);
        Assert.Equal(4, output.results.Count);
    }

    [Fact]
    public async Task ExplicitProjection_ExcludesUnrequestedBusinessFields()
    {
        await SeedItems();
        var input = ItemsRead();
        input.fields = ["Name"];
        var output = await Read(input);
        Assert.All(output.results, row => Assert.Equal(
            new[] { "Name", "OwningTeamId", "OwningUserId" }, Row(row).Keys.Order().ToArray()));
        Assert.Equal(["Alpha", "Bravo", "Alpine", "Delta"], Names(output));
    }

    [Fact]
    public async Task Wildcard_OmitsHiddenFieldsAndProjectsNullableLookups()
    {
        await SeedItems();
        var input = ItemsRead();
        input.fields = ["*"];
        var output = await Read(input);
        Assert.All(output.results, row => Assert.DoesNotContain("Secret", Row(row).Keys));
        Assert.Equal("First", Row(output.results[0])["TestCategory"]);
        Assert.Null(Row(output.results[3])["TestCategory"]);
    }

    [Fact]
    public async Task Distinct_RemovesDuplicatesAndCountsProjectedRows()
    {
        await SeedItems();
        var input = ItemsRead();
        input.fields = ["Active"];
        input.orderBy = [new() { field = "Active", order = "asc" }];
        input.distinct = true;
        var output = await Read(input);
        Assert.Equal(2, output.totalResults);
        Assert.Equal(new[] { false, true }, output.results.Select(row => (bool)Row(row)["Active"]!));
    }

    private static Join CategoryJoin(string type) => new()
    {
        type = type, fromTable = "TestItem", fromField = "TestCategoryId", toTable = "TestCategory",
        toField = "TestCategoryId", alias = "category", fields = ["Name"]
    };

    [Fact]
    public async Task InnerJoin_ExcludesUnmatchedRowsAndUsesAlias()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin("inner")];
        var output = await Read(input);
        Assert.Equal(["Alpha", "Bravo", "Alpine"], Names(output));
        Assert.Equal(new[] { "First", "First", "Second" }, output.results.Select(row => Row(row)["category.Name"]));
    }

    [Fact]
    public async Task LeftJoin_PreservesRowsWithoutRelatedRecord()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin("left")];
        var output = await Read(input);
        Assert.Equal(4, output.results.Count);
        Assert.Null(Row(output.results[3])["category.Name"]);
    }

    [Fact]
    public async Task JoinFilter_RestrictsResultsByRelatedField()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [CategoryJoin("inner")];
        input.joins[0].filters = [Filter("Name", "==", "Second")];
        Assert.Equal(["Alpine"], Names(await Read(input)));

        input.filters = [];
        Assert.Equal(["Alpine"], Names(await Read(input)));

        input.filters = [Filter("Score", "<", "30")];
        Assert.Empty((await Read(input)).results);
        Assert.Equal("Name", input.joins[0].filters![0].field);
    }

    [Fact]
    public async Task Except_RemovesIdsReturnedBySubquery()
    {
        await SeedItems();
        var input = ItemsRead();
        input.except = [new() { fromField = "TestItemId", query = new()
        {
            tableName = "TestItem", fields = ["TestItemId"], filters = [Filter("Active", "==", "true")]
        } }];
        Assert.Equal(["Bravo", "Delta"], Names(await Read(input)));
    }

    [Fact]
    public async Task UnknownProjectionField_ReturnsFailure()
    {
        await SeedItems();
        var input = ItemsRead();
        input.fields = ["Missing"];
        var response = await ReadRaw(input);
        Assert.False(response.Succeeded);
        Assert.Contains("Field Missing does not exist", response.FriendlyMessage);
    }

    [Fact]
    public async Task InvalidFilterOperator_ReturnsFailure()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Score", "invalid", "20")];
        var response = await ReadRaw(input);
        Assert.False(response.Succeeded);
        Assert.Contains("Invalid operator", response.FriendlyMessage);
    }

    [Fact]
    public async Task InvalidSortDirection_ReturnsFailure()
    {
        await SeedItems();
        var input = ItemsRead();
        input.orderBy = [new() { field = "Score", order = "sideways" }];
        var response = await ReadRaw(input);
        Assert.False(response.Succeeded);
        Assert.Contains("order", response.FriendlyMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Find_BatchesMoreThanFiveHundredIdsAndIgnoresMissingIds()
    {
        var items = Enumerable.Range(0, 501).Select(i => new TestItem { Name = $"Item {i}" }).ToArray();
        await Seed(items.Cast<object>().ToArray());
        var ids = items.Select(x => (object)x.TestItemId).Append(Guid.NewGuid()).ToArray();
        var response = await Repository.Find("TestItem", ids, newDataContext: true,
            fields: ["TestItemId", "Name"], updateFieldPrefixes: true);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        var returnedIds = response.Data!.results.Select(x => (Guid)Row(x)["TestItemId"]!).Order().ToArray();
        Assert.Equal(items.Select(x => x.TestItemId).Order().ToArray(), returnedIds);
    }
}
