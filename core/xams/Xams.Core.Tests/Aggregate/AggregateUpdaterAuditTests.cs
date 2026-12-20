using System.Text.Json.Nodes;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;
using static Xams.Core.Tests.Aggregate.AggregateRunner;

namespace Xams.Core.Tests.Aggregate;

[Collection(FrameworkTestCollection.Name)]
public sealed class AggregateUpdaterAuditTests : AuditTestBase
{
    private static ServiceQuery Items() => new ServiceQuery("*").Top(1000).From(nameof(TestItem))
        .LeftJoin("TestItem.TestItemId", "TestChild.TestItemId", "child", ["*"])
        .Denormalize();

    private async Task<JsonArray> SeedAndEdit(AggregateRunner run)
    {
        await Grant();
        ConfigureAudit(nameof(TestItem), update: true);
        ConfigureAudit(nameof(TestChild), delete: true);
        var item = new TestItem { Name = "Before", Note = "Same" };
        await Seed(item, new TestChild { Name = "Doomed", TestItemId = item.TestItemId });

        var rows = await run.Load(Items());
        rows[0]!["Name"] = "After";
        rows[0]!["child"] = new JsonArray();
        return rows;
    }

    [Fact]
    public async Task UpdatesAndDeletes_AreAuditedWithTheStoredOldValues()
    {
        var run = new AggregateRunner(CreateService, CallerId);
        var rows = await SeedAndEdit(run);

        await run.Save(context => new AggregateUpdater(context).Collection(Items(), Json(rows)));

        // The save attaches key-only instances; the audit still reads old values from the database
        var update = await SingleAuditRow(nameof(TestItem), "Update");
        Assert.Equal(["Name"], update.Fields.Keys);
        Assert.Equal(("Before", "After"), (update.Fields["Name"].OldValue, update.Fields["Name"].NewValue));
        var delete = await SingleAuditRow(nameof(TestChild), "Delete");
        Assert.Equal("Doomed", delete.History.Name);
        Assert.Equal("Doomed", delete.Fields["Name"].OldValue);
    }

    [Fact]
    public async Task AuditDisabledOnTheDbContext_RecordsNothing()
    {
        var run = new AggregateRunner(CreateService, CallerId);
        var rows = await SeedAndEdit(run);

        await run.Save(context =>
        {
            context.GetDbContext<TestDbContext>().SetAuditEnabled(false);
            return new AggregateUpdater(context).Collection(Items(), Json(rows));
        });

        Assert.Empty(await AuditRows(nameof(TestItem)));
        Assert.Empty(await AuditRows(nameof(TestChild)));
    }
}
