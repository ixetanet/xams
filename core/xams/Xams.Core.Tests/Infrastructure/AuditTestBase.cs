using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Dtos.Data;
using Xams.Core.Entities;
using Xams.Core.Utils;

namespace Xams.Core.Tests.Infrastructure;

/// <summary>
/// Service tests with auditing enabled on every repository context. Each test configures the tables it audits;
/// the process-wide audit configuration is cleared again when the test ends. They run on the provider chosen by
/// XAMS_TEST_PROVIDER (see <see cref="TestProviders.Audit"/>).
/// </summary>
public abstract class AuditTestBase : ServiceTestBase
{
    protected AuditTestBase() : base(auditEnabled: true, TestProviders.Audit)
    {
        ResetAuditConfiguration();
    }

    /// <summary>
    /// Audits the table's operations, with every mapped field enabled for them except the excluded fields.
    /// </summary>
    protected void ConfigureAudit(string tableName, bool create = false, bool update = false, bool delete = false,
        params string[] excludedFields)
    {
        var auditInfo = new Cache.AuditInfo
        {
            IsCreateAuditEnabled = create,
            IsUpdateAuditEnabled = update,
            IsDeleteAuditEnabled = delete
        };
        var entityType = Db.Model.FindEntityType(Cache.Instance.GetTableMetadata(tableName).Type)!;
        foreach (var property in entityType.GetProperties().Where(x => x.PropertyInfo != null))
        {
            var enabled = !excludedFields.Contains(property.Name);
            auditInfo.FieldAuditInfos[property.Name] = new Cache.FieldAuditInfo
            {
                IsCreateAuditEnabled = enabled,
                IsUpdateAuditEnabled = enabled,
                IsDeleteAuditEnabled = enabled
            };
        }

        var tableAuditInfo = Cache.Instance.TableAuditInfo.ToDictionary(x => x.Key, x => x.Value);
        tableAuditInfo[tableName] = auditInfo;
        Cache.Instance.SetTableAuditInfo(tableAuditInfo);
    }

    /// <summary>
    /// Makes the database reject every audit record insert.
    /// </summary>
    protected async Task BlockAuditInserts()
    {
        await using var setup = CreateReader();
        switch (Provider)
        {
            case TestProvider.SqlServer:
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER block_audit ON [AuditHistory] AFTER INSERT AS THROW 50000, 'audit rejected', 1;");
                break;
            case TestProvider.Postgres:
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE FUNCTION block_audit() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'audit rejected'; END; $$ LANGUAGE plpgsql;");
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER block_audit BEFORE INSERT ON \"AuditHistory\" FOR EACH ROW EXECUTE FUNCTION block_audit();");
                break;
            default:
                await setup.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER block_audit BEFORE INSERT ON \"AuditHistory\" BEGIN SELECT RAISE(ABORT, 'audit rejected'); END;");
                break;
        }
    }

    protected static void ResetAuditConfiguration()
    {
        Cache.Instance.SetTableAuditInfo(new Dictionary<string, Cache.AuditInfo>());
        Cache.Instance.AuditRefreshTime = DateTime.MinValue;
    }

    /// <summary>
    /// Committed audit records for a table, with their details keyed by field name.
    /// </summary>
    protected async Task<List<AuditRow>> AuditRows(string tableName)
    {
        await using var reader = CreateReader();
        var histories = await reader.AuditHistories.AsNoTracking()
            .Where(x => x.TableName == tableName)
            .ToListAsync();
        var ids = histories.Select(x => x.AuditHistoryId).ToList();
        var details = (await reader.AuditHistoryDetails.AsNoTracking()
                .Where(x => ids.Contains(x.AuditHistoryId))
                .ToListAsync())
            .ToLookup(x => x.AuditHistoryId);
        return histories
            .OrderBy(x => x.CreatedDate)
            .Select(x => new AuditRow(x, details[x.AuditHistoryId].ToDictionary(d => d.FieldName!)))
            .ToList();
    }

    protected async Task<AuditRow> SingleAuditRow(string tableName, string operation)
    {
        return Xunit.Assert.Single(await AuditRows(tableName), x => x.History.Operation == operation);
    }

    /// <summary>
    /// Seeds a user with full access to the tables, like ServiceTestBase.Grant does for the caller.
    /// </summary>
    protected async Task GrantUser(Guid userId, string name, params string[] tables)
    {
        var role = new Role { RoleId = Guid.NewGuid(), Name = $"{name} role" };
        await Seed(new User { UserId = userId, Name = name, CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, role);
        await Seed(new UserRole<User, Role> { UserRoleId = Guid.NewGuid(), UserId = userId, RoleId = role.RoleId });
        foreach (var permissionName in tables.SelectMany(table =>
                     new[] { "READ", "CREATE", "UPDATE", "DELETE", "ASSIGN" }.Select(op =>
                         $"TABLE_{table}_{op}_SYSTEM")))
        {
            var permission = new Permission { PermissionId = Guid.NewGuid(), Name = permissionName };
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

    /// <summary>
    /// API input with values serialized the way the web endpoints receive them.
    /// </summary>
    protected static BatchInput ApiInput(string tableName, object fields)
    {
        return new BatchInput
        {
            tableName = tableName,
            fields = JsonSerializer.SerializeToElement(fields).EnumerateObject()
                .ToDictionary(x => x.Name, x => (dynamic)x.Value.Clone())
        };
    }

    public override void Dispose()
    {
        ResetAuditConfiguration();
        base.Dispose();
    }
}

public sealed record AuditRow(AuditHistory History, Dictionary<string, AuditHistoryDetail> Fields);
