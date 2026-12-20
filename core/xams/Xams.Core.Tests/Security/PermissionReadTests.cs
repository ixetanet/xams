using Xams.Core.Dtos.Data;
using Xams.Core.Entities;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class PermissionReadTests : FrameworkTestBase
{
    private async Task<(Guid userId, Guid teamId)> SeedOwnership()
    {
        var user = new User { UserId = Guid.NewGuid(), Name = "Caller" };
        var other = new User { UserId = Guid.NewGuid(), Name = "Other" };
        var team = new Team { TeamId = Guid.NewGuid(), Name = "Member team" };
        var outside = new Team { TeamId = Guid.NewGuid(), Name = "Outside team" };
        await Seed(user, other, team, outside);
        await Seed(new TeamUser<Team, User> { TeamUserId = Guid.NewGuid(), UserId = user.UserId, TeamId = team.TeamId });
        await Seed(
            new TestItem { Name = "Own", Score = 10, OwningUserId = user.UserId },
            new TestItem { Name = "Other", Score = 20, OwningUserId = other.UserId },
            new TestItem { Name = "Team", Score = 30, OwningTeamId = team.TeamId },
            new TestItem { Name = "Outside", Score = 40, OwningTeamId = outside.TeamId },
            new TestItem { Name = "Both", Score = 50, OwningUserId = user.UserId, OwningTeamId = team.TeamId },
            new TestItem { Name = "Unowned", Score = 60 });
        return (user.UserId, team.TeamId);
    }

    [Fact]
    public async Task UserPermission_ReturnsOnlyCallerOwnedItems()
    {
        var (userId, _) = await SeedOwnership();
        Assert.Equal(["Own", "Both"], Names(await Read(ItemsRead(), ["TABLE_TestItem_READ_USER"], userId)));
    }

    [Fact]
    public async Task TeamPermission_UnionsOwnAndMemberTeamItemsWithoutDuplicates()
    {
        var (userId, _) = await SeedOwnership();
        Assert.Equal(["Own", "Team", "Both"], Names(await Read(ItemsRead(), ["TABLE_TestItem_READ_TEAM"], userId)));
    }

    [Fact]
    public async Task SystemPermission_ReturnsAllOwnershipLevels()
    {
        var (userId, _) = await SeedOwnership();
        Assert.Equal(["Own", "Other", "Team", "Outside", "Both", "Unowned"],
            Names(await Read(ItemsRead(), ["TABLE_TestItem_READ_SYSTEM", "TABLE_TestItem_READ_USER"], userId)));
    }

    [Fact]
    public async Task MissingPermissions_ReturnsFailureWithoutData()
    {
        var (userId, _) = await SeedOwnership();
        var response = await ReadRaw(ItemsRead(), [], userId);
        Assert.False(response.Succeeded);
        Assert.Contains("Permissions are required", response.FriendlyMessage);
        Assert.Null(response.Data);
    }

    [Fact]
    public async Task UserTable_UserPermissionReturnsOnlyCaller()
    {
        var (userId, _) = await SeedOwnership();
        var output = await Read(new ReadInput { tableName = "User", fields = ["UserId", "Name"] },
            ["TABLE_User_READ_USER"], userId);
        Assert.Equal(userId, Row(Assert.Single(output.results))["UserId"]);
    }

    [Fact]
    public async Task TeamTable_TeamPermissionReturnsOnlyMemberships()
    {
        var (userId, teamId) = await SeedOwnership();
        var output = await Read(new ReadInput { tableName = "Team", fields = ["TeamId", "Name"] },
            ["TABLE_Team_READ_TEAM"], userId);
        Assert.Equal(teamId, Row(Assert.Single(output.results))["TeamId"]);
    }
}
