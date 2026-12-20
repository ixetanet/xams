using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Contexts;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;
using static Xams.Core.Tests.Aggregate.AggregateRunner;

namespace Xams.Core.Tests.Aggregate;

/// <summary>
/// AggregateUpdater.Table rules: the fields the client may write to a table, and OnCreate hooks that fill in the rest.
/// </summary>
[Collection(FrameworkTestCollection.Name)]
public sealed class AggregateTableRulesTests : FrameworkTestBase
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly AggregateRunner _run;

    public AggregateTableRulesTests()
    {
        _run = new AggregateRunner(CreateService, UserId);
    }

    // TestItem → child (one-to-many)
    private static ServiceQuery Items(Func<ServiceQuery, ServiceQuery>? filter = null)
    {
        var query = new ServiceQuery("*").Top(1000).From(nameof(TestItem))
            .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["*"])
            .Denormalize();
        return filter?.Invoke(query) ?? query;
    }

    private static ServiceQuery ChildrenOf(Guid itemId) =>
        new ServiceQuery("*").Top(1000).From(nameof(TestChild)).Where("TestItemId", "==", itemId);

    private static ServiceQuery GrandchildrenOf(Guid childId) =>
        new ServiceQuery("*").Top(1000).From(nameof(TestGrandchild)).Where("TestChildId", "==", childId);

    // Child C of item A, moved by the client into item B's array
    private async Task<(TestItem A, TestItem B, TestChild Child, JsonArray Rows)> SeedMovedChild()
    {
        var a = new TestItem { Name = "A" };
        var b = new TestItem { Name = "B" };
        var child = new TestChild { Name = "C", TestItemId = a.TestItemId };
        await Seed(a, b, child);
        var rows = await _run.Load(Items());
        var fromA = Find(rows, nameof(TestItem.TestItemId), a.TestItemId)["child"]!.AsArray();
        var moved = fromA[0]!.DeepClone();
        fromA.Clear();
        Find(rows, nameof(TestItem.TestItemId), b.TestItemId)["child"]!.AsArray().Add(moved);
        return (a, b, child, rows);
    }

    // The client may write Name and pick the category on create. Note and Score come from the category.
    private static AggregateTableRules<TestItem> ItemRules(AggregateTableRules<TestItem> rules,
        ActionServiceContext context) => rules
        .Editable(x => x.Name)
        .CreateOnly(x => x.TestCategoryId)
        .OnCreate(async (items, ctx) =>
        {
            var ids = items.Where(x => x.TestCategoryId != null).Select(x => x.TestCategoryId!.Value).Distinct().ToList();
            var categories = await context.GetDbContext<TestDbContext>().TestCategories.AsNoTracking()
                .Where(x => ids.Contains(x.TestCategoryId))
                .ToDictionaryAsync(x => x.TestCategoryId);

            foreach (var item in items)
            {
                if (item.TestCategoryId is not { } id || !categories.TryGetValue(id, out var category))
                {
                    ctx.Reject(item, nameof(TestItem.TestCategoryId), "The category doesn't exist.");
                    continue;
                }

                item.Note = $"From {category.Name}";
                item.Score = category.Name.Length;
            }
        });

    private async Task<AggregateUpdateException> SaveFails(Func<ActionServiceContext, AggregateUpdater> build) =>
        await Assert.ThrowsAsync<AggregateUpdateException>(() => _run.Save(build));

    [Fact]
    public async Task Create_TakesOnlyTheFieldsTheClientMayWrite_AndTheHookFillsTheRest()
    {
        var category = new TestCategory { Name = "Gold" };
        await Seed(category);
        var rows = new JsonArray(new JsonObject
        {
            ["Name"] = "New",
            ["TestCategoryId"] = category.TestCategoryId.ToString(),
            ["Note"] = "From the client",
            ["Score"] = 99,
            ["Amount"] = 5
        });

        await _run.Run(async context =>
        {
            var updater = new AggregateUpdater(context).Collection(Items(), Json(rows))
                .Table<TestItem>(t => ItemRules(t, context));
            var changes = await updater.DiffAsync();
            // The hook runs inside DiffAsync, so the change set already holds its values
            Assert.Equal("From Gold", changes.Created<TestItem>().Single().Note);
            return await updater.SaveAsync();
        });

        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("New", (Guid?)category.TestCategoryId, "From Gold", 4, 0m),
            (saved.Name, saved.TestCategoryId, saved.Note, saved.Score, saved.Amount));
    }

    [Fact]
    public async Task Update_WritesOnlyEditableFields_AndDeletesAsUsual()
    {
        var first = new TestCategory { Name = "First" };
        var second = new TestCategory { Name = "Second" };
        var kept = new TestItem { Name = "Old", Note = "From First", Score = 5, TestCategoryId = first.TestCategoryId };
        var removed = new TestItem { Name = "Removed" };
        await Seed(first, second, kept, removed);
        var rows = await _run.Load(Items());
        var row = Find(rows, nameof(TestItem.TestItemId), kept.TestItemId);
        row["Name"] = "Renamed";
        row["Note"] = "From the client";
        row["Score"] = 50;
        row["TestCategoryId"] = second.TestCategoryId.ToString();
        rows.Remove(Find(rows, nameof(TestItem.TestItemId), removed.TestItemId));
        var hookCalls = 0;

        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows))
            .Table<TestItem>(t => ItemRules(t, context).OnCreate((_, _) =>
            {
                hookCalls++;
                return Task.CompletedTask;
            })));

        Assert.Equal(["Name"], Assert.Single(changes.Updates).Changes.Keys);
        Assert.Equal(removed.TestItemId, Assert.Single(changes.Deletes).Id);
        Assert.Equal(0, hookCalls);
        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("Renamed", "From First", 5, (Guid?)first.TestCategoryId),
            (saved.Name, saved.Note, saved.Score, saved.TestCategoryId));
    }

    // The client sends names, but Editable() lists no fields, so the hook sees the constructor's default instead
    [Fact]
    public async Task Rules_ApplyInEverySectionAndJoin_AndTheHookGetsEveryNewRecordInOneCall()
    {
        var first = new TestItem { Name = "First" };
        var second = new TestItem { Name = "Second" };
        await Seed(first, second);
        ServiceQuery FirstItem() => Items(q => q.Where("TestItemId", "==", first.TestItemId));
        var item = (await _run.Load(FirstItem()))[0]!.AsObject();
        item["child"]!.AsArray().Add(new JsonObject { ["Name"] = "From the client" });
        var children = new JsonArray(new JsonObject { ["Name"] = "From the client" });
        var calls = new List<string[]>();

        await _run.Save(context => new AggregateUpdater(context)
            .Record(FirstItem(), Json(item))
            .Collection(ChildrenOf(second.TestItemId), Json(children))
            .Table<TestChild>(t => t
                .Editable()
                .OnCreate((records, _) =>
                {
                    calls.Add(records.Select(x => x.Name).ToArray());
                    foreach (var record in records)
                    {
                        record.Name = record.TestItemId == first.TestItemId ? "Under the join" : "At the root";
                    }

                    return Task.CompletedTask;
                })));

        Assert.Equal(["Child", "Child"], Assert.Single(calls));
        await using var reader = CreateReader();
        var saved = await reader.TestChildren.ToDictionaryAsync(x => x.Name, x => x.TestItemId);
        Assert.Equal((first.TestItemId, second.TestItemId), (saved["Under the join"], saved["At the root"]));
    }

    // The child section comes first and the rules are declared child first, but TestChild has a foreign key to
    // TestItem, so the item's hook runs first and the child's hook finds the new item through Created
    [Fact]
    public async Task Hooks_RunPrincipalTablesFirst_AndSeeNewParents()
    {
        var itemId = Guid.NewGuid();
        var order = new List<string>();

        await _run.Save(context => new AggregateUpdater(context)
            .Collection(ChildrenOf(itemId), Json(new JsonArray(new JsonObject { ["Name"] = "Child" })))
            .Record(Items(q => q.Where("TestItemId", "==", itemId)), Json(new JsonObject { ["Name"] = "Parent" }))
            .Table<TestChild>(t => t.OnCreate((children, ctx) =>
            {
                order.Add(nameof(TestChild));
                var parent = ctx.Created<TestItem>().Single(x => x.TestItemId == children[0].TestItemId);
                children[0].Name = parent.Note!;
                return Task.CompletedTask;
            }))
            .Table<TestItem>(t => t.OnCreate((items, _) =>
            {
                order.Add(nameof(TestItem));
                items[0].Note = "Filled by the item's hook";
                return Task.CompletedTask;
            })));

        Assert.Equal([nameof(TestItem), nameof(TestChild)], order);
        await using var reader = CreateReader();
        var child = await reader.TestChildren.SingleAsync();
        Assert.Equal((itemId, "Filled by the item's hook"), (child.TestItemId, child.Name));
    }

    [Fact]
    public async Task Rejections_FailTheSaveTogether_AfterEveryHookRuns_AndNothingIsWritten()
    {
        var category = new TestCategory { Name = "Gold" };
        await Seed(category);
        var rows = new JsonArray(
            new JsonObject
            {
                ["Name"] = "Valid",
                ["TestCategoryId"] = category.TestCategoryId.ToString(),
                ["child"] = new JsonArray(new JsonObject { ["Name"] = "Child" })
            },
            new JsonObject { ["Name"] = "Unknown category", ["TestCategoryId"] = Guid.NewGuid().ToString() },
            new JsonObject { ["Name"] = "No category" });
        var childHookRan = false;

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Items(), Json(rows))
            .Table<TestItem>(t => ItemRules(t, context))
            .Table<TestChild>(t => t.OnCreate((_, _) =>
            {
                childHookRan = true;
                return Task.CompletedTask;
            })));

        Assert.True(childHookRan);
        Assert.Equal(2, error.Errors.Count);
        Assert.Equal(2, error.Errors.Select(x => x.Id).Distinct().Count());
        Assert.All(error.Errors, x =>
        {
            Assert.Equal((AggregateErrorKind.Invalid, nameof(TestItem), nameof(TestItem.TestCategoryId)),
                (x.Kind, x.TableName, x.Field));
            Assert.Equal($"TestItem {x.Id}: The category doesn't exist.", x.Message);
        });
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
        Assert.Empty(await reader.TestChildren.ToListAsync());
    }

    [Fact]
    public async Task HookThatChangesAKeyOrParentLink_IsSetupError()
    {
        await Seed(new TestItem { Name = "Parent" });
        var rows = await _run.Load(Items());
        rows[0]!["child"]!.AsArray().Add(new JsonObject { ["Name"] = "New" });

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Items(), Json(rows))
            .Table<TestChild>(t => t.OnCreate((children, _) =>
            {
                children[0].TestChildId = Guid.NewGuid();
                children[0].TestItemId = Guid.NewGuid();
                return Task.CompletedTask;
            })));

        Assert.Equal([nameof(TestChild.TestChildId), nameof(TestChild.TestItemId)], error.Errors.Select(x => x.Field));
        Assert.All(error.Errors, x => Assert.Equal(AggregateErrorKind.Setup, x.Kind));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestChildren.ToListAsync());
    }

    // A hook can reach another table's new records through Created, whether or not that table has hooks of its own
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HookThatChangesAnotherTablesKey_IsSetupError(bool categoryHasAHook)
    {
        var categoryId = Guid.NewGuid();

        var error = await SaveFails(context =>
        {
            var updater = new AggregateUpdater(context)
                .Collection(new ServiceQuery("*").Top(1000).From(nameof(TestCategory)), Json(new JsonArray(
                    new JsonObject { ["TestCategoryId"] = categoryId.ToString(), ["Name"] = "New" })))
                .Collection(Items(), Json(new JsonArray(new JsonObject { ["Name"] = "Item" })))
                .Table<TestItem>(t => t.OnCreate((_, ctx) =>
                {
                    ctx.Created<TestCategory>().Single().TestCategoryId = Guid.NewGuid();
                    return Task.CompletedTask;
                }));
            if (categoryHasAHook)
            {
                updater.Table<TestCategory>(t => t.OnCreate((_, _) => Task.CompletedTask));
            }

            return updater;
        });

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Setup, nameof(TestCategory), (Guid?)categoryId, nameof(TestCategory.TestCategoryId)),
            (problem.Kind, problem.TableName, problem.Id, problem.Field));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestCategories.ToListAsync());
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    // The same new child is sent as a root record and nested under A. The link the nesting gives it is checked
    // whichever section comes first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedCreate_KeepsItsParentLinkCheck_WhicheverSectionComesFirst(bool rootFirst)
    {
        var a = new TestItem { Name = "A" };
        var b = new TestItem { Name = "B" };
        await Seed(a, b);
        var childId = Guid.NewGuid();
        var allChildren = new ServiceQuery("*").Top(1000).From(nameof(TestChild));
        var asRoot = new JsonArray(new JsonObject
        {
            ["TestChildId"] = childId.ToString(), ["Name"] = "Child", ["TestItemId"] = a.TestItemId.ToString()
        });
        ServiceQuery ItemA() => Items(q => q.Where("TestItemId", "==", a.TestItemId));
        var record = (await _run.Load(ItemA()))[0]!.AsObject();
        record["child"]!.AsArray().Add(new JsonObject { ["TestChildId"] = childId.ToString(), ["Name"] = "Child" });

        var error = await SaveFails(context =>
        {
            var updater = new AggregateUpdater(context);
            if (rootFirst)
            {
                updater.Collection(allChildren, Json(asRoot)).Record(ItemA(), Json(record));
            }
            else
            {
                updater.Record(ItemA(), Json(record)).Collection(allChildren, Json(asRoot));
            }

            return updater.Table<TestChild>(t => t.OnCreate((children, _) =>
            {
                children[0].TestItemId = b.TestItemId;
                return Task.CompletedTask;
            }));
        });

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Setup, nameof(TestChild.TestItemId)), (problem.Kind, problem.Field));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestChildren.ToListAsync());
    }

    // TestGrandchild → TestChild → TestItem. Only the grandchild and the item have hooks and the grandchild section
    // comes first, yet the grandchild's hook runs after the item's.
    [Fact]
    public async Task Hooks_RunAfterTablesTheyDependOnThroughTablesWithoutHooks()
    {
        var itemId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        await _run.Save(context => new AggregateUpdater(context)
            .Collection(GrandchildrenOf(childId), Json(new JsonArray(new JsonObject { ["Name"] = "Grandchild" })))
            .Collection(ChildrenOf(itemId), Json(new JsonArray(new JsonObject
            {
                ["TestChildId"] = childId.ToString(), ["Name"] = "Child"
            })))
            .Record(new ServiceQuery("*").Top(1000).From(nameof(TestItem)).Where("TestItemId", "==", itemId),
                Json(new JsonObject { ["Name"] = "Item" }))
            .Table<TestGrandchild>(t => t.OnCreate((grandchildren, ctx) =>
            {
                var child = ctx.Created<TestChild>().Single(x => x.TestChildId == grandchildren[0].TestChildId);
                var item = ctx.Created<TestItem>().Single(x => x.TestItemId == child.TestItemId);
                grandchildren[0].Name = item.Note ?? "Not filled yet";
                return Task.CompletedTask;
            }))
            .Table<TestItem>(t => t.OnCreate((items, _) =>
            {
                items[0].Note = "Filled by the item's hook";
                return Task.CompletedTask;
            })));

        await using var reader = CreateReader();
        Assert.Equal("Filled by the item's hook", (await reader.TestGrandchildren.SingleAsync()).Name);
    }

    // A move writes the child's link to its parent, which these rules don't let the client change
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovingAChild_WhoseLinkTheRulesLock_IsInvalid_AndNothingChanges(bool createOnlyLink)
    {
        var (a, _, child, rows) = await SeedMovedChild();

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Items(), Json(rows))
            .Table<TestChild>(t =>
            {
                t.Editable(x => x.Name);
                if (createOnlyLink)
                {
                    t.CreateOnly(x => x.TestItemId);
                }
            }));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Invalid, (Guid?)child.TestChildId, nameof(TestChild.TestItemId)),
            (problem.Kind, problem.Id, problem.Field));
        await using var reader = CreateReader();
        Assert.Equal(a.TestItemId, (await reader.TestChildren.SingleAsync()).TestItemId);
    }

    [Fact]
    public async Task MovingAChild_WhoseLinkIsEditable_IsSaved()
    {
        var (_, b, _, rows) = await SeedMovedChild();

        await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows))
            .Table<TestChild>(t => t.Editable(x => x.Name, x => x.TestItemId)));

        await using var reader = CreateReader();
        Assert.Equal(b.TestItemId, (await reader.TestChildren.SingleAsync()).TestItemId);
    }

    [Fact]
    public async Task HookValues_AreCheckedAgainstTheQuerysFilters()
    {
        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(Items(q => q.Where("Note", "==", "scoped")), Json(new JsonArray(new JsonObject { ["Name"] = "New" })))
            .Table<TestItem>(t => t.OnCreate((items, _) =>
            {
                items[0].Note = "elsewhere";
                return Task.CompletedTask;
            })));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.OutOfScope, nameof(TestItem.Note)), (problem.Kind, problem.Field));
    }

    [Fact]
    public async Task OnlyAHook_LeavesTheClientsFieldsAsTheyAre()
    {
        var rows = new JsonArray(new JsonObject { ["Name"] = "New", ["Note"] = "From the client" });

        await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows))
            .Table<TestItem>(t => t.OnCreate((items, _) =>
            {
                items[0].Score = 7;
                return Task.CompletedTask;
            })));

        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("New", "From the client", 7), (saved.Name, saved.Note, saved.Score));
    }

    [Fact]
    public async Task RulesThatCantApply_AreSetupErrors()
    {
        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(new ServiceQuery("*").Top(1000).From(nameof(TestTrackedRecord)), Json(new JsonArray()))
            .Table<TestTrackedRecord>(t => t
                .Editable(x => x.CreatedDate, x => x.Name)
                .CreateOnly(x => x.Name))
            // The cache maps every entity's base class to a table, so object would otherwise find one
            .Table<object>(t => t.OnCreate((_, _) => Task.CompletedTask)));

        Assert.All(error.Errors, x => Assert.Equal(AggregateErrorKind.Setup, x.Kind));
        Assert.Equal([nameof(TestTrackedRecord.CreatedDate), nameof(TestTrackedRecord.Name), null],
            error.Errors.Select(x => x.Field));
        Assert.Contains("Object", error.Errors[2].Message);
    }

    [Fact]
    public async Task FieldThatIsNotAProperty_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _run.Save(context => new AggregateUpdater(context)
            .Collection(Items(), Json(new JsonArray()))
            .Table<TestItem>(t => t.Editable(x => x.Name.Length))));
    }
}
