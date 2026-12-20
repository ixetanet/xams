using Xams.Core.Entities;

namespace Xams.Core.Tests.Infrastructure;

public abstract class ServiceTestBase : PipelineTestBase
{
    protected ServiceTestBase()
    {
    }

    protected ServiceTestBase(bool auditEnabled, TestProvider provider = TestProvider.Sqlite)
        : base(auditEnabled, provider)
    {
    }

    protected Guid CallerId { get; } = Guid.NewGuid();

    protected Task GrantTables(params string[] tables) => Grant(tables.SelectMany(table =>
        new[] { "READ", "CREATE", "UPDATE", "DELETE", "ASSIGN" }.Select(op => $"TABLE_{table}_{op}_SYSTEM")).ToArray());

    protected async Task Grant(params string[] permissions)
    {
        var role = new Role { RoleId = Guid.NewGuid(), Name = "Test role" };
        await Seed(new User { UserId = CallerId, Name = "Caller", CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, role);
        await Seed(new UserRole<User, Role> { UserRoleId = Guid.NewGuid(), UserId = CallerId, RoleId = role.RoleId });
        foreach (var name in permissions)
        {
            var permission = new Permission { PermissionId = Guid.NewGuid(), Name = name };
            await Seed(permission, new RolePermission<Role>
            {
                RolePermissionId = Guid.NewGuid(), RoleId = role.RoleId, PermissionId = permission.PermissionId
            });
        }
        await PermissionCache.CacheUsers(Db);
        await PermissionCache.CacheRolePermissions(Db);
        await PermissionCache.CacheUserRoles(Db);
        await PermissionCache.CacheUserTeams(Db);
        await PermissionCache.CacheTeamRoles(Db);
    }
}
