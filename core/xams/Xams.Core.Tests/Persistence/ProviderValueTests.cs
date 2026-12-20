using Microsoft.EntityFrameworkCore;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ProviderValueTests : FrameworkTestBase
{
    [Fact]
    public async Task UnicodeAndMultilineValues_RoundTripWithoutLoss()
    {
        const string value = "Café 日本語 🦋\nSecond line\tTabbed";
        var response = await Repository.Create(new TestItem { Note = value }, preventSave: false);
        Assert.True(response.Succeeded);
        await using var reader = CreateReader();
        Assert.Equal(value, (await reader.TestItems.SingleAsync()).Note);
    }

    [Fact]
    public async Task DecimalStorage_PreservesPrecisionBeyondDouble()
    {
        const decimal amount = 0.1234567890123456789012345678m;
        Assert.True((await Repository.Create(new TestItem { Amount = amount }, preventSave: false)).Succeeded);
        await using var reader = CreateReader();
        Assert.Equal(amount, (await reader.TestItems.SingleAsync()).Amount);
    }

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    public async Task LongStorage_PreservesFullSignedRange(long value)
    {
        Assert.True((await Repository.Create(new TestNumberRecord { LongValue = value }, preventSave: false)).Succeeded);
        await using var reader = CreateReader();
        Assert.Equal(value, (await reader.TestNumberRecords.SingleAsync()).LongValue);
    }

    [Fact]
    public async Task RepositoryRead_NormalizesSqliteDateKindToUtc()
    {
        var timestamp = new DateTime(2025, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        await Seed(new TestItem { CreatedOn = timestamp });
        var input = ItemsRead();
        input.fields = ["CreatedOn"];
        var output = await Read(input);
        var returned = Assert.IsType<DateTime>(Row(Assert.Single(output.results))["CreatedOn"]);
        Assert.Equal(DateTimeKind.Utc, returned.Kind);
        Assert.Equal(timestamp, returned);
    }

    [Fact]
    public async Task ClearingNullableForeignKey_PreservesPrincipalAndDependent()
    {
        var category = new TestCategory();
        var item = new TestItem { TestCategoryId = category.TestCategoryId };
        await Seed(category, item);
        item.TestCategoryId = null;
        // Seeding fixes up the navigation; clear both sides of the detached relationship.
        item.TestCategory = null;
        Assert.True((await Repository.Update(item, preventSave: false)).Succeeded);
        await using var reader = CreateReader();
        Assert.Null((await reader.TestItems.SingleAsync()).TestCategoryId);
        Assert.Equal(category.TestCategoryId, (await reader.TestCategories.SingleAsync()).TestCategoryId);
    }
}
