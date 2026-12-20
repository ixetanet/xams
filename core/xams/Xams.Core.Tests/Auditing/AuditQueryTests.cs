using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

/// <summary>
/// The queries auditing runs for old values and lookup names: parameterized so EF compiles them once, and lookup
/// names reused across the saves of a transaction.
/// </summary>
[Collection(FrameworkTestCollection.Name)]
public sealed class AuditQueryTests : AuditTestBase
{
    [Fact]
    public async Task PreImageQuery_IsTheSameSqlForEveryRecord()
    {
        TestItem[] items = [new() { Name = "First" }, new() { Name = "Second" }];
        await Seed(items.Cast<object>().ToArray());
        ConfigureAudit("TestItem", update: true);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        using var log = CommandLog.Start();
        foreach (var item in items)
        {
            db.TestItems.Attach(item);
            item.Score += 5;
            await db.SaveChangesAsync();
        }

        // The ids are a parameter, not part of the SQL, so EF reuses one compiled query
        var reads = log.Executed.Where(x => x.Reads("TestItem")).Select(x => x.Text).ToList();
        Assert.Equal(2, reads.Count);
        Assert.Equal(reads[0], reads[1]);
        Assert.DoesNotContain(items[0].TestItemId.ToString(), reads[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(items[1].TestItemId.ToString(), reads[1], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, (await AuditRows("TestItem")).Count);
    }

    [Fact]
    public async Task LookupNameQuery_IsTheSameSqlForEveryLookupValue()
    {
        TestCategory[] categories = [new() { Name = "First" }, new() { Name = "Second" }];
        await Seed(categories.Cast<object>().ToArray());
        ConfigureAudit("TestItem", create: true);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        using var log = CommandLog.Start();
        foreach (var category in categories)
        {
            db.TestItems.Add(new TestItem { Name = category.Name, TestCategoryId = category.TestCategoryId });
            await db.SaveChangesAsync();
        }

        var reads = log.Executed.Where(x => x.Reads("TestCategory")).Select(x => x.Text).ToList();
        Assert.Equal(2, reads.Count);
        Assert.Equal(reads[0], reads[1]);
        Assert.All(await AuditRows("TestItem"),
            x => Assert.Equal(x.History.Name, x.Fields["TestCategoryId"].NewValue));
    }

    [Fact]
    public async Task LookupNames_AreReadOncePerTransaction()
    {
        var category = new TestCategory { Name = "Shared" };
        await Seed(category);
        ConfigureAudit("TestItem", create: true);

        using var log = CommandLog.Start();
        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            for (var i = 0; i < 5; i++)
            {
                Db.TestItems.Add(new TestItem { Name = $"Item {i}", TestCategoryId = category.TestCategoryId });
                await Db.SaveChangesAsync();
            }

            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Single(log.Executed, x => x.Reads("TestCategory"));
        var rows = await AuditRows("TestItem");
        Assert.Equal(5, rows.Count);
        Assert.All(rows, x => Assert.Equal("Shared", x.Fields["TestCategoryId"].NewValue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LookupRenamedLaterInTheTransaction_IsReadAgain(bool lookupTableAudited)
    {
        var category = new TestCategory { Name = "Before" };
        await Seed(category);
        ConfigureAudit("TestItem", create: true);
        if (lookupTableAudited)
        {
            ConfigureAudit("TestCategory", update: true);
        }

        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "First", TestCategoryId = category.TestCategoryId });
            await Db.SaveChangesAsync();
            var tracked = await Db.TestCategories.AsTracking().SingleAsync();
            tracked.Name = "After";
            await Db.SaveChangesAsync();
            Db.TestItems.Add(new TestItem { Name = "Second", TestCategoryId = category.TestCategoryId });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var rows = await AuditRows("TestItem");
        Assert.Equal("Before", rows.Single(x => x.History.Name == "First").Fields["TestCategoryId"].NewValue);
        Assert.Equal("After", rows.Single(x => x.History.Name == "Second").Fields["TestCategoryId"].NewValue);
    }

    [Fact]
    public async Task UpdateChangingALookup_ReadsTheOldAndNewNamesInOneQuery()
    {
        TestCategory[] categories = [new() { Name = "Old category" }, new() { Name = "New category" }];
        await Seed(categories.Cast<object>().ToArray());
        var item = new TestItem { Name = "Moved", TestCategoryId = categories[0].TestCategoryId };
        await Seed(item);
        ConfigureAudit("TestItem", update: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Attach(item);
            item.TestCategoryId = categories[1].TestCategoryId;
            using var log = CommandLog.Start();
            await db.SaveChangesAsync();
            Assert.Single(log.Executed, x => x.Reads("TestCategory"));
        }

        var detail = (await SingleAuditRow("TestItem", "Update")).Fields["TestCategoryId"];
        Assert.Equal(("Old category", "New category"), (detail.OldValue, detail.NewValue));
    }

    [Fact]
    public async Task LookupTargetInsertedInTheSameSave_IsNamed()
    {
        ConfigureAudit("TestItem", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            var category = new TestCategory { Name = "Inserted together" };
            db.TestCategories.Add(category);
            db.TestItems.Add(new TestItem { Name = "Item", TestCategoryId = category.TestCategoryId });
            await db.SaveChangesAsync();
        }

        Assert.Equal("Inserted together",
            (await SingleAuditRow("TestItem", "Create")).Fields["TestCategoryId"].NewValue);
    }

    [Fact]
    public async Task UpdateWritingNoAuditedField_ReadsNoOldValuesAndRecordsNothing()
    {
        var item = new TestItem { Name = "Item", Score = 1, Note = "Before" };
        await Seed(item);
        ConfigureAudit("TestItem", update: true, excludedFields: nameof(TestItem.Note));

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Attach(item);
            item.Note = "After";
            using var log = CommandLog.Start();
            await db.SaveChangesAsync();
            Assert.DoesNotContain(log.Executed, x => x.Reads("TestItem"));
        }

        Assert.Empty(await AuditRows("TestItem"));
    }

    [Fact]
    public async Task OldValues_AreReadFromTheAuditedColumnsAndTheNameOnly()
    {
        var item = new TestItem { Name = "Item", Score = 1, Note = "Unaudited", Secret = "Unaudited" };
        await Seed(item);
        ConfigureAudit("TestItem", update: true, excludedFields: [nameof(TestItem.Note), nameof(TestItem.Secret)]);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Attach(item);
            item.Score = 2;
            using var log = CommandLog.Start();
            await db.SaveChangesAsync();
            var read = Assert.Single(log.Executed, x => x.Reads("TestItem")).Text;
            Assert.Contains("Score", read);
            Assert.DoesNotContain("Note", read);
            Assert.DoesNotContain("Secret", read);
        }

        var update = await SingleAuditRow("TestItem", "Update");
        Assert.Equal("Item", update.History.Name);
        Assert.Equal(("1", "2"), (update.Fields["Score"].OldValue, update.Fields["Score"].NewValue));
    }

    [Fact]
    public async Task DeletedValues_AreReadFromTheAuditedColumnsAndTheNameOnly()
    {
        var item = new TestItem { Name = "Item", Score = 7, Secret = "Unaudited" };
        await Seed(item);
        ConfigureAudit("TestItem", delete: true, excludedFields: nameof(TestItem.Secret));

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.TestItems.Remove(item);
            using var log = CommandLog.Start();
            await db.SaveChangesAsync();
            Assert.DoesNotContain("Secret", Assert.Single(log.Executed, x => x.Reads("TestItem")).Text);
        }

        var delete = await SingleAuditRow("TestItem", "Delete");
        Assert.Equal("Item", delete.History.Name);
        Assert.Equal("7", delete.Fields["Score"].OldValue);
        Assert.DoesNotContain("Secret", delete.Fields.Keys);
    }

