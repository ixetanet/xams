using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Dtos;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class AuditProtectionTests : AuditTestBase
{
    private static AuditHistory NewHistory(string name, Guid? id = null) => new()
    {
        AuditHistoryId = id ?? Guid.NewGuid(), Name = name, Operation = "Create", TableName = "TestItem",
        CreatedDate = DateTime.UtcNow, TransactionId = Guid.NewGuid()
    };

    // API creates and updates are already stopped because every AuditHistory field is read-only;
    // service logic is not subject to that check
    [Theory]
    [InlineData(DataOperation.Create)]
    [InlineData(DataOperation.Update)]
    [InlineData(DataOperation.Delete)]
    public async Task AuditHistory_CannotBeChangedByServiceLogic(DataOperation operation)
    {
        await GrantTables("AuditHistory");
        var history = NewHistory("Original");
        await Seed(history);
        var forged = NewHistory("Forged", operation == DataOperation.Create ? null : history.AuditHistoryId);

        Func<Task> change = operation switch
        {
            DataOperation.Create => () => Service.Create(CallerId, forged),
            DataOperation.Update => () => Service.Update(CallerId, forged),
            _ => () => Service.Delete(CallerId, forged)
        };

        var error = await Assert.ThrowsAsync<Exception>(change);
        Assert.Equal("Cannot Create, Update or Delete Audit History", error.Message);
        await using var reader = CreateReader();
        Assert.Equal("Original", (await reader.AuditHistories.SingleAsync()).Name);
    }

    [Fact]
    public async Task AuditHistory_CannotBeDeletedThroughTheApi()
    {
        await GrantTables("AuditHistory");
        var history = NewHistory("Original");
        await Seed(history);

        var response = await Service.Delete(CallerId, ApiInput("AuditHistory", new { history.AuditHistoryId }));

        Assert.False(response.Succeeded);
        Assert.Equal("Cannot Create, Update or Delete Audit History", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Single(await reader.AuditHistories.ToListAsync());
    }

    [Fact]
    public async Task AuditHistoryDetail_CannotBeChangedThroughTheApi()
    {
        await GrantTables("AuditHistoryDetail");
        var history = new AuditHistory
        {
            AuditHistoryId = Guid.NewGuid(), Name = "Row", Operation = "Update", CreatedDate = DateTime.UtcNow
        };
        var detail = new AuditHistoryDetail
        {
            AuditHistoryDetailId = Guid.NewGuid(), AuditHistoryId = history.AuditHistoryId, FieldName = "Name",
            OldValue = "Before"
        };
        await Seed(history, detail);

        var response = await Service.Update(CallerId, ApiInput("AuditHistoryDetail",
            new { detail.AuditHistoryDetailId, OldValue = "Forged" }));

        Assert.False(response.Succeeded);
        await using var reader = CreateReader();
        Assert.Equal("Before", (await reader.AuditHistoryDetails.SingleAsync()).OldValue);
    }

    private async Task<(Audit Audit, AuditField Field)> SeedAuditField()
    {
        await GrantTables("AuditField");
        var audit = new Audit { AuditId = Guid.NewGuid(), Name = "TestItem" };
        var field = new AuditField { AuditFieldId = Guid.NewGuid(), AuditId = audit.AuditId, Name = "Name" };
        await Seed(audit);
        await Seed(field);
        return (audit, field);
    }

    [Fact]
    public async Task AuditField_CannotBeCreatedThroughTheApi()
    {
        var (audit, _) = await SeedAuditField();

        var response = await Service.Create(CallerId, ApiInput("AuditField", new { audit.AuditId, Name = "Forged" }));

        Assert.False(response.Succeeded);
        Assert.Contains("cannot be created", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Single(await reader.AuditFields.ToListAsync());
    }

    [Fact]
    public async Task AuditField_CannotBeRenamed()
    {
        var (_, field) = await SeedAuditField();

        var response = await Service.Update(CallerId, ApiInput("AuditField", new { field.AuditFieldId, Name = "Score" }));

        Assert.False(response.Succeeded);
        await using var reader = CreateReader();
        Assert.Equal("Name", (await reader.AuditFields.SingleAsync()).Name);
    }

    [Fact]
    public async Task AuditField_FlagsCanBeChanged()
    {
        var (_, field) = await SeedAuditField();

        var response = await Service.Update(CallerId, ApiInput("AuditField", new { field.AuditFieldId, IsUpdate = true }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.True((await reader.AuditFields.SingleAsync()).IsUpdate);
    }

    [Fact]
    public async Task DeletingAUser_KeepsTheirNameOnAuditHistory()
    {
        await GrantTables("User");
        var departedId = Guid.NewGuid();
        await Seed(new User { UserId = departedId, Name = "Departed", CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        ConfigureAudit("TestItem", create: true);
        var change = await Service.ExecuteTransaction(departedId, async _ =>
        {
            Db.TestItems.Add(new TestItem { Name = "Theirs" });
            await Db.SaveChangesAsync();
            return ServiceResult.Success();
        });
        Assert.True(change.Succeeded, change.FriendlyMessage);

        using var service = CreateService();
        Response<object?> response = await service.Delete(CallerId, ApiInput("User", new { UserId = departedId }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        var history = (await SingleAuditRow("TestItem", "Create")).History;
        Assert.Null(history.UserId);
        Assert.Equal("Departed", history.UserName);
    }

    [Fact]
    public async Task DeletingAUser_KeepsTheirNameOnHistoryWrittenBeforeUserNameExisted()
    {
        await GrantTables("User");
        var legacyUserId = Guid.NewGuid();
        await Seed(new User { UserId = legacyUserId, Name = "Legacy", CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        var otherUserId = Guid.NewGuid();
        await Seed(new User { UserId = otherUserId, Name = "Other", CreatedDate = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        await Seed(
            new AuditHistory
            {
                AuditHistoryId = Guid.NewGuid(), Name = "Legacy row", Operation = "Create", TableName = "TestItem",
                UserId = legacyUserId, UserName = null, CreatedDate = DateTime.UtcNow.AddDays(-1),
                TransactionId = Guid.NewGuid()
            },
            new AuditHistory
            {
                AuditHistoryId = Guid.NewGuid(), Name = "Other row", Operation = "Create", TableName = "TestItem",
                UserId = otherUserId, UserName = null, CreatedDate = DateTime.UtcNow.AddDays(-1),
                TransactionId = Guid.NewGuid()
            });

        var response = await Service.Delete(CallerId, ApiInput("User", new { UserId = legacyUserId }));

        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var legacy = await reader.AuditHistories.SingleAsync(x => x.Name == "Legacy row");
        Assert.Null(legacy.UserId);
        Assert.Equal("Legacy", legacy.UserName);
        // Other users' history is untouched
        var other = await reader.AuditHistories.SingleAsync(x => x.Name == "Other row");
        Assert.Equal((otherUserId, (string?)null), (other.UserId!.Value, other.UserName));
    }
}
