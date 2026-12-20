using Microsoft.EntityFrameworkCore;
using Xams.Core.Entities;
using Xams.Core.Startup;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class StartupRecordTests : FrameworkTestBase
{
    private SystemRecords Records => new(Service);

    private async Task SeedPrincipals()
    {
        await Records.CreateSystemUser();
        await Records.CreateSystemRoles();
        await Records.CreateSystemTeams();
    }

    [Fact]
    public async Task SystemUserSeeding_IsIdempotentWithStableIdentity()
    {
        await Records.CreateSystemUser();
        await Records.CreateSystemUser();
        await using var reader = CreateReader();
        var user = await reader.Users.SingleAsync();
        Assert.Equal(SystemRecords.SystemUserId, user.UserId);
        Assert.Equal("SYSTEM", user.Name);
    }

    [Fact]
    public async Task SystemUserSeeding_PreservesExistingDisplayName()
    {
        await Seed(new User { UserId = SystemRecords.SystemUserId, Name = "Customized" });
        await Records.CreateSystemUser();
        await using var reader = CreateReader();
        Assert.Equal("Customized", (await reader.Users.SingleAsync()).Name);
    }

    [Fact]
    public async Task SystemRoleSeeding_IsIdempotent()
    {
        await Records.CreateSystemRoles();
        await Records.CreateSystemRoles();
        await using var reader = CreateReader();
        Assert.Equal(SystemRecords.SystemAdministratorRoleId, (await reader.Roles.SingleAsync()).RoleId);
    }

    [Fact]
    public async Task SystemTeamSeeding_IsIdempotent()
    {
        await Records.CreateSystemTeams();
        await Records.CreateSystemTeams();
        await using var reader = CreateReader();
        Assert.Equal(SystemRecords.SystemAdministratorTeamId, (await reader.Teams.SingleAsync()).TeamId);
    }

    [Fact]
    public async Task SystemUserRoleSeeding_ConnectsUserAndRoleOnlyOnce()
    {
        await SeedPrincipals();
        await Records.CreateUserRoles();
        await Records.CreateUserRoles();
        await using var reader = CreateReader();
        var link = await reader.UserRoles.SingleAsync();
        Assert.Equal(SystemRecords.SystemUserRoleId, link.UserRoleId);
        Assert.Equal(SystemRecords.SystemUserId, link.UserId);
        Assert.Equal(SystemRecords.SystemAdministratorRoleId, link.RoleId);
    }

    [Fact]
    public async Task SystemTeamRoleSeeding_ConnectsTeamAndRoleOnlyOnce()
    {
        await SeedPrincipals();
        await Records.CreateTeamRoles();
        await Records.CreateTeamRoles();
        await using var reader = CreateReader();
        var link = await reader.TeamRoles.SingleAsync();
        Assert.Equal(SystemRecords.SystemAdministratorsTeamRoleId, link.TeamRoleId);
        Assert.Equal(SystemRecords.SystemAdministratorTeamId, link.TeamId);
        Assert.Equal(SystemRecords.SystemAdministratorRoleId, link.RoleId);
    }

    [Fact]
    public async Task SystemTeamUserSeeding_ConnectsUserAndTeamOnlyOnce()
    {
        await SeedPrincipals();
        await Records.CreateTeamUsers();
        await Records.CreateTeamUsers();
        await using var reader = CreateReader();
        var link = await reader.TeamUsers.SingleAsync();
        Assert.Equal(SystemRecords.SystemTeamUserId, link.TeamUserId);
        Assert.Equal(SystemRecords.SystemUserId, link.UserId);
        Assert.Equal(SystemRecords.SystemAdministratorTeamId, link.TeamId);
    }

    [Fact]
    public async Task PermissionSeeding_ReconcilesSystemPermissionsAndPreservesCustomOnes()
    {
        var custom = new Permission { PermissionId = Guid.NewGuid(), Name = "CUSTOM_Keep", Tag = "Custom" };
        var obsolete = new Permission { PermissionId = Guid.NewGuid(), Name = "TABLE_Obsolete_READ_SYSTEM", Tag = "System" };
        await Seed(custom, obsolete);
        await Records.CreateSystemPermissions();
        await Records.CreateSystemPermissions();
        await using var reader = CreateReader();
        var permissions = await reader.Permissions.ToListAsync();
        Assert.Contains(permissions, x => x.PermissionId == custom.PermissionId && x.Name == custom.Name);
        Assert.DoesNotContain(permissions, x => x.PermissionId == obsolete.PermissionId);
        Assert.Contains(permissions, x => x.Name == "TABLE_TestBoard_READ_SYSTEM" && x.Tag == "System");
        Assert.Equal(permissions.Count, permissions.Select(x => x.Name).Distinct().Count());
    }
}
