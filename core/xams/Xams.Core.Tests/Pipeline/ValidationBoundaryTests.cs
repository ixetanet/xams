using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ValidationBoundaryTests : PipelineTestBase
{
    public static IEnumerable<object[]> NumericBoundaries()
    {
        foreach (var field in new[] { "DecimalValue", "DoubleValue", "FloatValue", "LongValue", "NullableValue" })
        {
            yield return [field, -1, false];
            yield return [field, 0, true];
            yield return [field, 100, true];
            yield return [field, 101, false];
        }
    }

    [Theory]
    [MemberData(nameof(NumericBoundaries))]
    public async Task NumericRange_EnforcesBoundsForEachSupportedStorageType(string field, int value, bool allowed)
    {
        var entity = new TestNumberRecord();
        var property = typeof(TestNumberRecord).GetProperty(field)!;
        property.SetValue(entity, Convert.ChangeType(value, Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType, CultureInfo.InvariantCulture));
        var response = await ValidateCreate(entity);
        Assert.Equal(allowed, response.Succeeded);
        await using var reader = CreateReader();
        if (allowed)
        {
            var stored = await reader.TestNumberRecords.SingleAsync();
            Assert.Equal((decimal)value, Convert.ToDecimal(property.GetValue(stored), CultureInfo.InvariantCulture));
        }
        else
        {
            Assert.Contains("out of range", response.FriendlyMessage);
            Assert.Empty(await reader.TestNumberRecords.ToListAsync());
        }
    }

    [Fact]
    public async Task NullableNumber_AllowsAbsentValue()
    {
        var response = await ValidateCreate(new TestNumberRecord { NullableValue = null });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Null((await reader.TestNumberRecords.SingleAsync()).NullableValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task NonnullableString_RejectsMissingNameWithoutWriting(string? name)
    {
        var response = await ValidateCreate(new TestItem { Name = name! });
        Assert.False(response.Succeeded);
        Assert.Contains("required", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task ReadOnlyUpdate_CannotClearStoredValueWithExplicitNull()
    {
        var before = new TestItem { ServerValue = "protected" };
        await Seed(before);
        var changed = new TestItem { TestItemId = before.TestItemId, ServerValue = null };
        var response = await ValidateUpdate(changed, before, new() { ["ServerValue"] = null! });
        Assert.False(response.Succeeded);
        Assert.Contains("read-only", response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Equal("protected", (await reader.TestItems.SingleAsync()).ServerValue);
    }

    [Fact]
    public async Task ReadOnlyUpdate_AllowsUnchangedValueAlongsideEditableFields()
    {
        var before = new TestItem { ServerValue = "protected" };
        await Seed(before);
        var changed = new TestItem { TestItemId = before.TestItemId, ServerValue = before.ServerValue, Name = "Changed" };
        var response = await ValidateUpdate(changed, before, new() { ["ServerValue"] = before.ServerValue, ["Name"] = changed.Name });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        var stored = await reader.TestItems.SingleAsync();
        Assert.Equal("Changed", stored.Name);
        Assert.Equal("protected", stored.ServerValue);
    }

    [Fact]
    public async Task TypedServerUpdate_CanSetReadOnlyField()
    {
        var before = new TestItem { ServerValue = "before" };
        await Seed(before);
        var changed = new TestItem { TestItemId = before.TestItemId, ServerValue = "after" };
        var response = await ValidateUpdate(changed, before);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        await using var reader = CreateReader();
        Assert.Equal("after", (await reader.TestItems.SingleAsync()).ServerValue);
    }
}
