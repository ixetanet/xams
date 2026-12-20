using System.Data.SqlTypes;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Services.Auditing;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

/// <summary>
/// Audit keys increase with time in the order each provider sorts them, so new rows go to the end of the key
/// indexes.
/// </summary>
[Collection(FrameworkTestCollection.Name)]
public sealed class AuditIdTests : AuditTestBase
{
    [Fact]
    public void Version7Ids_SortInTheOrderTheyAreCreated()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => AuditIds.NewVersion7()).ToList();

        // PostgreSQL compares uuid bytes in written order; SQLite and MySQL compare the text
        Assert.Equal(ids, ids.OrderBy(x => x.ToString(), StringComparer.Ordinal));
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, x => Assert.Equal(7, x.ToByteArray(bigEndian: true)[6] >> 4));
        Assert.All(ids, x => Assert.Equal(0b10, x.ToByteArray(bigEndian: true)[8] >> 6));
    }

    [Fact]
    public void SqlServerIds_SortInTheOrderTheyAreCreatedAsSqlServerComparesThem()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => AuditIds.NewSqlServerId()).ToList();

        Assert.Equal(ids, ids.OrderBy(x => new SqlGuid(x)));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task AuditRows_AreInCreationOrderByKey()
    {
        ConfigureAudit("TestItem", create: true);
        await using (var db = CreateStandaloneContext(auditEnabled: true))
        {
            for (var i = 0; i < 20; i++)
            {
                db.TestItems.Add(new TestItem { Name = $"Item {i:D2}" });
                await db.SaveChangesAsync();
            }
        }

        // Ordered by the database's own comparison of the keys
        await using var reader = CreateReader();
        var histories = await reader.AuditHistories.OrderBy(x => x.AuditHistoryId)
            .Select(x => new { x.AuditHistoryId, x.Name })
            .ToListAsync();
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"Item {i:D2}"), histories.Select(x => x.Name));
        var position = histories.Select((x, i) => (x.AuditHistoryId, i)).ToDictionary(x => x.AuditHistoryId, x => x.i);
        var detailOwners = await reader.AuditHistoryDetails.OrderBy(x => x.AuditHistoryDetailId)
            .Select(x => x.AuditHistoryId)
            .ToListAsync();
        Assert.Equal(detailOwners.Select(x => position[x]).Order(), detailOwners.Select(x => position[x]));
    }
}
