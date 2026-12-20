using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xams.Core.Dtos.Data;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class MetadataContractTests : FrameworkTestBase
{
    private async Task<MetadataOutput> Metadata(string table = "TestItem")
    {
        var response = await Service.Metadata(new MetadataInput
        {
            method = "table_metadata", parameters = new() { ["tableName"] = JsonSerializer.SerializeToElement(table) }
        }, Guid.Empty);
        Assert.True(response.Succeeded, response.FriendlyMessage);
        return Assert.IsType<MetadataOutput>(response.Data);
    }

    [Fact]
    public async Task TableIdentity_UsesMappedNameAndEfPrimaryKey()
    {
        var metadata = await Metadata();
        Assert.Equal("TestItem", metadata.tableName);
        Assert.Equal(Db.Model.FindEntityType(typeof(TestItem))!.FindPrimaryKey()!.Properties.Single().Name, metadata.primaryKey);
        Assert.NotEqual(nameof(TestDbContext.TestItems), metadata.tableName);
    }

    [Fact]
    public async Task RequiredField_MetadataDistinguishesRequiredAndNullable()
    {
        var metadata = await Metadata();
        var name = Assert.Single(metadata.fields, x => x.name == "Name");
        Assert.True(name.isRequired);
        Assert.False(name.isNullable);
        var note = Assert.Single(metadata.fields, x => x.name == "Note");
        Assert.False(note.isRequired);
        Assert.True(note.isNullable);
    }

    [Fact]
    public async Task CharacterLimit_ExposesRuntimeValidationLimit()
    {
        Assert.Equal(20, (await Metadata()).fields.Single(x => x.name == "Name").characterLimit);
    }

    [Fact]
    public async Task NumericRange_ExposesInclusiveBounds()
    {
        Assert.Equal("0-100", (await Metadata()).fields.Single(x => x.name == "Score").numberRange);
    }

    [Fact]
    public async Task ReadOnlyAndCreateOnly_AreIndependentContracts()
    {
        var fields = (await Metadata()).fields;
        Assert.True(fields.Single(x => x.name == "ServerValue").isReadOnly);
        Assert.False(fields.Single(x => x.name == "ServerValue").isCreateOnly);
        Assert.True(fields.Single(x => x.name == "Code").isCreateOnly);
        Assert.False(fields.Single(x => x.name == "Code").isReadOnly);
    }

    [Fact]
    public async Task LookupMetadata_ResolvesRelatedTableKeyAndDisplayField()
    {
        var category = new TestCategory { Name = "Display label" };
        await Seed(category, new TestItem { TestCategoryId = category.TestCategoryId });
        var field = (await Metadata()).fields.Single(x => x.name == "TestCategoryId");
        Assert.Equal("TestCategory", field.lookupTable);
        Assert.Equal("TestCategoryId", field.lookupTablePrimaryKeyField);
        Assert.Equal("Name", field.lookupTableNameField);
        Assert.True(field.isNullable);
        var input = ItemsRead();
        input.fields = ["TestCategory"];
        Assert.Equal(category.Name, Row(Assert.Single((await Read(input)).results))["TestCategory"]);
    }

    [Theory]
    [InlineData("Secret")]
    [InlineData("SearchToken")]
    public async Task HiddenFields_AreExcludedFromMetadataEvenIfQueryable(string field)
    {
        Assert.DoesNotContain((await Metadata()).fields, x => x.name == field);
    }

    [Fact]
    public async Task SystemDiscriminator_IsAbsentFromClientMetadata()
    {
        Assert.DoesNotContain((await Metadata("User")).fields, x => x.name == "Discriminator");
    }

    [Fact]
    public async Task DisplayAttributes_ReachTableAndFieldMetadata()
    {
        var metadata = await Metadata("TestTrackedRecord");
        Assert.Equal("Tracked record", metadata.displayName);
        var name = metadata.fields.Single(x => x.name == "Name");
        Assert.Equal("Record name", name.displayName);
        Assert.Equal(1, name.order);
    }

    [Theory]
    [InlineData(null, "Parameters are required")]
    [InlineData("", "tableName is required")]
    [InlineData("Missing", "not found")]
    public async Task MetadataRequest_RejectsMissingOrUnknownTable(string? table, string message)
    {
        var response = await Service.Metadata(new MetadataInput
        {
            method = "table_metadata",
            parameters = table == null ? null : new() { ["tableName"] = JsonSerializer.SerializeToElement(table) }
        }, Guid.Empty);
        Assert.False(response.Succeeded);
        Assert.Contains(message, response.FriendlyMessage);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task MetadataRequest_RejectsMissingTableParameter()
    {
        var response = await Service.Metadata(new MetadataInput { method = "table_metadata", parameters = new() }, Guid.Empty);
        Assert.False(response.Succeeded);
        Assert.Contains("tableName is required", response.FriendlyMessage);
    }

    [Fact]
    public async Task MetadataRequest_RejectsUnknownMethod()
    {
        var response = await Service.Metadata(new MetadataInput { method = "unknown" }, Guid.Empty);
        Assert.False(response.Succeeded);
        Assert.Equal("Method not found.", response.FriendlyMessage);
    }
}
