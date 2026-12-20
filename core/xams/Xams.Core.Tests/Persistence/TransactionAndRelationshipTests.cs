using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class TransactionAndRelationshipTests : FrameworkTestBase
{
    [Fact]
    public async Task DeferredUpdate_IsInvisibleUntilExplicitSave()
    {
        var item = new TestItem { Name = "Before" };
        await Seed(item);
        item.Name = "After";
        var response = await Repository.Update(item, preventSave: true);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        var reader = Repository.CreateNewDbContext<TestDbContext>();
        Assert.Equal("Before", (await reader.TestItems.SingleAsync()).Name);
        await Repository.SaveChangesAsync();
        Assert.Equal("After", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task DeferredDelete_LeavesRowUntilExplicitSave()
    {
        var item = new TestItem();
        await Seed(item);
        var response = await Repository.Delete(item, preventSave: true);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        var reader = Repository.CreateNewDbContext<TestDbContext>();
        Assert.Equal(item.TestItemId, (await reader.TestItems.SingleAsync()).TestItemId);
        await Repository.SaveChangesAsync();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task Rollback_RestoresMixedCreateUpdateAndDelete()
    {
        var updated = new TestItem { Name = "Original" };
        var deleted = new TestItem { Name = "Retained" };
        await Seed(updated, deleted);
        await Repository.BeginTransaction();
        updated.Name = "Changed";
        Assert.True((await Repository.Update(updated, preventSave: false)).Succeeded);
        Assert.True((await Repository.Delete(deleted, preventSave: false)).Succeeded);
        Assert.True((await Repository.Create(new TestItem { Name = "New" }, preventSave: false)).Succeeded);
        Assert.Equal(new[] { "Changed", "New" }, await Db.TestItems.OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync());

        await Repository.RollbackTransaction();

        var reader = Repository.CreateNewDbContext<TestDbContext>();
        var restored = await reader.TestItems.OrderBy(x => x.Name).ToArrayAsync();
        Assert.Equal(new[] { "Original", "Retained" }, restored.Select(x => x.Name));
        Assert.Equal(new[] { updated.TestItemId, deleted.TestItemId }, restored.Select(x => x.TestItemId));
    }

    [Fact]
    public async Task FailedForeignKeySave_RollbackRemovesEarlierSuccessfulWrite()
    {
        await Repository.BeginTransaction();
        var response = await Repository.Create(new TestItem { Name = "First write" }, preventSave: false);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await Assert.ThrowsAsync<DbUpdateException>(() => Repository.Create(new TestItem
        {
            Name = "Invalid relation", TestCategoryId = Guid.NewGuid()
        }, preventSave: false));

        await Repository.RollbackTransaction();

        var reader = Repository.CreateNewDbContext<TestDbContext>();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task DeleteRole_CascadesMembershipAndPreservesUserAndOtherRole()
    {
        var user = new User { UserId = Guid.NewGuid(), Name = "Member" };
        var role = new Role { RoleId = Guid.NewGuid(), Name = "Removed" };
        var retained = new Role { RoleId = Guid.NewGuid(), Name = "Retained" };
        await Seed(user, role, retained);
        await Seed(
            new UserRole<User, Role> { UserRoleId = Guid.NewGuid(), UserId = user.UserId, RoleId = role.RoleId },
            new UserRole<User, Role> { UserRoleId = Guid.NewGuid(), UserId = user.UserId, RoleId = retained.RoleId });

        var response = await Repository.Delete(role, preventSave: false);

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var reader = Repository.CreateNewDbContext<TestDbContext>();
        Assert.Equal(retained.RoleId, (await reader.UserRoles.SingleAsync()).RoleId);
        Assert.Equal(retained.RoleId, (await reader.Roles.SingleAsync()).RoleId);
        Assert.Equal(user.UserId, (await reader.Users.SingleAsync()).UserId);
    }
}
