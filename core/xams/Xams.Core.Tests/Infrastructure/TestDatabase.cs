using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xams.Core.Entities;
using Xams.Core.Services;

namespace Xams.Core.Tests.Infrastructure;

/// <summary>
/// A database for one test: SQLite in memory, or a database created on a SQL Server or PostgreSQL server and
/// dropped when the test ends.
/// </summary>
internal sealed class TestDatabase : IDisposable
{
    // Repositories activate parameterless contexts; scope their database to the test's async flow.
    private static readonly AsyncLocal<TestDatabase?> CurrentScope = new();
    private readonly TestDatabase? _previousScope;
    private readonly SqliteConnection? _keepAliveConnection;
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly bool _auditEnabled;
    private bool _disposed;

    internal static TestDatabase Current => CurrentScope.Value
        ?? throw new InvalidOperationException("Create a TestDatabase before constructing a test context.");

    internal static bool CurrentAuditEnabled => CurrentScope.Value?._auditEnabled ?? false;

    public TestProvider Provider { get; }

    public string ConnectionString { get; }

    public TestDatabase(bool auditEnabled = false, TestProvider provider = TestProvider.Sqlite)
    {
        _auditEnabled = auditEnabled;
        Provider = provider;
        var name = $"xams_tests_{Guid.NewGuid():N}";
        ConnectionString = provider switch
        {
            TestProvider.SqlServer => new SqlConnectionStringBuilder(TestProviders.ServerConnectionString)
                { InitialCatalog = name }.ToString(),
            TestProvider.Postgres => new NpgsqlConnectionStringBuilder(TestProviders.ServerConnectionString)
                { Database = name }.ToString(),
            _ => new SqliteConnectionStringBuilder
            {
                DataSource = name,
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
                ForeignKeys = true,
                Pooling = false
            }.ToString()
        };

        _previousScope = CurrentScope.Value;
        try
        {
            if (provider == TestProvider.Sqlite)
            {
                // Keep the named database alive across independently opened repository connections.
                _keepAliveConnection = new SqliteConnection(ConnectionString);
                _keepAliveConnection.Open();
            }

            using var db = CreateContext();
            db.Database.EnsureCreated();
            CurrentScope.Value = this;
        }
        catch
        {
            _keepAliveConnection?.Dispose();
            _services.Dispose();
            throw;
        }
    }

    public TestDbContext CreateContext(bool auditEnabled = false) => new(ConnectionString, Provider, auditEnabled);

    public DataService<TestDbContext> CreateDataService() => new(
        NullLogger<DataService<TestDbContext, User, Team, Role, Setting>>.Instance, _services);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CurrentScope.Value = _previousScope;
        _services.Dispose();
        _keepAliveConnection?.Dispose();
        if (Provider == TestProvider.Sqlite)
        {
            return;
        }

        // Pooled connections would keep the database in use
        SqlConnection.ClearAllPools();
        NpgsqlConnection.ClearAllPools();
        using var db = CreateContext();
        db.Database.EnsureDeleted();
    }
}
