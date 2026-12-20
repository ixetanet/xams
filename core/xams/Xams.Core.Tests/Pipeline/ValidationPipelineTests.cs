using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Dtos;
using Xams.Core.Pipeline;
using Xams.Core.Pipeline.Stages;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ValidationPipelineTests : FrameworkTestBase
{
    private PipelineContext Context(TestItem item, DataOperation operation, Dictionary<string, dynamic> fields,
        TestItem? before = null) => new()
    {
        TableName = nameof(TestItem), Entity = item, PreEntity = before, DataOperation = operation,
        Fields = fields, DataService = Service, DataRepository = Repository, TransactionBag = new()
    };

    private Task<Response<object?>> Create(TestItem item, Dictionary<string, dynamic>? fields = null)
    {
        var validate = new PipeValidateNonNullableProperties();
        var ui = new PipeUIServices();
        validate.SetNext(ui);
        ui.SetNext(new PipeEntityCreate());
        return validate.Execute(Context(item, DataOperation.Create, fields ?? new() { ["Name"] = item.Name }));
    }

    private Task<Response<object?>> Update(TestItem item, TestItem before, Dictionary<string, dynamic> fields)
    {
        var patch = new PipePatchEntity();
        var validate = new PipeValidateNonNullableProperties();
        var ui = new PipeUIServices();
        patch.SetNext(validate);
        validate.SetNext(ui);
        ui.SetNext(new PipeEntityUpdate());
        return patch.Execute(Context(item, DataOperation.Update, fields, before));
    }

    private async Task AssertRejectedCreate(TestItem item, string message)
    {
        var response = await Create(item);
        Assert.False(response.Succeeded);
        Assert.Contains(message, response.FriendlyMessage);
        Assert.Empty(await Db.TestItems.ToListAsync());
        Assert.Empty(Db.ChangeTracker.Entries());
    }

    [Fact]
    public Task RequiredField_RejectsWhitespaceBeforePersistence() =>
        AssertRejectedCreate(new TestItem { Name = "   " }, "Name is required");

    [Fact]
    public Task CharacterLimit_RejectsOverlongValueBeforePersistence() =>
        AssertRejectedCreate(new TestItem { Name = new string('x', 21) }, "character limit of 20");

    [Fact]
    public async Task CharacterLimit_AcceptsValueAtBoundary()
    {
        var item = new TestItem { Name = new string('x', 20) };
        var response = await Create(item);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Equal(item.Name, (await Db.TestItems.SingleAsync()).Name);
    }

    [Fact]
    public Task NumberRange_RejectsBelowMinimum() =>
        AssertRejectedCreate(new TestItem { Score = -1 }, "Score is out of range");

    [Fact]
    public Task NumberRange_RejectsAboveMaximum() =>
        AssertRejectedCreate(new TestItem { Score = 101 }, "Score is out of range");

    [Fact]
    public async Task NumberRange_AcceptsBothInclusiveBoundaries()
    {
        foreach (var score in new[] { 0, 100 })
        {
            var response = await Create(new TestItem { Score = score });
            Assert.True(response.Succeeded, response.FriendlyMessage);
        }
        Assert.Equal(new[] { 0, 100 }, await Db.TestItems.OrderBy(x => x.Score).Select(x => x.Score).ToArrayAsync());
    }

    [Fact]
    public async Task ReadOnlyField_RejectsApiCreate()
    {
        var item = new TestItem { ServerValue = "client value" };
        var response = await Create(item, new() { ["Name"] = item.Name, ["ServerValue"] = item.ServerValue });
        Assert.False(response.Succeeded);
        Assert.Contains("read-only and cannot be set", response.FriendlyMessage);
        Assert.Empty(await Db.TestItems.ToListAsync());
    }

    [Fact]
    public async Task ReadOnlyField_RejectsApiUpdateAndPreservesStoredValue()
    {
        var original = new TestItem { ServerValue = "server value" };
        await Seed(original);
        var changed = new TestItem { TestItemId = original.TestItemId, ServerValue = "client value" };
        var response = await Update(changed, original, new() { ["ServerValue"] = changed.ServerValue });
        Assert.False(response.Succeeded);
        Assert.Contains("read-only and cannot be modified", response.FriendlyMessage);
        Assert.Equal("server value", (await Db.TestItems.SingleAsync()).ServerValue);
    }

    [Fact]
    public async Task CreateOnlyField_RejectsApiUpdateAndPreservesStoredValue()
    {
        var original = new TestItem { Code = "original" };
        var created = await Create(original, new() { ["Name"] = original.Name, ["Code"] = original.Code });
        Assert.True(created.Succeeded, created.FriendlyMessage);
        var changed = new TestItem { TestItemId = original.TestItemId, Code = "changed" };
        var response = await Update(changed, original, new() { ["Code"] = changed.Code });
        Assert.False(response.Succeeded);
        Assert.Contains("cannot be modified after creation", response.FriendlyMessage);
        Assert.Equal("original", (await Db.TestItems.SingleAsync()).Code);
    }

    [Fact]
    public async Task PartialUpdate_PreservesOmittedFieldsAndClearsExplicitNull()
    {
        var original = new TestItem { Name = "Before", Score = 75, Active = true, Note = "Clear me", Code = "keep", ServerValue = "server" };
        await Seed(original);
        var changed = new TestItem { TestItemId = original.TestItemId, Name = "After", Note = null };
        var response = await Update(changed, original, new() { ["Name"] = "After", ["Note"] = null! });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        var stored = await Db.TestItems.SingleAsync();
        Assert.Equal("After", stored.Name);
        Assert.Null(stored.Note);
        Assert.Equal(75, stored.Score);
        Assert.True(stored.Active);
        Assert.Equal("keep", stored.Code);
        Assert.Equal("server", stored.ServerValue);
    }
}
