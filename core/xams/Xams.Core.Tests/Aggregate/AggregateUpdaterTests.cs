using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;
using Xunit.Abstractions;
using static Xams.Core.Tests.Aggregate.AggregateRunner;

namespace Xams.Core.Tests.Aggregate;

[Collection(FrameworkTestCollection.Name)]
public sealed class AggregateUpdaterTests : FrameworkTestBase
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly ITestOutputHelper _output;
    private readonly AggregateRunner _run;

    public AggregateUpdaterTests(ITestOutputHelper output)
    {
        _output = output;
        _run = new AggregateRunner(CreateService, UserId);
    }

    // TestItem → child (one-to-many) → grandchild (one-to-many)
    private static ServiceQuery Items(Func<ServiceQuery, ServiceQuery>? filter = null, int top = 1000)
    {
        var query = new ServiceQuery("*").Top(top).From(nameof(TestItem))
            .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["*"])
            .LeftJoin("child.TestChildId", "TestGrandchild.TestChildId", "grandchild", ["*"])
            .OrderBy("Name")
            .Denormalize();
        return filter?.Invoke(query) ?? query;
    }

    // TestItem → category (many-to-one)
    private static ServiceQuery ItemsWithCategory() => new ServiceQuery("*").Top(1000).From(nameof(TestItem))
        .LeftJoin("TestItem.TestCategoryId", "TestCategory.TestCategoryId", "category", ["*"])
        .Denormalize();

    private static ServiceQuery Tracked() => new ServiceQuery("*").Top(1000).From(nameof(TestTrackedRecord));

    // TestTrackedRecord → category (many-to-one) → member (one-to-many): a shared reference with children of its own
    private static ServiceQuery TrackedWithCategoryMembers() => new ServiceQuery("*").Top(1000)
        .From(nameof(TestTrackedRecord))
        .LeftJoin("TestTrackedRecord.TestCategoryId", "TestCategory.TestCategoryId", "category", ["*"])
        .LeftJoin("category.TestCategoryId", "TestItem.TestCategoryId", "member", ["*"])
        .Denormalize();

    // Two tracked records share one category with one member, so the client gets two copies of both
    private async Task<(TestItem Member, JsonArray Rows)> SeedSharedCategoryWithMember()
    {
        var category = new TestCategory { Name = "Shared" };
        var member = new TestItem { Name = "Original", TestCategoryId = category.TestCategoryId };
        await Seed(category, member,
            new TestTrackedRecord { Name = "First", TestCategoryId = category.TestCategoryId },
            new TestTrackedRecord { Name = "Second", TestCategoryId = category.TestCategoryId });
        return (member, await _run.Load(TrackedWithCategoryMembers()));
    }

    private static JsonObject CategoryCopy(JsonNode row) => Children(row.AsObject(), "category")[0]!.AsObject();

    private Task<AggregateChangeSet> SaveSharedCategory(JsonArray rows) => _run.Save(context =>
        new AggregateUpdater(context).Collection(TrackedWithCategoryMembers(), Json(rows), o => o.Writable("category")));

    private static bool IsWrite(string sql)
    {
        var text = sql.TrimStart();
        return text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSelect(string sql) => sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);

    private static JsonArray Children(JsonObject parent, string alias) => parent[alias]!.AsArray();

    private static JsonObject Item(JsonArray rows, Guid id) => Find(rows, nameof(TestItem.TestItemId), id);

    private async Task<AggregateUpdateException> SaveFails(Func<Xams.Core.Contexts.ActionServiceContext, AggregateUpdater> build) =>
        await Assert.ThrowsAsync<AggregateUpdateException>(() => _run.Save(build));

    // ---- No changes and partial updates ----

    [Fact]
    public async Task UnchangedData_WritesNothing()
    {
        var item = new TestItem { Name = "Alpha" };
        var child = new TestChild { TestItemId = item.TestItemId };
        await Seed(item, child, new TestGrandchild { TestChildId = child.TestChildId });
        var rows = await _run.Load(Items());

        using var log = CommandLog.Start();
        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.False(changes.HasChanges);
        Assert.DoesNotContain(log.Commands, IsWrite);
    }

    [Fact]
    public async Task RootFieldChange_UpdatesOnlyThatColumn()
    {
        var item = new TestItem { Name = "Alpha", Note = "keep", Secret = "hidden" };
        await Seed(item);
        var rows = await _run.Load(Items());
        rows[0]!["Name"] = "Renamed";

        using var log = CommandLog.Start();
        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        var update = Assert.Single(changes.Updates);
        Assert.Equal(["Name"], update.Changes.Keys);
        var sql = Assert.Single(log.Commands, IsWrite);
        Assert.StartsWith("UPDATE", sql.TrimStart());
        Assert.Contains("\"Name\"", sql);
        Assert.DoesNotContain("\"Note\"", sql);
        Assert.DoesNotContain("\"Secret\"", sql);
        Assert.True(log.Commands.Count(IsSelect) <= 2, string.Join("\n", log.Commands));

        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("Renamed", "keep", "hidden"), (saved.Name, saved.Note, saved.Secret));
    }

    [Fact]
    public async Task EquivalentValues_AreNotChanges()
    {
        var category = new TestCategory { Name = "Category" };
        var due = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
        var item = new TestItem { Name = "Alpha", Amount = 1.5m, Note = null, DueOn = due, TestCategoryId = category.TestCategoryId };
        await Seed(category, item);
        var rows = await _run.Load(Items());
        var row = rows[0]!;
        row["Amount"] = JsonValue.Create(1.50m);
        row["Note"] = "";
        row["DueOn"] = "2026-01-02T03:04:05.123Z";
        row["TestCategoryId"] = category.TestCategoryId.ToString().ToUpperInvariant();

        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.False(changes.HasChanges);
    }

    [Fact]
    public async Task GuidThatCannotBeRead_IsInvalid_AndNothingIsSaved()
    {
        var category = new TestCategory();
        await Seed(category, new TestItem { Name = "Original", TestCategoryId = category.TestCategoryId });
        var rows = await _run.Load(Items());
        rows[0]!["Name"] = "Changed";
        rows[0]!["TestCategoryId"] = "not-a-guid";

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Invalid, nameof(TestItem.TestCategoryId)), (problem.Kind, problem.Field));
        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("Original", (Guid?)category.TestCategoryId), (saved.Name, saved.TestCategoryId));
    }

    // ---- Child joins ----

    [Fact]
    public async Task NewTree_IsCreatedWithForeignKeysFromTheNesting()
    {
        var rows = new JsonArray(new JsonObject
        {
            ["Name"] = "New item",
            ["child"] = new JsonArray(new JsonObject
            {
                ["Name"] = "New child",
                ["grandchild"] = new JsonArray(new JsonObject { ["Name"] = "New grandchild" })
            })
        });

        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.Equal(3, changes.Creates.Count);
        await using var reader = CreateReader();
        var item = await reader.TestItems.SingleAsync();
        var child = await reader.TestChildren.SingleAsync();
        var grandchild = await reader.TestGrandchildren.SingleAsync();
        Assert.Equal(("New item", "New child", "New grandchild"), (item.Name, child.Name, grandchild.Name));
        Assert.Equal(item.TestItemId, child.TestItemId);
        Assert.Equal(child.TestChildId, grandchild.TestChildId);
    }

    [Fact]
    public async Task ChildArrays_MissingRecordDeletes_EmptyArrayDeletesAll_MissingKeyLeavesAlone()
    {
        var a = new TestItem { Name = "A" };
        var b = new TestItem { Name = "B" };
        var c = new TestItem { Name = "C" };
        var a1 = new TestChild { Name = "a1", TestItemId = a.TestItemId };
        var a2 = new TestChild { Name = "a2", TestItemId = a.TestItemId };
        var b1 = new TestChild { Name = "b1", TestItemId = b.TestItemId };
        var c1 = new TestChild { Name = "c1", TestItemId = c.TestItemId };
        await Seed(a, b, c, a1, a2, b1, c1, new TestGrandchild { TestChildId = a2.TestChildId });
        var rows = await _run.Load(Items());

        var aChildren = Children(Item(rows, a.TestItemId), "child");
        aChildren.Remove(aChildren.Single(x => (string?)x!["Name"] == "a2"));
        Item(rows, b.TestItemId)["child"] = new JsonArray();
        Item(rows, c.TestItemId).Remove("child");

        await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        await using var reader = CreateReader();
        Assert.Equal(["a1", "c1"], (await reader.TestChildren.Select(x => x.Name).ToListAsync()).Order());
        Assert.Empty(await reader.TestGrandchildren.ToListAsync());
        Assert.Equal(3, await reader.TestItems.CountAsync());
    }

    [Fact]
    public async Task MissingRoot_DeletesItsWholeTreeChildrenFirst()
    {
        var a = new TestItem { Name = "A" };
        var b = new TestItem { Name = "B" };
        var child = new TestChild { TestItemId = a.TestItemId };
        var grandchild = new TestGrandchild { TestChildId = child.TestChildId };
        await Seed(a, b, child, grandchild);
        var rows = await _run.Load(Items());
        rows.Remove(Item(rows, a.TestItemId));

        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.Equal([nameof(TestGrandchild), nameof(TestChild), nameof(TestItem)],
            changes.Deletes.Select(x => x.TableName));
        await using var reader = CreateReader();
        Assert.Equal(["B"], await reader.TestItems.Select(x => x.Name).ToListAsync());
        Assert.Empty(await reader.TestChildren.ToListAsync());
    }

    [Fact]
    public async Task ChildMovedUnderAnotherParent_IsReparented()
    {
        var a = new TestItem { Name = "A" };
        var b = new TestItem { Name = "B" };
        var child = new TestChild { Name = "Mover", TestItemId = a.TestItemId };
        await Seed(a, b, child, new TestGrandchild { TestChildId = child.TestChildId });
        var rows = await _run.Load(Items());

        var moving = Children(Item(rows, a.TestItemId), "child")[0]!;
        Children(Item(rows, a.TestItemId), "child").Remove(moving);
        Children(Item(rows, b.TestItemId), "child").Add(moving);

        var changes = await _run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.Empty(changes.Deletes);
        var update = Assert.Single(changes.Updates);
        Assert.Equal(b.TestItemId, update.Changes[nameof(TestChild.TestItemId)].New);
        await using var reader = CreateReader();
        Assert.Equal(b.TestItemId, (await reader.TestChildren.SingleAsync()).TestItemId);
        Assert.Single(await reader.TestGrandchildren.ToListAsync());
    }

    [Fact]
    public async Task ChildSubmittedTwice_IsInvalid()
    {
        var a = new TestItem { Name = "A" };
        var b = new TestItem { Name = "B" };
        await Seed(a, b, new TestChild { TestItemId = a.TestItemId });
        var rows = await _run.Load(Items());
        var copy = Children(Item(rows, a.TestItemId), "child")[0]!.DeepClone();
        Children(Item(rows, b.TestItemId), "child").Add(copy);

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Invalid && x.TableName == nameof(TestChild));
    }

    // ---- Scope ----

    [Fact]
    public async Task RowsOutsideTheQuery_AreNotDeleted()
    {
        await Seed(new TestItem { Name = "Low", Score = 10 }, new TestItem { Name = "High", Score = 20 });
        ServiceQuery Query() => Items(q => q.Where("Score", ">", 15));

        await _run.Save(context => new AggregateUpdater(context).Collection(Query(), Json(new JsonArray())));

        await using var reader = CreateReader();
        Assert.Equal(["Low"], await reader.TestItems.Select(x => x.Name).ToListAsync());
    }

    [Fact]
    public async Task ChildrenOutsideAJoinFilter_AreNotDeleted()
    {
        var item = new TestItem { Name = "A" };
        await Seed(item, new TestChild { Name = "Visible", TestItemId = item.TestItemId },
            new TestChild { Name = "Hidden", TestItemId = item.TestItemId });
        ServiceQuery Query() => Items(q => q.Where("child.Name", "!=", "Hidden"));
        var rows = await _run.Load(Query());
        rows[0]!["child"] = new JsonArray();

        await _run.Save(context => new AggregateUpdater(context).Collection(Query(), Json(rows)));

        await using var reader = CreateReader();
        Assert.Equal(["Hidden"], await reader.TestChildren.Select(x => x.Name).ToListAsync());
    }

    [Fact]
    public async Task ExistingRowOutsideTheQuery_IsRejectedAndNothingIsWritten()
    {
        var low = new TestItem { Name = "Low", Score = 10 };
        await Seed(low, new TestItem { Name = "High", Score = 20 });
        var rows = new JsonArray(new JsonObject { ["TestItemId"] = low.TestItemId.ToString(), ["Name"] = "Hijacked" });

        var error = await SaveFails(context =>
            new AggregateUpdater(context).Collection(Items(q => q.Where("Score", ">", 15)), Json(rows)));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.OutOfScope, (Guid?)low.TestItemId), (problem.Kind, problem.Id));
        await using var reader = CreateReader();
        Assert.Equal(["High", "Low"], (await reader.TestItems.Select(x => x.Name).ToListAsync()).Order());
    }

    [Fact]
    public async Task NewRootRecord_GetsTheQuerysEqualityFilterValues()
    {
        var category = new TestCategory { Name = "Scope" };
        await Seed(category);
        var rows = new JsonArray(new JsonObject { ["Name"] = "Stamped" });

        await _run.Save(context => new AggregateUpdater(context)
            .Collection(Items(q => q.Where("TestCategoryId", "==", category.TestCategoryId)), Json(rows)));

        await using var reader = CreateReader();
        Assert.Equal(category.TestCategoryId, (await reader.TestItems.SingleAsync()).TestCategoryId);
    }

    [Fact]
    public async Task NullEqualityFilter_KeepsUpdatesAndCreatesInScope()
    {
        var category = new TestCategory();
        await Seed(category, new TestItem { Name = "Uncategorized" });
        ServiceQuery Uncategorized() => Items(q => q.Where(nameof(TestItem.TestCategoryId), "==", null));
        var rows = await _run.Load(Uncategorized());
        rows[0]!["TestCategoryId"] = category.TestCategoryId.ToString();
        rows.Add(new JsonObject { ["Name"] = "New", ["TestCategoryId"] = category.TestCategoryId.ToString() });

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Uncategorized(), Json(rows)));

        Assert.Equal(2, error.Errors.Count);
        Assert.All(error.Errors, x =>
            Assert.Equal((AggregateErrorKind.OutOfScope, nameof(TestItem.TestCategoryId)), (x.Kind, x.Field)));
        await using var reader = CreateReader();
        Assert.Null((await reader.TestItems.SingleAsync()).TestCategoryId);
    }

    // Create defaults mirror the pipeline, which always makes a new record active
    [Fact]
    public async Task CreateDefault_ThatTheQueryFiltersOut_IsOutOfScope()
    {
        ServiceQuery Inactive() => Tracked().Where(nameof(TestTrackedRecord.IsActive), "==", false);

        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(Inactive(), Json(new JsonArray(new JsonObject { ["Name"] = "New" }))));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.OutOfScope, nameof(TestTrackedRecord.IsActive)), (problem.Kind, problem.Field));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestTrackedRecords.ToListAsync());
    }

    [Fact]
    public async Task TruncatingQuery_IsRejected()
    {
        await Seed(new TestItem { Name = "A" }, new TestItem { Name = "B" }, new TestItem { Name = "C" });

        var error = await SaveFails(context =>
            new AggregateUpdater(context).Collection(Items(top: 2), Json(new JsonArray())));

        var problem = Assert.Single(error.Errors);
        Assert.Equal(AggregateErrorKind.Setup, problem.Kind);
        Assert.Contains("Top", problem.Message);
        await using var reader = CreateReader();
        Assert.Equal(3, await reader.TestItems.CountAsync());
    }

    // ---- Reference joins ----

    [Fact]
    public async Task ReferenceJoin_IsReadOnlyByDefault()
    {
        var category = new TestCategory { Name = "Original" };
        await Seed(category, new TestItem { Name = "A", TestCategoryId = category.TestCategoryId });
        var rows = await _run.Load(ItemsWithCategory());
        Children(rows[0]!.AsObject(), "category")[0]!["Name"] = "Edited";

        var changes = await _run.Save(context =>
            new AggregateUpdater(context).Collection(ItemsWithCategory(), Json(rows)));

        Assert.False(changes.HasChanges);
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestCategories.SingleAsync()).Name);
    }

    [Fact]
    public async Task WritableReferenceJoin_UpdatesAndCreatesInlineButNeverDeletes()
    {
        var shared = new TestCategory { Name = "Shared" };
        var a = new TestItem { Name = "A", TestCategoryId = shared.TestCategoryId };
        var b = new TestItem { Name = "B" };
        var c = new TestItem { Name = "C", TestCategoryId = shared.TestCategoryId };
        await Seed(shared, a, b, c);
        var rows = await _run.Load(ItemsWithCategory());

        // A renames the shared category; B points at a new one; C lets go of it
        Children(Item(rows, a.TestItemId), "category")[0]!["Name"] = "Renamed";
        var created = Guid.NewGuid();
        Item(rows, b.TestItemId)["TestCategoryId"] = created.ToString();
        Item(rows, b.TestItemId)["category"] = new JsonArray(new JsonObject
        {
            ["TestCategoryId"] = created.ToString(),
            ["Name"] = "Inline"
        });
        var cRow = Item(rows, c.TestItemId);
        cRow["TestCategoryId"] = null;
        cRow["category"] = new JsonArray();

        await _run.Save(context => new AggregateUpdater(context)
            .Collection(ItemsWithCategory(), Json(rows), o => o.Writable("category")));

        await using var reader = CreateReader();
        var categories = await reader.TestCategories.ToDictionaryAsync(x => x.TestCategoryId, x => x.Name);
        Assert.Equal("Renamed", categories[shared.TestCategoryId]);
        Assert.Equal("Inline", categories[created]);
        var items = await reader.TestItems.ToDictionaryAsync(x => x.Name, x => x.TestCategoryId);
        Assert.Equal(((Guid?)shared.TestCategoryId, (Guid?)created, (Guid?)null), (items["A"], items["B"], items["C"]));
    }

    [Fact]
    public async Task WritableReference_ThatDisagreesWithTheForeignKey_IsInvalid()
    {
        var first = new TestCategory { Name = "First" };
        var second = new TestCategory { Name = "Second" };
        var item = new TestItem { Name = "A", TestCategoryId = first.TestCategoryId };
        await Seed(first, second, item);
        var rows = await _run.Load(ItemsWithCategory());
        rows[0]!["TestCategoryId"] = second.TestCategoryId.ToString();

        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(ItemsWithCategory(), Json(rows), o => o.Writable("category")));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Invalid &&
                                          x.Field == nameof(TestItem.TestCategoryId));
    }

    [Fact]
    public async Task SharedReferenceEditedDifferently_IsConflict()
    {
        var shared = new TestCategory { Name = "Shared" };
        var a = new TestItem { Name = "A", TestCategoryId = shared.TestCategoryId };
        var b = new TestItem { Name = "B", TestCategoryId = shared.TestCategoryId };
        await Seed(shared, a, b);
        var rows = await _run.Load(ItemsWithCategory());
        Children(Item(rows, a.TestItemId), "category")[0]!["Name"] = "One";
        Children(Item(rows, b.TestItemId), "category")[0]!["Name"] = "Two";

        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(ItemsWithCategory(), Json(rows), o => o.Writable("category")));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Conflict && x.Field == "Name");
        await using var reader = CreateReader();
        Assert.Equal("Shared", (await reader.TestCategories.SingleAsync()).Name);
    }

    // The other copy still holds the old name: an edit counts wherever it was made
    [Fact]
    public async Task SharedReference_ChildEditedUnderOneCopy_IsSaved()
    {
        var (member, rows) = await SeedSharedCategoryWithMember();
        Children(CategoryCopy(rows[1]!), "member")[0]!["Name"] = "Changed";

        var changes = await SaveSharedCategory(rows);

        Assert.Equal(member.TestItemId, Assert.Single(changes.Updates).Id);
        await using var reader = CreateReader();
        Assert.Equal("Changed", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task SharedReference_ChildDeletedUnderOneCopyAndKeptUnderAnother_IsInvalid()
    {
        var (member, rows) = await SeedSharedCategoryWithMember();
        Children(CategoryCopy(rows[0]!), "member").Clear();

        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(TrackedWithCategoryMembers(), Json(rows), o => o.Writable("category")));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Invalid, (Guid?)member.TestItemId), (problem.Kind, problem.Id));
        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
    }

    // A copy without the array leaves the children alone, so the copy that sends an empty one decides
    [Fact]
    public async Task SharedReference_ChildRemovedFromEveryArraySent_IsDeleted()
    {
        var (_, rows) = await SeedSharedCategoryWithMember();
        CategoryCopy(rows[0]!).Remove("member");
        Children(CategoryCopy(rows[1]!), "member").Clear();

        await SaveSharedCategory(rows);

        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
        Assert.Equal(2, await reader.TestTrackedRecords.CountAsync());
    }

    // The foreign key is read-only, so the save keeps the stored one, and the nested record must match that
    [Fact]
    public async Task WritableReference_IsComparedWithTheForeignKeyTheSaveLeaves()
    {
        var category = new TestCategory { Name = "Original" };
        await Seed(category, new TestItem { Name = "A", TestCategoryId = category.TestCategoryId });
        var rows = await _run.Load(ItemsWithCategory());
        var other = Guid.NewGuid();
        rows[0]!["TestCategoryId"] = other.ToString();
        rows[0]!["category"] = new JsonArray(new JsonObject
        {
            ["TestCategoryId"] = other.ToString(), ["Name"] = "Would be left unreferenced"
        });

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(ItemsWithCategory(), Json(rows),
            o => o.Writable("category").ReadOnlyFields(nameof(TestItem.TestCategoryId))));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Invalid &&
                                          x.Field == nameof(TestItem.TestCategoryId));
        await using var reader = CreateReader();
        Assert.Equal(category.TestCategoryId, (await reader.TestCategories.SingleAsync()).TestCategoryId);
    }

    // A new child's foreign key comes from the nesting, so a reference back to its parent agrees without it
    [Fact]
    public async Task WritableReference_FromANewChild_UsesTheForeignKeyTheNestingSets()
    {
        var parent = new TestItem { Name = "Parent" };
        await Seed(parent, new TestChild { Name = "Existing", TestItemId = parent.TestItemId });
        ServiceQuery Query() => new ServiceQuery("*").Top(1000).From(nameof(TestItem))
            .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["*"])
            .LeftJoin("child.TestItemId", "TestItem.TestItemId", "parent", ["*"])
            .Denormalize();
        var rows = await _run.Load(Query());
        Children(rows[0]!.AsObject(), "child").Add(new JsonObject
        {
            ["Name"] = "New",
            ["parent"] = new JsonArray(new JsonObject { ["TestItemId"] = parent.TestItemId.ToString() })
        });

        await _run.Save(context => new AggregateUpdater(context).Collection(Query(), Json(rows), o => o.Writable("parent")));

        await using var reader = CreateReader();
        Assert.Equal(2, await reader.TestChildren.CountAsync(x => x.TestItemId == parent.TestItemId));
    }

    [Fact]
    public async Task ManyToMany_AddsAndRemovesJunctionRowsOnly()
    {
        var board = new TestBoard { Name = "Board" };
        var first = new TestTag { Name = "First" };
        var second = new TestTag { Name = "Second" };
        await Seed(board, first, second,
            new TestBoardTag { TestBoardId = board.TestBoardId, TestTagId = first.TestTagId });
        ServiceQuery Boards() => new ServiceQuery("*").Top(1000).From(nameof(TestBoard))
            .LeftJoin("TestBoard.TestBoardId", "TestBoardTag.TestBoardId", "links", ["*"])
            .LeftJoin("links.TestTagId", "TestTag.TestTagId", "tag", ["*"])
            .Denormalize();
        var rows = await _run.Load(Boards());
        rows[0]!["links"] = new JsonArray(new JsonObject { ["TestTagId"] = second.TestTagId.ToString() });

        await _run.Save(context => new AggregateUpdater(context).Collection(Boards(), Json(rows)));

        await using var reader = CreateReader();
        var link = await reader.TestBoardTags.SingleAsync();
        Assert.Equal((board.TestBoardId, second.TestTagId), (link.TestBoardId, link.TestTagId));
        Assert.Equal(["First", "Second"], (await reader.TestTags.Select(x => x.Name).ToListAsync()).Order());
    }

    // ---- Default fields and generated columns ----

    [Fact]
    public async Task Create_SetsTheDefaultFieldsThePipelineWould()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var rows = new JsonArray(new JsonObject { ["Name"] = "New", ["IsActive"] = false });

        await _run.Save(context => new AggregateUpdater(context).Collection(Tracked(), Json(rows)));

        await using var reader = CreateReader();
        var record = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal((UserId, UserId, (Guid?)UserId, true),
            (record.CreatedById, record.UpdatedById, record.OwningUserId, record.IsActive));
        Assert.InRange(record.CreatedDate, before, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(record.CreatedDate, record.UpdatedDate);
    }

    [Fact]
    public async Task Update_KeepsCreatedFieldsAndStampsUpdatedFields()
    {
        var creator = Guid.NewGuid();
        var created = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var record = new TestTrackedRecord
        {
            Name = "Old", CreatedById = creator, UpdatedById = creator, CreatedDate = created, UpdatedDate = created
        };
        await Seed(record);
        var rows = await _run.Load(Tracked());
        rows[0]!["Name"] = "New";
        rows[0]!["CreatedDate"] = "2030-01-01T00:00:00Z";

        await _run.Save(context => new AggregateUpdater(context).Collection(Tracked(), Json(rows)));

        await using var reader = CreateReader();
        var saved = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal(("New", creator, created, UserId), (saved.Name, saved.CreatedById, saved.CreatedDate, saved.UpdatedById));
        Assert.True(saved.UpdatedDate > created);
    }

    [Fact]
    public async Task ComputedColumns_AreNeverWritten()
    {
        await Seed(new TestComputedRecord { Name = "Old" });
        ServiceQuery Query() => new ServiceQuery("*").Top(1000).From(nameof(TestComputedRecord));
        var rows = await _run.Load(Query());
        rows[0]!["Name"] = "New";
        rows[0]!["Label"] = "Hacked";
        rows.Add(new JsonObject { ["Name"] = "Added", ["Label"] = "Hacked" });

        await _run.Save(context => new AggregateUpdater(context).Collection(Query(), Json(rows)));

        await using var reader = CreateReader();
        Assert.Equal(["Added!", "New!"], (await reader.TestComputedRecords.Select(x => x.Label).ToListAsync()).Order());
    }

    // ---- Conflicts ----

    [Fact]
    public async Task StaleUpdatedDate_IsConflict_UnlessIgnored()
    {
        var loaded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var record = new TestTrackedRecord { Name = "Original", CreatedDate = loaded, UpdatedDate = loaded };
        await Seed(record);
        var rows = await _run.Load(Tracked());
        await using (var other = CreateReader())
        {
            var theirs = await other.TestTrackedRecords.AsTracking().SingleAsync();
            theirs.Name = "Theirs";
            theirs.UpdatedDate = loaded.AddMinutes(5);
            await other.SaveChangesAsync();
        }

        rows[0]!["Name"] = "Mine";

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Tracked(), Json(rows)));
        var conflict = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Conflict, (Guid?)record.TestTrackedRecordId), (conflict.Kind, conflict.Id));
        await using (var reader = CreateReader())
        {
            Assert.Equal("Theirs", (await reader.TestTrackedRecords.SingleAsync()).Name);
        }

        await _run.Save(context => new AggregateUpdater(context).Collection(Tracked(), Json(rows)).IgnoreConflicts());
        await using (var reader = CreateReader())
        {
            Assert.Equal("Mine", (await reader.TestTrackedRecords.SingleAsync()).Name);
        }
    }

    [Fact]
    public async Task RecordSentTwice_EveryCopyThatChangesItIsCheckedForConflicts()
    {
        var loaded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var stale = loaded.AddMinutes(-5);
        var record = new TestTrackedRecord { Name = "Original", CategoryLabel = "Before", UpdatedDate = loaded };
        await Seed(record);
        JsonArray Copy(string field, string value, DateTime token) => new(new JsonObject
        {
            ["TestTrackedRecordId"] = record.TestTrackedRecordId.ToString(), [field] = value,
            ["UpdatedDate"] = token.ToString("O")
        });

        // An up-to-date copy doesn't vouch for a stale one that changes another field
        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(Tracked(), Json(Copy("Name", "Mine", loaded)))
            .Collection(Tracked(), Json(Copy("CategoryLabel", "Stale", stale))));
        Assert.Equal(AggregateErrorKind.Conflict, Assert.Single(error.Errors).Kind);

        // A stale copy that changes nothing doesn't block an up-to-date one
        await _run.Save(context => new AggregateUpdater(context)
            .Collection(Tracked(), Json(Copy("Name", "Original", stale)))
            .Collection(Tracked(), Json(Copy("Name", "Mine", loaded))));
        await using var reader = CreateReader();
        var saved = await reader.TestTrackedRecords.SingleAsync();
        Assert.Equal(("Mine", "Before"), (saved.Name, saved.CategoryLabel));
    }

    [Fact]
    public async Task UpdatedDateThatIsNotADate_IsInvalid()
    {
        await Seed(new TestTrackedRecord { Name = "Original" });
        var rows = await _run.Load(Tracked());
        rows[0]!["Name"] = "Changed";
        rows[0]!["UpdatedDate"] = "not-a-date";

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Tracked(), Json(rows)));

        var problem = Assert.Single(error.Errors);
        Assert.Equal((AggregateErrorKind.Invalid, "UpdatedDate"), (problem.Kind, problem.Field));
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestTrackedRecords.SingleAsync()).Name);
    }

    [Fact]
    public async Task LoadedAt_DeletingRowsAddedOrChangedAfterTheLoad_IsConflict()
    {
        var loadedAt = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var before = loadedAt.AddDays(-30);
        var old = new TestTrackedRecord { Name = "Old", CreatedDate = before, UpdatedDate = before };
        var added = new TestTrackedRecord { Name = "Added", CreatedDate = loadedAt.AddMinutes(1), UpdatedDate = loadedAt.AddMinutes(1) };
        var changed = new TestTrackedRecord { Name = "Changed", CreatedDate = before, UpdatedDate = loadedAt.AddMinutes(2) };
        await Seed(old, added, changed);

        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(Tracked(), Json(new JsonArray())).LoadedAt(loadedAt));

        Assert.All(error.Errors, x => Assert.Equal(AggregateErrorKind.Conflict, x.Kind));
        Assert.Equal(new[] { added.TestTrackedRecordId, changed.TestTrackedRecordId }.Order(),
            error.Errors.Select(x => x.Id!.Value).Order());
        await using var reader = CreateReader();
        Assert.Equal(3, await reader.TestTrackedRecords.CountAsync());

        await _run.Save(context => new AggregateUpdater(context)
            .Collection(Tracked(), Json(new JsonArray())).LoadedAt(loadedAt.AddHours(1)));
        await using var after = CreateReader();
        Assert.Empty(await after.TestTrackedRecords.ToListAsync());
    }

    // ---- Transactions and the caller's DbContext ----

    [Fact]
    public async Task ExceptionAfterSave_RollsBackTheAction()
    {
        await Seed(new TestItem { Name = "Original" });
        var rows = await _run.Load(Items());
        rows[0]!["Name"] = "Changed";

        await Assert.ThrowsAsync<InvalidOperationException>(() => _run.Run<int>(async context =>
        {
            await new AggregateUpdater(context).Collection(Items(), Json(rows)).SaveAsync();
            throw new InvalidOperationException("Business rule failed after the save");
        }));

        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task DatabaseRejection_NamesTheRecord()
    {
        var rows = new JsonArray(new JsonObject { ["Name"] = "Orphan", ["TestCategoryId"] = Guid.NewGuid().ToString() });

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Database && x.TableName == nameof(TestItem));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task WritesTheCallerStaged_AndEntitiesItTracks_SaveWithTheAggregate()
    {
        var item = new TestItem { Name = "Original" };
        await Seed(item);
        var rows = await _run.Load(Items());
        rows[0]!["Name"] = "From the client";

        await _run.Run(async context =>
        {
            var db = context.GetDbContext<TestDbContext>();
            db.TestCategories.Add(new TestCategory { Name = "Staged" });
            var tracked = await db.TestItems.AsTracking().SingleAsync(x => x.TestItemId == item.TestItemId);
            tracked.Note = "From a rule";
            return await new AggregateUpdater(context).Collection(Items(), Json(rows)).SaveAsync();
        });

        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("From the client", "From a rule"), (saved.Name, saved.Note));
        Assert.Equal("Staged", (await reader.TestCategories.SingleAsync()).Name);
    }

    // ---- DiffAsync and business rules ----

    [Fact]
    public async Task DiffAsync_WritesNothing()
    {
        await Seed(new TestItem { Name = "Original" });
        var rows = await _run.Load(Items());
        rows[0]!["Name"] = "Changed";

        using var log = CommandLog.Start();
        var changes = await _run.Run(context => new AggregateUpdater(context).Collection(Items(), Json(rows)).DiffAsync());

        Assert.Equal("Changed", Assert.Single(changes.Updates).Changes["Name"].New);
        Assert.DoesNotContain(log.Commands, IsWrite);
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task ChangesMadeToTheChangeSet_AreSaved()
    {
        var item = new TestItem { Name = "Item" };
        await Seed(item);
        var rows = await _run.Load(Items());
        rows[0]!["Name"] = "Renamed";
        Children(rows[0]!.AsObject(), "child").Add(new JsonObject { ["Name"] = "From the client" });

        await _run.Run(async context =>
        {
            var updater = new AggregateUpdater(context).Collection(Items(), Json(rows));
            var changes = await updater.DiffAsync();
            changes.Created<TestChild>().Single().Name = "From a rule";
            // Strings are trimmed the way the API trims what the client sends
            changes.UpdatesTo(nameof(TestItem)).Single().Set(nameof(TestItem.Note), "  Computed  ");
            changes.UpdatesTo(nameof(TestItem)).Single().Set(nameof(TestItem.Score), "42");
            return await updater.SaveAsync();
        });

        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("Renamed", "Computed", 42), (saved.Name, saved.Note, saved.Score));
        Assert.Equal("From a rule", (await reader.TestChildren.SingleAsync()).Name);
    }

    // A conflict is recoverable: the action can catch it and save anyway
    [Fact]
    public async Task FailedDiff_CanBeRetriedWithIgnoreConflicts()
    {
        var category = new TestCategory();
        var loaded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await Seed(category, new TestTrackedRecord
        {
            Name = "Original", UpdatedDate = loaded, TestCategoryId = category.TestCategoryId
        });
        ServiceQuery Query() => Tracked()
            .LeftJoin("TestTrackedRecord.TestCategoryId", "TestCategory.TestCategoryId", "category", ["*"])
            .Denormalize();
        var rows = await _run.Load(Query());
        rows[0]!["Name"] = "Changed";
        rows[0]!["UpdatedDate"] = loaded.AddMinutes(-5).ToString("O");

        await _run.Run(async context =>
        {
            var updater = new AggregateUpdater(context).Collection(Query(), Json(rows));
            var error = await Assert.ThrowsAsync<AggregateUpdateException>(() => updater.DiffAsync());
            Assert.Equal(AggregateErrorKind.Conflict, Assert.Single(error.Errors).Kind);
            return await updater.IgnoreConflicts().SaveAsync();
        });

        await using var reader = CreateReader();
        Assert.Equal("Changed", (await reader.TestTrackedRecords.SingleAsync()).Name);
    }

    [Fact]
    public async Task RecordSection_AndToUpdater_SaveOneRecord()
    {
        var item = new TestItem { Name = "Only" };
        await Seed(item);
        ServiceQuery One() => Items(q => q.Where("TestItemId", "==", item.TestItemId));
        var record = (await _run.Load(One()))[0]!.AsObject();
        record["Name"] = "Renamed";
        Children(record, "child").Add(new JsonObject { ["Name"] = "Child" });

        await _run.Save(context => new AggregateUpdater(context).Record(One(), Json(record)));

        var rows = await _run.Load(One());
        rows[0]!["Note"] = "Via ToUpdater";
        await _run.Save(context => One().ToUpdater(context, Json(rows)));

        await using var reader = CreateReader();
        var saved = await reader.TestItems.SingleAsync();
        Assert.Equal(("Renamed", "Via ToUpdater"), (saved.Name, saved.Note));
        Assert.Equal("Child", (await reader.TestChildren.SingleAsync()).Name);
    }

    [Fact]
    public async Task RecordSection_WithoutAKey_CreatesTheRecordTheKeyFilterNames()
    {
        var id = Guid.NewGuid();
        ServiceQuery One() => Items(q => q.Where("TestItemId", "==", id));

        await _run.Save(context => new AggregateUpdater(context)
            .Record(One(), Json(new JsonObject { ["Name"] = "Keyed by the filter" })));

        await using var reader = CreateReader();
        Assert.Equal(id, (await reader.TestItems.SingleAsync()).TestItemId);
    }

    // ---- Setup errors ----

    [Fact]
    public async Task WritableJoinWithoutAForeignKey_IsSetupError()
    {
        var query = new ServiceQuery("*").Top(1000).From(nameof(TestItem))
            .LeftJoin("TestItem.TestItemId", "TestTrackedRecord.ReviewerId", "reviewed", ["*"])
            .Denormalize();

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(query, Json(new JsonArray())));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Setup && x.Message.Contains("foreign key"));
    }

    [Fact]
    public async Task WritableJoinWithoutDenormalize_IsSetupError()
    {
        var query = new ServiceQuery("*").Top(1000).From(nameof(TestItem))
            .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["*"]);

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(query, Json(new JsonArray())));

        Assert.Contains(error.Errors, x => x.Kind == AggregateErrorKind.Setup && x.Message.Contains("Denormalize"));
    }

    [Fact]
    public async Task DistinctQueryAndUnknownAlias_AreSetupErrors()
    {
        var error = await SaveFails(context => new AggregateUpdater(context)
            .Collection(new ServiceQuery("TestItemId", "Name").From(nameof(TestItem)).Distinct(), Json(new JsonArray()))
            .Collection(Items(), Json(new JsonArray()), o => o.Writable("missing")));

        Assert.Equal(2, error.Errors.Count);
        Assert.All(error.Errors, x => Assert.Equal(AggregateErrorKind.Setup, x.Kind));
    }

    // A record sent back without its key would look new: the stored one would be deleted and re-created
    [Fact]
    public async Task JoinThatDoesNotSelectItsKey_IsSetupError_AndNothingIsDeleted()
    {
        var item = new TestItem { Name = "Item" };
        var child = new TestChild { Name = "Child", TestItemId = item.TestItemId };
        await Seed(item, child);
        ServiceQuery Query() => new ServiceQuery("*").Top(1000).From(nameof(TestItem))
            .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["Name"])
            .Denormalize();
        var rows = await _run.Load(Query());
        Assert.Null(Children(rows[0]!.AsObject(), "child")[0]![nameof(TestChild.TestChildId)]);

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Query(), Json(rows)));

        var problem = Assert.Single(error.Errors);
        Assert.Equal(AggregateErrorKind.Setup, problem.Kind);
        Assert.Contains(nameof(TestChild.TestChildId), problem.Message);
        await using var reader = CreateReader();
        Assert.Equal(child.TestChildId, (await reader.TestChildren.SingleAsync()).TestChildId);
    }

    [Fact]
    public async Task RootThatDoesNotSelectItsKey_IsSetupError_AndNothingIsDeleted()
    {
        var item = new TestItem { Name = "Item" };
        await Seed(item);
        ServiceQuery Query() => new ServiceQuery("Name").Top(1000).From(nameof(TestItem));
        var rows = await _run.Load(Query());

        var error = await SaveFails(context => new AggregateUpdater(context).Collection(Query(), Json(rows)));

        var problem = Assert.Single(error.Errors);
        Assert.Equal(AggregateErrorKind.Setup, problem.Kind);
        Assert.Contains(nameof(TestItem.TestItemId), problem.Message);
        await using var reader = CreateReader();
        Assert.Equal(item.TestItemId, (await reader.TestItems.SingleAsync()).TestItemId);
    }

    [Fact]
    public async Task JoinsTheSaveDoesNotWrite_NeedNoKey()
    {
        var category = new TestCategory { Name = "Category" };
        var item = new TestItem { Name = "Item", TestCategoryId = category.TestCategoryId };
        var child = new TestChild { Name = "Child", TestItemId = item.TestItemId };
        await Seed(category, item, child);
        ServiceQuery Query() => new ServiceQuery("*").Top(1000).From(nameof(TestItem))
            .LeftJoin("TestItem.TestCategoryId", "TestCategory.TestCategoryId", "category", ["Name"])
            .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["Name"])
            .Denormalize();
        var rows = await _run.Load(Query());
        rows[0]!["Name"] = "Renamed";

        var changes = await _run.Save(context => new AggregateUpdater(context)
            .Collection(Query(), Json(rows), o => o.ReadOnly("child")));

        Assert.Equal(nameof(TestItem), Assert.Single(changes.Updates).TableName);
        Assert.Empty(changes.Creates);
        Assert.Empty(changes.Deletes);
        await using var reader = CreateReader();
        Assert.Equal("Renamed", (await reader.TestItems.SingleAsync()).Name);
        Assert.Equal(child.TestChildId, (await reader.TestChildren.SingleAsync()).TestChildId);
    }

    // ---- Speed ----

    [Fact]
    public async Task LargeTree_SavesWithOneReadAndNoPerRowQueries()
    {
        const int itemCount = 50, childrenPerItem = 20, grandchildrenPerChild = 5;
        var items = Enumerable.Range(0, itemCount).Select(i => new TestItem { Name = $"Item {i}" }).ToList();
        var children = items.SelectMany(item => Enumerable.Range(0, childrenPerItem)
            .Select(i => new TestChild { Name = $"Child {i}", TestItemId = item.TestItemId })).ToList();
        var grandchildren = children.SelectMany(child => Enumerable.Range(0, grandchildrenPerChild)
            .Select(i => new TestGrandchild { Name = $"Grandchild {i}", TestChildId = child.TestChildId })).ToList();
        await Seed(items.Cast<object>().Concat(children).Concat(grandchildren).ToArray());

        // The client edits 10% of the grandchildren, adds 5% and deletes 5%
        var byChild = grandchildren.ToLookup(x => x.TestChildId);
        int edited = 0, added = 0, deleted = 0, index = 0;
        var rows = new JsonArray();
        foreach (var item in items)
        {
            var childRows = new JsonArray();
            foreach (var child in children.Where(x => x.TestItemId == item.TestItemId))
            {
                var grandchildRows = new JsonArray();
                foreach (var grandchild in byChild[child.TestChildId])
                {
                    var slot = index++ % 20;
                    if (slot == 0)
                    {
                        deleted++;
                        continue;
                    }

                    var name = slot is 1 or 2 ? "Edited" : grandchild.Name;
                    edited += slot is 1 or 2 ? 1 : 0;
                    grandchildRows.Add(new JsonObject
                    {
                        ["TestGrandchildId"] = grandchild.TestGrandchildId.ToString(), ["Name"] = name
                    });
                    if (slot == 3)
                    {
                        added++;
                        grandchildRows.Add(new JsonObject { ["Name"] = "Added" });
                    }
                }

                childRows.Add(new JsonObject
                {
                    ["TestChildId"] = child.TestChildId.ToString(), ["Name"] = child.Name, ["grandchild"] = grandchildRows
                });
            }

            rows.Add(new JsonObject
            {
                ["TestItemId"] = item.TestItemId.ToString(), ["Name"] = item.Name, ["child"] = childRows
            });
        }

        using var log = CommandLog.Start();
        var watch = Stopwatch.StartNew();
        var changes = await _run.Save(context =>
            new AggregateUpdater(context).Collection(Items(top: 100_000), Json(rows)));
        watch.Stop();

        Assert.Equal((added, edited, deleted), (changes.Creates.Count, changes.Updates.Count, changes.Deletes.Count));
        var selects = log.Commands.Count(IsSelect);
        Assert.True(selects <= 2, $"{selects} SELECT commands:\n{string.Join("\n", log.Commands.Where(IsSelect))}");
        _output.WriteLine($"{grandchildren.Count + children.Count + items.Count} rows read; " +
                          $"{added} created, {edited} updated, {deleted} deleted in {watch.ElapsedMilliseconds} ms " +
                          $"with {log.Commands.Count} commands ({selects} SELECT).");

        await using var reader = CreateReader();
        Assert.Equal(grandchildren.Count + added - deleted, await reader.TestGrandchildren.CountAsync());
        Assert.Equal(edited, await reader.TestGrandchildren.CountAsync(x => x.Name == "Edited"));
    }
}
