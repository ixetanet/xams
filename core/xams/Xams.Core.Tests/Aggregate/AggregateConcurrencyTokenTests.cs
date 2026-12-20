using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Base;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests.Aggregate;

/// <summary>
/// EF concurrency tokens. The shared test model has none, so these tests build TestItem into their own model with a
/// token and drive the tree and the writer directly.
/// </summary>
[Collection(FrameworkTestCollection.Name)]
public sealed class AggregateConcurrencyTokenTests
{
    private static AggregateSection Section(ServiceQuery query) => new()
    {
        Query = query, Submitted = null, IsRecord = false, Options = new AggregateSectionOptions()
    };

    // EF puts a token in the UPDATE and DELETE WHERE clause, so the attached instance needs the value that was read
    [Fact]
    public async Task ConcurrencyToken_TheQueryLeavesOut_IsStillReadAndUsed()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new NoteTokenContext(connection);
        db.SetAuditEnabled(false);
        await db.Database.EnsureCreatedAsync();
        var edited = new TestItem { Name = "Edited", Note = "version-1" };
        var removed = new TestItem { Name = "Removed", Note = "version-1" };
        db.AddRange(edited, removed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var section = Section(new ServiceQuery(nameof(TestItem.TestItemId), nameof(TestItem.Name)).From(nameof(TestItem)));
        var errors = new List<AggregateError>();
        AggregateTree.Build(section, db.Model, new Dictionary<Type, AggregateTableRule>(), errors);
        Assert.Empty(errors);
        Assert.Contains(nameof(TestItem.Note), section.Root.ReadColumns);

        // What the scope read returns for each record
        Dictionary<string, object?> Read(TestItem item) =>
            section.Root.ReadColumns.ToDictionary(x => x, x => typeof(TestItem).GetProperty(x)!.GetValue(item));
        var update = new AggregateUpdate(nameof(TestItem), edited.TestItemId, typeof(TestItem), Read(edited),
            new() { [nameof(TestItem.Name)] = new AggregateFieldChange("Edited", "After") },
            section.Root.SettableProperties);
        var delete = new AggregateDelete(nameof(TestItem), removed.TestItemId, typeof(TestItem), Read(removed));

        await AggregateWriter.SaveAsync(db, new AggregateChangeSet([], [update], [delete]), Guid.NewGuid(),
            DateTime.UtcNow);

        var saved = await db.Set<TestItem>().AsNoTracking().SingleAsync();
        Assert.Equal((edited.TestItemId, "After"), (saved.TestItemId, saved.Name));
    }

    [Fact]
    public void ShadowConcurrencyToken_IsSetupError()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        using var db = new ShadowTokenContext(connection);
        var errors = new List<AggregateError>();

        AggregateTree.Build(Section(new ServiceQuery("*").From(nameof(TestItem))), db.Model, new Dictionary<Type, AggregateTableRule>(), errors);

        var error = Assert.Single(errors);
        Assert.Equal(AggregateErrorKind.Setup, error.Kind);
        Assert.Contains("Version", error.Message);
    }

    // EF caches a model per context type, so each model gets its own type
    private sealed class NoteTokenContext(SqliteConnection connection) : XamsDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            base.OnConfiguring(options);
            options.UseSqlite(connection);
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<TestItem>().Property(x => x.Note).IsConcurrencyToken();
        }
    }

    private sealed class ShadowTokenContext(SqliteConnection connection) : XamsDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            base.OnConfiguring(options);
            options.UseSqlite(connection);
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<TestItem>().Property<long>("Version").IsConcurrencyToken();
        }
    }
}
