using Microsoft.EntityFrameworkCore;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class DependencyTests : FrameworkTestBase
{
    private async Task<(TestItem parent, TestChild child, TestGrandchild grandchild, TestItem other)> SeedGraph()
    {
        var parent = new TestItem { Name = "Root" };
        var other = new TestItem { Name = "Unrelated" };
        await Seed(parent, other);
        var child = new TestChild { TestItemId = parent.TestItemId };
        await Seed(child, new TestChild { TestItemId = other.TestItemId, Name = "Unrelated child" });
        var grandchild = new TestGrandchild { TestChildId = child.TestChildId };
        await Seed(grandchild);
        return (parent, child, grandchild, other);
    }

    private Task<System.Collections.Concurrent.ConcurrentDictionary<object, DependencyFinder.RecordInfo>> Traverse(Guid id, bool entities = false) =>
        DependencyFinder.GetPostOrderTraversal(new()
        {
            Id = id, Dependencies = DependencyFinder.GetDependencies(typeof(TestItem), Db),
            DbContextFactory = () => Repository.CreateNewDbContext<TestDbContext>(), ReturnEntity = entities
        });

    [Fact]
    public async Task RequiredForeignKeys_FormNestedDependencyGraph()
    {
        await SeedGraph();
        var graph = DependencyFinder.GetDependencies(typeof(TestItem), Db);
        var child = Assert.Single(graph);
        Assert.Equal(typeof(TestChild), child.Type);
        Assert.Equal("TestItemId", child.PropertyName);
        Assert.False(child.IsNullable);
        var grandchild = Assert.Single(child.Dependencies!);
        Assert.Equal(typeof(TestGrandchild), grandchild.Type);
        Assert.Same(child, grandchild.Parent);
        Assert.Equal(1, DependencyFinder.GetMaxDepth(graph));
    }

    [Fact]
    public async Task NullableForeignKeys_StopRecursiveDependencyExpansion()
    {
        var category = new TestCategory();
        await Seed(category, new TestItem { TestCategoryId = category.TestCategoryId });
        var graph = DependencyFinder.GetDependencies(typeof(TestCategory), Db);
        Assert.Equal(2, graph.Count);
        Assert.All(graph, dependency =>
        {
            Assert.True(dependency.IsNullable);
            Assert.Null(dependency.Dependencies);
        });
    }

    [Fact]
    public async Task Traversal_FindsChildrenAndGrandchildrenAtCorrectDepth()
    {
        var (parent, child, grandchild, _) = await SeedGraph();
        var result = await Traverse(parent.TestItemId);
        Assert.Equal(2, result.Count);
        Assert.Equal(0, result[child.TestChildId].Depth);
        Assert.Equal(1, result[grandchild.TestGrandchildId].Depth);
        Assert.Equal(1, result[child.TestChildId].Count);
    }

    [Fact]
    public async Task Traversal_DoesNotIncludeAnotherParentsDescendants()
    {
        var (_, child, grandchild, other) = await SeedGraph();
        var result = await Traverse(other.TestItemId);
        Assert.Single(result);
        Assert.DoesNotContain(child.TestChildId, result.Keys);
        Assert.DoesNotContain(grandchild.TestGrandchildId, result.Keys);
    }

    [Fact]
    public async Task Traversal_CanReturnPersistedEntitiesForDeleteHooks()
    {
        var (parent, child, grandchild, _) = await SeedGraph();
        var result = await Traverse(parent.TestItemId, entities: true);
        var returnedChild = Assert.IsType<TestChild>((object)result[child.TestChildId].Entity);
        var returnedGrandchild = Assert.IsType<TestGrandchild>((object)result[grandchild.TestGrandchildId].Entity);
        Assert.Equal(parent.TestItemId, returnedChild.TestItemId);
        Assert.Equal(child.TestChildId, returnedGrandchild.TestChildId);
    }

    [Fact]
    public async Task ParentDelete_CascadesRequiredDescendantsAndPreservesOtherBranch()
    {
        var (parent, _, _, other) = await SeedGraph();
        var response = await Repository.Delete(parent, preventSave: false);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Equal(other.TestItemId, (await reader.TestItems.SingleAsync()).TestItemId);
        Assert.Equal(other.TestItemId, (await reader.TestChildren.SingleAsync()).TestItemId);
        Assert.Empty(await reader.TestGrandchildren.ToListAsync());
    }
}