    [Fact]
    public async Task LookupNames_AreReadFromTheKeyAndNameColumnsOnly()
    {
        var user = new User
        {
            UserId = Guid.NewGuid(), Name = "Looked up", CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var role = new Role { RoleId = Guid.NewGuid(), Name = "Role" };
        await Seed(user, role);
        ConfigureAudit("UserRole", create: true);

        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            db.Add(new UserRole<User, Role> { UserRoleId = Guid.NewGuid(), UserId = user.UserId, RoleId = role.RoleId });
            using var log = CommandLog.Start();
            await db.SaveChangesAsync();
            Assert.DoesNotContain("CreatedDate", Assert.Single(log.Executed, x => x.Reads("User")).Text);
        }

        var record = await SingleAuditRow("UserRole", "Create");
        Assert.Equal(("Looked up", "Role"), (record.Fields["UserId"].NewValue, record.Fields["RoleId"].NewValue));
    }

    [Fact]
    public async Task Commit_ChecksTheActorStillExistsOnlyAfterAUserIsDeleted()
    {
        await GrantTables("TestItem");
        ConfigureAudit("TestItem", create: true);

        using var log = CommandLog.Start();
        var response = await Service.ExecuteTransaction(CallerId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Item" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });

        Assert.True(response.Succeeded, response.FriendlyMessage);
        // The actor's name; no second read at the commit
        Assert.Single(log.Executed, x => x.Reads("User"));
        var history = (await SingleAuditRow("TestItem", "Create")).History;
        Assert.Equal((CallerId, "Caller"), (history.UserId!.Value, history.UserName));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Save_DetectsChangesOnceForAuditingAndOnlyWhenSomethingIsAudited(bool audited,
        int detectionsPerSave)
    {
        // Startup gives every table an Audit record, so an unaudited table still has one with its flags off
        ConfigureAudit("TestItem", create: audited);

        await using var db = CreateStandaloneContext(auditEnabled: true);
        var detections = 0;
        db.ChangeTracker.DetectingAllChanges += (_, _) => detections++;
        db.TestItems.Add(new TestItem { Name = "First" });
        await db.SaveChangesAsync();
        Assert.True(db.SaveChangesCalledWithPendingChanges);

        detections = 0;
        db.TestItems.Add(new TestItem { Name = "Second" });
        await db.SaveChangesAsync();

        // EF's own detection, plus one for auditing when a table is audited
        Assert.Equal(detectionsPerSave, detections);
    }
}
