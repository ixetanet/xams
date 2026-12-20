using Microsoft.EntityFrameworkCore;
using Xams.Core.Base;
using Xams.Core.Entities;

namespace Xams.Core.Tests.Infrastructure;

public sealed class TestDbContext : XamsDbContext
{
    private readonly string _connectionString;
    private readonly TestProvider _provider;

    public DbSet<TestItem> TestItems { get; set; } = null!;
    public DbSet<TestCategory> TestCategories { get; set; } = null!;
    public DbSet<TestTrackedRecord> TestTrackedRecords { get; set; } = null!;
    public DbSet<TestNumberRecord> TestNumberRecords { get; set; } = null!;
    public DbSet<TestChild> TestChildren { get; set; } = null!;
    public DbSet<TestGrandchild> TestGrandchildren { get; set; } = null!;
    public DbSet<TestWorkflow> TestWorkflows { get; set; } = null!;
    public DbSet<TestBoard> TestBoards { get; set; } = null!;
    public DbSet<TestTag> TestTags { get; set; } = null!;
    public DbSet<TestBoardTag> TestBoardTags { get; set; } = null!;
    public DbSet<TestTitledRecord> TestTitledRecords { get; set; } = null!;
    public DbSet<TestComputedRecord> TestComputedRecords { get; set; } = null!;

    public TestDbContext() : this(TestDatabase.Current.ConnectionString, TestDatabase.Current.Provider,
        TestDatabase.CurrentAuditEnabled)
    {
    }

    internal TestDbContext(string connectionString, TestProvider provider, bool auditEnabled = false)
    {
        _connectionString = connectionString;
        _provider = provider;
        // Only audit tests opt in, so tests outside the serialized collection never read the shared audit cache.
        SetAuditEnabled(auditEnabled);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        if (_provider == TestProvider.SqlServer)
        {
            // Xams indexes Log.Properties, a text column, which SQL Server cannot index; Log is not under test here
            var log = modelBuilder.Entity<Log>().Metadata;
            log.RemoveIndex(log.FindIndex(log.FindProperty(nameof(Log.Properties))!)!);
        }

        modelBuilder.Entity<TestComputedRecord>().Property(x => x.Label)
            .HasComputedColumnSql(_provider == TestProvider.SqlServer ? "[Name] + '!'" : "\"Name\" || '!'",
                stored: true);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.UseTestDatabase(_provider, _connectionString).AddInterceptors(CommandLog.Interceptor);
    }
}
