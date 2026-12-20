using Microsoft.EntityFrameworkCore;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class SqliteTransactionLifecycleTests : FrameworkTestBase
{
    private async Task SeedOutsideRepository()
    {
        await using var setup = CreateReader();
        setup.TestItems.Add(new TestItem { Name = "Original" });
        await setup.SaveChangesAsync();
    }

    private Task Rename(string name) => Db.ExecuteRawSql(
        "UPDATE \"TestItem\" SET \"Name\" = @name", new() { ["name"] = name });

    [Fact]
    public async Task RawSqlOnlyTransaction_CommitsWithoutEfSaveChanges()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        await Rename("Committed");
        await Repository.CommitTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await using var reader = CreateReader();
        Assert.Equal("Committed", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task RawSqlOnlyTransaction_RollsBackWithoutEfSaveChanges()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        await Rename("Discarded");
        await Repository.RollbackTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task ExecuteUpdateOnlyTransaction_CommitsSetBasedWrite()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        Assert.Equal(1, await Db.TestItems.ExecuteUpdateAsync(x => x.SetProperty(i => i.Score, 73)));
        await Repository.CommitTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await using var reader = CreateReader();
        Assert.Equal(73, (await reader.TestItems.SingleAsync()).Score);
    }

    [Fact]
    public async Task ExecuteDeleteOnlyTransaction_RestoresDeletedRowsOnRollback()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        Assert.Equal(1, await Db.TestItems.ExecuteDeleteAsync());
        await Repository.RollbackTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task BeginTwice_ReusesActiveTransactionAndRollsBackAllWrites()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        var transaction = Db.Database.CurrentTransaction;
        await Rename("First");
        await Repository.BeginTransaction();
        Assert.Same(transaction, Db.Database.CurrentTransaction);
        await Rename("Second");
        await Repository.RollbackTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task CommitThenBegin_CreatesIndependentTransaction()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        await Rename("Committed");
        await Repository.CommitTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await Repository.BeginTransaction();
        await Rename("Discarded");
        await Repository.RollbackTransaction();
        await using var reader = CreateReader();
        Assert.Equal("Committed", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task RollbackThenBegin_CanCommitSubsequentWrite()
    {
        await SeedOutsideRepository();
        await Repository.BeginTransaction();
        await Rename("Discarded");
        await Repository.RollbackTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await Repository.BeginTransaction();
        await Rename("Committed");
        await Repository.CommitTransaction();
        await using var reader = CreateReader();
        Assert.Equal("Committed", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task CommitWithoutTransaction_DoesNotAffectExistingData()
    {
        await SeedOutsideRepository();
        await Repository.CommitTransaction();
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task RollbackWithoutTransaction_DoesNotUndoAutoCommittedData()
    {
        await SeedOutsideRepository();
        await Rename("Auto committed");
        await Repository.RollbackTransaction();
        await using var reader = CreateReader();
        Assert.Equal("Auto committed", (await reader.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public async Task EmptyTransaction_CommitReleasesConnectionForNextTransaction()
    {
        await Repository.BeginTransaction();
        await Repository.CommitTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await Repository.BeginTransaction();
        var response = await Repository.Create(new TestItem(), preventSave: false);
        Assert.True(response.Succeeded);
        await Repository.CommitTransaction();
        await using var reader = CreateReader();
        Assert.Single(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task FailedFirstSave_RollbackEndsTransactionWithoutPriorSuccessfulSave()
    {
        await Repository.BeginTransaction();
        await Assert.ThrowsAsync<DbUpdateException>(() => Repository.Create(
            new TestItem { TestCategoryId = Guid.NewGuid() }, preventSave: false));
        await Repository.RollbackTransaction();
        Assert.Null(Db.Database.CurrentTransaction);
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task RawSqlParameters_PreserveQuotesAndDatabaseNull()
    {
        await SeedOutsideRepository();
        const string literal = "a'\"; -- text";
        await Db.ExecuteRawSql("UPDATE \"TestItem\" SET \"Name\" = @name, \"Note\" = @note",
            new() { ["name"] = literal, ["note"] = null });
        await using var reader = CreateReader();
        var stored = await reader.TestItems.SingleAsync();
        Assert.Equal(literal, stored.Name);
        Assert.Null(stored.Note);
    }
}
