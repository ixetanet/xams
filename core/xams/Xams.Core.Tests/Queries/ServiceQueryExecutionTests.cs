using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ServiceQueryExecutionTests : FrameworkTestBase
{
    private static ServiceQuery Items() => new ServiceQuery("Name").From("TestItem").OrderBy("Score");

    [Fact]
    public async Task OrAfterGroupedAnd_PreservesExistingConjunction()
    {
        await SeedItems();
        var query = Items().Where("Active", "==", true)
            .And(ServiceQuery.Exp("Score", ">", 10)).Or("Name", "==", "Bravo");
        Assert.Equal(["Bravo", "Alpine"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task GroupedOrAfterGroupedAnd_PreservesBothBranches()
    {
        await SeedItems();
        var query = Items().Where("Active", "==", true).And(ServiceQuery.Exp("Score", ">", 10))
            .Or(ServiceQuery.Exp("Active", "==", false).And("Score", "<", 30));
        Assert.Equal(["Bravo", "Alpine"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task MultipleWhereCalls_CombineWithAnd()
    {
        await SeedItems();
        var query = Items().Where("Active", "==", true).Where("Score", ">", 10);
        Assert.Equal(["Alpine"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task OrThenAnd_GroupsAndWithRightHandOperand()
    {
        await SeedItems();
        var query = Items().Where("Name", "==", "Alpha").Or("Active", "==", false).And("Score", ">", 20);
        Assert.Equal(["Alpha", "Delta"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task OrWithGroupedExpression_ReturnsEitherBranch()
    {
        await SeedItems();
        var query = Items().Where("Name", "==", "Alpha")
            .Or(ServiceQuery.Exp("Active", "==", false).And("Score", ">", 20));
        Assert.Equal(["Alpha", "Delta"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task AndWithGroupedOr_RequiresOuterCondition()
    {
        await SeedItems();
        var query = Items().Where("Score", ">", 10)
            .And(ServiceQuery.Exp("Name", "==", "Alpha").Or("Name", "==", "Alpine"));
        Assert.Equal(["Alpine"], Names(await Read(query.ToReadInput())));
    }

    [Fact]
    public async Task TopAndPage_ReturnCorrectWindowAndTotals()
    {
        await SeedItems();
        var output = await Read(Items().Top(2).Page(2).ToReadInput());
        Assert.Equal(["Alpine", "Delta"], Names(output));
        Assert.Equal(4, output.totalResults);
        Assert.Equal(2, output.pages);
    }

    [Fact]
    public async Task LeftJoin_ProjectsAliasAndPreservesUnmatchedRoot()
    {
        await SeedItems();
        var query = Items().LeftJoin("TestItem.TestCategoryId", "TestCategory.TestCategoryId", "category", ["Name"]);
        var output = await Read(query.ToReadInput());
        Assert.Equal(4, output.results.Count);
        Assert.Equal("First", Row(output.results[0])["category.Name"]);
        Assert.Null(Row(output.results[3])["category.Name"]);
    }

    [Fact]
    public async Task Except_ExecutesBuiltSubquery()
    {
        await SeedItems();
        var excluded = new ServiceQuery("TestItemId").From("TestItem").Where("Score", "<=", 20);
        Assert.Equal(["Alpine", "Delta"], Names(await Read(Items().Except("TestItemId", excluded).ToReadInput())));
    }

    [Fact]
    public async Task Distinct_CountsUniqueSelectedValues()
    {
        await SeedItems();
        var query = new ServiceQuery("Active").From("TestItem").OrderBy("Active").Distinct();
        var output = await Read(query.ToReadInput());
        Assert.Equal(2, output.totalResults);
        Assert.Equal(new[] { false, true }, output.results.Select(row => (bool)Row(row)["Active"]!));
    }

    [Fact]
    public async Task Denormalize_GroupsRelatedRowsUnderTheirParent()
    {
        var items = await SeedItems();
        var query = new ServiceQuery("Name").From("TestCategory")
            .LeftJoin("TestCategory.TestCategoryId", "TestItem.TestCategoryId", "items", ["Name"])
            .OrderBy("Name").Denormalize();
        var output = await Read(query.ToReadInput());
        Assert.Equal(["First", "Second"], Names(output));
        var children = Assert.IsAssignableFrom<IEnumerable<object>>(Row(output.results[0])["items"]);
        Assert.Equal(new[] { items[0].Name, items[1].Name }.Order(), children.Select(x => (string)Row(x)["Name"]!).Order());
        Assert.DoesNotContain("TestCategoryId", Row(output.results[0]).Keys);
    }

    [Fact]
    public async Task DefaultFields_UseWildcardWhileRespectingHiddenFields()
    {
        await SeedItems();
        var output = await Read(new ServiceQuery().From("TestItem").ToReadInput());
        Assert.Equal(4, output.results.Count);
        Assert.All(output.results, row =>
        {
            Assert.Contains("TestItemId", Row(row).Keys);
            Assert.DoesNotContain("Secret", Row(row).Keys);
            Assert.DoesNotContain("SearchToken", Row(row).Keys);
        });
    }
}
