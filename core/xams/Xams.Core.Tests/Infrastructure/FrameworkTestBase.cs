using Xams.Core.Dtos;
using Xams.Core.Dtos.Data;
using Xams.Core.Repositories;
using Xams.Core.Services;
using Xunit;

namespace Xams.Core.Tests.Infrastructure;

public abstract class FrameworkTestBase : IDisposable
{
    protected TestDbContext Db => Repository.GetDbContext<TestDbContext>();
    protected DataRepository Repository => Service.GetDataRepository();
    protected DataService<TestDbContext> Service { get; }
    private readonly TestDatabase _database;

    protected TestDbContext CreateReader() => _database.CreateContext();

    protected TestProvider Provider => _database.Provider;

    /// <summary>
    /// A context created outside Xams (no DataService), like one resolved from dependency injection.
    /// </summary>
    protected TestDbContext CreateStandaloneContext(bool auditEnabled) => _database.CreateContext(auditEnabled);

    /// <summary>
    /// Another DataService on the same database, like a second request scope. A top-level operation disposes
    /// its service's DbContext, so a test that makes several such calls needs one service per call.
    /// </summary>
    protected DataService<TestDbContext> CreateService() => _database.CreateDataService();

    protected FrameworkTestBase() : this(false)
    {
    }

    protected FrameworkTestBase(bool auditEnabled, TestProvider provider = TestProvider.Sqlite)
    {
        _database = new TestDatabase(auditEnabled, provider);
        Service = _database.CreateDataService();
    }

    protected async Task Seed(params object[] entities)
    {
        Db.AddRange(entities);
        await Db.SaveChangesAsync();
    }

    protected async Task<TestItem[]> SeedItems()
    {
        var first = new TestCategory { Name = "First" };
        var second = new TestCategory { Name = "Second" };
        await Seed(first, second);
        TestItem[] items =
        [
            new() { Name = "Alpha", Score = 10, Active = true, TestCategoryId = first.TestCategoryId, Secret = "hidden" },
            new() { Name = "Bravo", Score = 20, Note = "two", TestCategoryId = first.TestCategoryId },
            new() { Name = "Alpine", Score = 30, Active = true, Note = "three", TestCategoryId = second.TestCategoryId },
            new() { Name = "Delta", Score = 40 }
        ];
        await Seed(items.Cast<object>().ToArray());
        return items;
    }

    protected static ReadInput ItemsRead() => new()
    {
        tableName = nameof(TestItem), fields = [nameof(TestItem.TestItemId), nameof(TestItem.Name), nameof(TestItem.Score)],
        orderBy = [new() { field = nameof(TestItem.Score), order = "asc" }]
    };

    protected Task<Response<ReadOutput>> ReadRaw(ReadInput input, string[]? permissions = null, Guid userId = default) =>
        Repository.Read(userId, input, new ReadOptions
        {
            Permissions = permissions ?? ["TABLE_TestItem_READ_SYSTEM", "TABLE_TestCategory_READ_SYSTEM"],
            NewDataContext = true
        });

    protected async Task<ReadOutput> Read(ReadInput input, string[]? permissions = null, Guid userId = default)
    {
        var response = await ReadRaw(input, permissions, userId);
        Assert.True(response.Succeeded, $"{response.FriendlyMessage}\n{response.LogMessage}");
        return Assert.IsType<ReadOutput>(response.Data);
    }

    protected static IDictionary<string, object?> Row(object row) => Assert.IsAssignableFrom<IDictionary<string, object?>>(row);
    protected static string[] Names(ReadOutput output) => output.results.Select(x => (string)Row(x)["Name"]!).ToArray();
    protected static Filter Filter(string field, string op, string? value) => new() { field = field, @operator = op, value = value };

    public virtual void Dispose()
    {
        Service.Dispose();
        _database.Dispose();
    }
}
