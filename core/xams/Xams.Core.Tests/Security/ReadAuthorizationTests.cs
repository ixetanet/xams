using System.Text.Json;
using Xams.Core.Dtos.Data;
using Xams.Core.Repositories;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class ReadAuthorizationTests : FrameworkTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinFilters_CannotQueryHiddenFields(bool nested)
    {
        await SeedItems();
        var hidden = Filter("Secret", "==", "hidden");
        var input = new ReadInput
        {
            tableName = "TestCategory", fields = ["Name"], joins = [new()
            {
                fromTable = "TestCategory", fromField = "TestCategoryId", toTable = "TestItem",
                toField = "TestCategoryId", alias = "item", fields = ["Name"],
                filters = nested ? [new() { logicalOperator = "AND", filters = [hidden] }] : [hidden]
            }]
        };
        var response = await ReadRaw(input);
        Assert.False(response.Succeeded);
        Assert.Contains("hidden", response.FriendlyMessage);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task ExplicitSecurityBypass_CoversRootAndJoinedTables()
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [new()
        {
            fromTable = "TestItem", fromField = "TestCategoryId", toTable = "TestCategory",
            toField = "TestCategoryId", alias = "category", fields = ["Name"]
        }];
        var response = await Repository.Read(Guid.Empty, input, new ReadOptions
        {
            Permissions = [], BypassSecurity = true, NewDataContext = true
        });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        Assert.Equal(["Alpha", "Bravo", "Alpine"], Names(response.Data!));
        Assert.Equal("First", Row(response.Data!.results[0])["category.Name"]);
    }
    [Theory]
    [InlineData("TABLE_TestCategory_READ_SYSTEM")]
    [InlineData("TABLE_TestItem_UPDATE_SYSTEM")]
    [InlineData("TABLE_TestItem_READ_INVALID")]
    public async Task UnrelatedOrInvalidPermission_CannotReadRootTable(string permission)
    {
        await SeedItems();
        var response = await ReadRaw(ItemsRead(), [permission]);
        Assert.False(response.Succeeded);
        Assert.Null(response.Data);
    }

    [Theory]
    [InlineData("inner")]
    [InlineData("left")]
    public async Task MissingJoinPermission_CannotExposeRelatedTable(string joinType)
    {
        await SeedItems();
        var input = ItemsRead();
        input.joins = [new() { fromTable = "TestItem", fromField = "TestCategoryId", toTable = "TestCategory",
            toField = "TestCategoryId", alias = "category", fields = ["Name"], type = joinType }];
        var response = await ReadRaw(input, ["TABLE_TestItem_READ_SYSTEM"]);
        Assert.False(response.Succeeded);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task UserScopedIdLookup_CannotReadAnotherUsersRecord()
    {
        var user = Guid.NewGuid();
        var other = new TestItem { OwningUserId = Guid.NewGuid() };
        await Seed(other);
        var input = ItemsRead();
        input.id = JsonSerializer.SerializeToElement(other.TestItemId);
        Assert.Empty((await Read(input, ["TABLE_TestItem_READ_USER"], user)).results);
    }

    [Fact]
    public async Task UserPermission_CustomOwnerFieldGrantsAccessWithoutPrimaryOwnership()
    {
        var user = Guid.NewGuid();
        await Seed(new TestTrackedRecord { Name = "Reviewed", ReviewerId = user },
            new TestTrackedRecord { Name = "Other", ReviewerId = Guid.NewGuid() });
        var input = new ReadInput { tableName = "TestTrackedRecord", fields = ["Name"] };
        Assert.Equal(["Reviewed"], Names(await Read(input, ["TABLE_TestTrackedRecord_READ_USER"], user)));
    }

    [Fact]
    public async Task UserPermission_OnUnownedTableDoesNotBorrowOtherTablesSystemPermission()
    {
        await Seed(new TestCategory { Name = "Restricted" });
        var input = new ReadInput { tableName = "TestCategory", fields = ["Name"] };
        Assert.Empty((await Read(input, ["TABLE_TestCategory_READ_USER", "TABLE_TestItem_READ_SYSTEM"], Guid.NewGuid())).results);
    }
}
