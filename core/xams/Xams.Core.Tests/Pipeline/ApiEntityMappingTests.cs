using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Attributes;
using Xams.Core.Dtos.Data;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ApiEntityMappingTests : PipelineTestBase
{
    private async Task<TestItem> MapAndCreate(Dictionary<string, dynamic> fields)
    {
        var mapped = EntityUtil.GetEntity(new Input { tableName = "TestItem", fields = fields },
            DataOperation.Create, out var error);
        Assert.True(mapped.Succeeded, error);
        var item = Assert.IsType<TestItem>(mapped.Data);
        var created = await ValidateCreate(item, fields);
        Assert.True(created.Succeeded, created.FriendlyMessage);
        await using var reader = CreateReader();
        return await reader.TestItems.SingleAsync();
    }

    [Fact]
    public async Task JsonNumber_MapsIntegerAndPersistsValue()
    {
        Assert.Equal(42, (await MapAndCreate(new() { ["Score"] = JsonSerializer.SerializeToElement(42) })).Score);
    }

    [Fact]
    public async Task JsonBoolean_MapsSubmittedValueInsteadOfEntityDefault()
    {
        Assert.True((await MapAndCreate(new() { ["Active"] = JsonSerializer.SerializeToElement(true) })).Active);
    }

    [Fact]
    public async Task DecimalString_PreservesFractionalDigits()
    {
        Assert.Equal(12.125m, (await MapAndCreate(new() { ["Amount"] = "12.125" })).Amount);
    }

    [Fact]
    public async Task WhitespaceString_IsTrimmedBeforePersistence()
    {
        Assert.Equal("Trimmed", (await MapAndCreate(new() { ["Name"] = "  Trimmed  " })).Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task NullableNumber_MapsEmptyInputToNull(string? value)
    {
        Assert.Null((await MapAndCreate(new() { ["OptionalScore"] = value! })).OptionalScore);
    }

    [Fact]
    public async Task NullableGuid_MapsEmptyInputToNull()
    {
        Assert.Null((await MapAndCreate(new() { ["TestCategoryId"] = "" })).TestCategoryId);
    }

    [Fact]
    public async Task GuidPrimaryKey_PreservesSubmittedIdentity()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, (await MapAndCreate(new() { ["TestItemId"] = JsonSerializer.SerializeToElement(id) })).TestItemId);
    }

    [Fact]
    public async Task OffsetTimestamp_NormalizesStoredValueToUtc()
    {
        var stored = await MapAndCreate(new() { ["CreatedOn"] = "2025-06-15T08:00:00-04:00" });
        Assert.Equal(new DateTime(2025, 6, 15, 12, 0, 0), stored.CreatedOn);
    }

    [Fact]
    public async Task RelatedDisplayValue_IsIgnoredWhenForeignKeyIsSubmitted()
    {
        var category = new TestCategory { Name = "Real category" };
        await Seed(category);
        var stored = await MapAndCreate(new() { ["TestCategoryId"] = category.TestCategoryId.ToString(), ["TestCategory"] = "Display only" });
        Assert.Equal(category.TestCategoryId, stored.TestCategoryId);
    }

    [Fact]
    public async Task ClientUiFields_DoNotBecomeEntityProperties()
    {
        var stored = await MapAndCreate(new() { ["Name"] = "Kept", ["_ui_info_"] = new { canDelete = true }, ["_parameters_"] = new { token = "x" } });
        Assert.Equal("Kept", stored.Name);
        Assert.Single(await Db.TestItems.ToListAsync());
    }

    [Theory]
    [InlineData("Score", "2147483648")]
    [InlineData("Score", "not a number")]
    [InlineData("Active", "not a boolean")]
    [InlineData("CreatedOn", "not a date")]
    public async Task InvalidTypedValue_ReturnsMappingFailureWithoutPersistence(string field, string value)
    {
        var response = EntityUtil.GetEntity(new Input { tableName = "TestItem", fields = new() { [field] = value } },
            DataOperation.Create, out var error);
        Assert.False(response.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(error));
        await using var reader = CreateReader();
        Assert.Empty(await reader.TestItems.ToListAsync());
    }

    [Fact]
    public async Task DecimalMapping_UsesInvariantWireFormatUnderFrenchCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var stored = await MapAndCreate(new() { ["Amount"] = "12.5" });
            Assert.Equal(12.5m, stored.Amount);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
