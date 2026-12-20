using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class PermissionCacheTests : FrameworkTestBase
{
    private readonly User _user = new() { UserId = Guid.NewGuid(), Name = "Caller", CreatedDate = new(2020, 1, 1) };
    private readonly User _other = new() { UserId = Guid.NewGuid(), Name = "Other", CreatedDate = new(2020, 1, 1) };
    private readonly Role _role = new() { RoleId = Guid.NewGuid(), Name = "Reader" };
    private readonly Role _otherRole = new() { RoleId = Guid.NewGuid(), Name = "Unrelated" };
    private readonly Team _team = new() { TeamId = Guid.NewGuid(), Name = "Team" };
    private readonly Permission _read = new() { PermissionId = Guid.NewGuid(), Name = "TABLE_TestItem_READ_SYSTEM" };
    private readonly Permission _write = new() { PermissionId = Guid.NewGuid(), Name = "TABLE_TestItem_UPDATE_SYSTEM" };

    private async Task Setup(bool direct = true, bool team = false)
    {
        await Seed(_user, _other, _role, _otherRole, _team, _read, _write);
        await Seed(new RolePermission<Role> { RolePermissionId = Guid.NewGuid(), RoleId = _role.RoleId, PermissionId = _read.PermissionId },
            new RolePermission<Role> { RolePermissionId = Guid.NewGuid(), RoleId = _otherRole.RoleId, PermissionId = _write.PermissionId },
            new UserRole<User, Role> { UserRoleId = Guid.NewGuid(), UserId = _other.UserId, RoleId = _otherRole.RoleId });
        if (direct) await GrantDirect();
        if (team) await Seed(
            new TeamUser<Team, User> { TeamUserId = Guid.NewGuid(), TeamId = _team.TeamId, UserId = _user.UserId },
            new TeamRole<Team, Role> { TeamRoleId = Guid.NewGuid(), TeamId = _team.TeamId, RoleId = _role.RoleId });
        await Refresh();
    }

    private Task GrantDirect() => Seed(new UserRole<User, Role>
        { UserRoleId = Guid.NewGuid(), UserId = _user.UserId, RoleId = _role.RoleId });

    private async Task Refresh()
    {
        await PermissionCache.CacheUsers(Db);
        await PermissionCache.CacheRolePermissions(Db);
        await PermissionCache.CacheUserRoles(Db);
        await PermissionCache.CacheTeamRoles(Db);
        await PermissionCache.CacheUserTeams(Db);
    }

    private async Task AssertPermissions(params string[] expected) =>
        Assert.Equal(expected.Order(), (await PermissionCache.GetUserPermissions(_user.UserId)).Order());

    [Fact]
    public async Task DirectRole_GrantsOnlyAssociatedPermissions()
    {
        await Setup();
        await AssertPermissions(_read.Name!);
    }

    [Fact]
    public async Task TeamRole_GrantsPermissionsThroughMembership()
    {
        await Setup(direct: false, team: true);
        await AssertPermissions(_read.Name!);
    }

    [Fact]
    public async Task DirectAndTeamRole_DeduplicateSharedPermission()
    {
        await Setup(team: true);
        await AssertPermissions(_read.Name!);
    }

    [Fact]
    public async Task RequestedPermissionSubset_DoesNotGrantUnrequestedOrUnownedPermissions()
    {
        await Setup();
        Assert.Empty(await PermissionCache.GetUserPermissions(_user.UserId, [_write.Name!]));
        Assert.Equal([_read.Name!], await PermissionCache.GetUserPermissions(_user.UserId, [_write.Name!, _read.Name!]));
    }

    [Fact]
    public async Task KnownUserWithoutRoles_HasNoPermissions()
    {
        await Setup(direct: false);
        await AssertPermissions();
    }

    [Fact]
    public async Task UserRoleRefresh_PicksUpNewGrant()
    {
        await Setup(direct: false);
        await GrantDirect();
        await PermissionCache.CacheUserRoles(Db, _user.UserId);
        await AssertPermissions(_read.Name!);
    }

    [Fact]
    public async Task UserRoleRefresh_RevokesRemovedGrant()
    {
        await Setup();
        await Db.UserRoles.Where(x => x.UserId == _user.UserId).ExecuteDeleteAsync();
        await PermissionCache.CacheUserRoles(Db, _user.UserId);
        await AssertPermissions();
    }

    [Fact]
    public async Task MembershipRefresh_RevokesTeamAccess()
    {
        await Setup(direct: false, team: true);
        await Db.TeamUsers.Where(x => x.UserId == _user.UserId).ExecuteDeleteAsync();
        await PermissionCache.CacheUserTeams(Db, _user.UserId);
        await AssertPermissions();
    }

    [Fact]
    public async Task RolePermissionRefresh_RevokesDeletedPermission()
    {
        await Setup();
        await Db.RolePermissions.Where(x => x.RoleId == _role.RoleId).ExecuteDeleteAsync();
        await PermissionCache.CacheRolePermissions(Db, _role.RoleId);
        await AssertPermissions();
    }

    [Fact]
    public async Task RenamePermission_ChangesOnlyRolesThatAlreadyHaveIt()
    {
        await Setup();
        PermissionCache.UpdatePermission(_read.Name!, "TABLE_TestItem_READ_TEAM");
        await AssertPermissions("TABLE_TestItem_READ_TEAM");
        Assert.Equal([_write.Name!], await PermissionCache.GetUserPermissions(_other.UserId));
    }

    [Fact]
    public async Task RemoveTeam_RevokesTeamGrantButPreservesDirectGrant()
    {
        await Setup(team: true);
        PermissionCache.RemoveTeam(_team.TeamId);
        await AssertPermissions(_read.Name!);
        await Db.UserRoles.Where(x => x.UserId == _user.UserId).ExecuteDeleteAsync();
        await PermissionCache.CacheUserRoles(Db, _user.UserId);
        await AssertPermissions();
    }

    [Fact]
    public async Task RemoveRole_RevokesDirectAndTeamGrants()
    {
        await Setup(team: true);
        PermissionCache.RemoveRole(_role.RoleId);
        await AssertPermissions();
        Assert.Equal([_write.Name!], await PermissionCache.GetUserPermissions(_other.UserId));
    }
}
