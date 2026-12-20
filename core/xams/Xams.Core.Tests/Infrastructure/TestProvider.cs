using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Xams.Core.Tests.Infrastructure;

public enum TestProvider
{
    Sqlite,
    SqlServer,
    Postgres
}

internal static class TestProviders
{
    /// <summary>
    /// The provider audit tests run on. Set XAMS_TEST_PROVIDER to "sqlserver" or "postgres" and XAMS_TEST_CONNECTION
    /// to a connection string for the server (each test creates and drops its own database there). Otherwise they
    /// run on SQLite in memory, like the other tests.
    /// </summary>
    public static TestProvider Audit { get; } =
        Environment.GetEnvironmentVariable("XAMS_TEST_PROVIDER")?.ToLowerInvariant() switch
        {
            null or "" or "sqlite" => TestProvider.Sqlite,
            "sqlserver" => TestProvider.SqlServer,
            "postgres" => TestProvider.Postgres,
            var other => throw new InvalidOperationException($"Unknown XAMS_TEST_PROVIDER '{other}'.")
        };

    public static string ServerConnectionString =>
        Environment.GetEnvironmentVariable("XAMS_TEST_CONNECTION") ??
        throw new InvalidOperationException("Set XAMS_TEST_CONNECTION to run tests on a database server.");

    /// <summary>
    /// Configures a context for the test database's provider.
    /// </summary>
    public static DbContextOptionsBuilder UseTestDatabase(this DbContextOptionsBuilder optionsBuilder,
        TestProvider provider, string connectionString,
        Func<ExecutionStrategyDependencies, IExecutionStrategy>? executionStrategy = null)
    {
        switch (provider)
        {
            case TestProvider.SqlServer:
                optionsBuilder.UseSqlServer(connectionString, x => Configure(x));
                break;
            case TestProvider.Postgres:
                optionsBuilder.UseNpgsql(connectionString, x => Configure(x));
                break;
            default:
                optionsBuilder.UseSqlite(connectionString, x => Configure(x));
                break;
        }

        void Configure<TBuilder, TExtension>(RelationalDbContextOptionsBuilder<TBuilder, TExtension> builder)
            where TBuilder : RelationalDbContextOptionsBuilder<TBuilder, TExtension>
            where TExtension : RelationalOptionsExtension, new()
        {
            if (executionStrategy != null)
            {
                builder.ExecutionStrategy(executionStrategy);
            }
        }

        // A context type can be used with more than one provider in a run, so its model is cached per provider
        return optionsBuilder.ReplaceService<IModelCacheKeyFactory, ProviderModelCacheKeyFactory>();
    }

    private sealed class ProviderModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), context.Database.ProviderName, designTime);
    }
}
