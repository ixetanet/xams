using Xunit;

namespace Xams.Core.Tests.Infrastructure;

// Cache.Instance is process-wide. Initialize it once and serialize tests that consume it.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FrameworkTestCollection : ICollectionFixture<FrameworkMetadataFixture>
{
    public const string Name = "Xams framework";
}

public sealed class FrameworkMetadataFixture : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        using var database = new TestDatabase();
        using var service = database.CreateDataService();
        // Exercise real discovery and attributes, without starting a web host or background jobs.
        // Auditing stays unconfigured; audit tests set and reset the configuration they need.
        await Cache.Initialize(service);
    }

    public Task DisposeAsync() => Task.CompletedTask;
}
