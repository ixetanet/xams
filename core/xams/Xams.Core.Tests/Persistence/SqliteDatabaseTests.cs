using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Base;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

public sealed class SqliteDatabaseTests
{
    [Fact]
    public async Task SeparateDatabaseScopes_IsolateRecordsAndRestoreContextActivation()
    {
        using var firstDatabase = new TestDatabase();
        var id = Guid.NewGuid();
        await using (var writer = firstDatabase.CreateContext())
        {
            Assert.Equal(DbProvider.SQLite, writer.GetDbProvider());
            writer.Settings.Add(new Setting { SettingId = id, Name = "First database" });
            await writer.SaveChangesAsync();
        }

        using (var secondDatabase = new TestDatabase())
        {
            using var service = secondDatabase.CreateDataService();
            var db = service.GetDataRepository().GetDbContext<TestDbContext>();
            Assert.Empty(await db.Settings.ToListAsync());
            db.Settings.Add(new Setting { SettingId = id, Name = "Second database" });
            await db.SaveChangesAsync();
        }

        using var firstService = firstDatabase.CreateDataService();
        var firstReader = firstService.GetDataRepository().CreateNewDbContext<TestDbContext>();
        Assert.Equal("First database", (await firstReader.Settings.SingleAsync()).Name);
    }

    [Fact]
    public async Task SaveChanges_EnforcesForeignKeys()
    {
        using var database = new TestDatabase();
        await using var db = database.CreateContext();
        db.UserRoles.Add(new UserRole<User, Role>
        {
            UserRoleId = Guid.NewGuid(), UserId = Guid.NewGuid(), RoleId = Guid.NewGuid()
        });

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        var sqliteError = Assert.IsType<SqliteException>(error.InnerException);
        Assert.Equal(787, sqliteError.SqliteExtendedErrorCode); // SQLITE_CONSTRAINT_FOREIGNKEY
        await using var reader = database.CreateContext();
        Assert.Empty(await reader.UserRoles.ToListAsync());
    }

    [Fact]
    public async Task Dispose_DestroysTheInMemoryDatabase()
    {
        string connectionString;
        using (var database = new TestDatabase())
        {
            await using var db = database.CreateContext();
            connectionString = db.Database.GetConnectionString()!;
            Assert.True(await db.Database.CanConnectAsync());
            Assert.Empty(await db.Settings.ToListAsync());
        }

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Setting'";
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }
}
