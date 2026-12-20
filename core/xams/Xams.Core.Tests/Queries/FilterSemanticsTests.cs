using System.Globalization;
using System.Text.Json;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class FilterSemanticsTests : FrameworkTestBase
{
    [Fact]
    public async Task NullFilterWithNestedNumericFilter_KeepsParameterValuesAligned()
    {
        await Seed(new TestItem { Name = "Match", Score = 30 },
            new TestItem { Name = "Low", Score = 10 },
            new TestItem { Name = "Present", Score = 30, OptionalScore = 1 });
        var input = ItemsRead();
        input.filters = [Filter("OptionalScore", "==", null), new()
        {
            logicalOperator = "OR", filters = [Filter("Score", "==", "30"), Filter("Name", "==", "Absent")]
        }];
        Assert.Equal(["Match"], Names(await Read(input)));
    }
    [Theory]
    [InlineData("==", "Bravo")]
    [InlineData("!=", "Alpha,Alpine,Delta")]
    [InlineData(">", "Alpine,Delta")]
    [InlineData(">=", "Bravo,Alpine,Delta")]
    [InlineData("<", "Alpha")]
    [InlineData("<=", "Alpha,Bravo")]
    public async Task IntegerOperators_CompareStoredValues(string op, string expected)
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Score", op, "20")];
        Assert.Equal(expected.Split(','), Names(await Read(input)));
    }

    [Theory]
    [InlineData("==", null, "Absent")]
    [InlineData("!=", null, "Zero,Ten")]
    [InlineData("==", "0", "Zero")]
    [InlineData(">", "0", "Ten")]
    public async Task NullableNumbers_DistinguishNullZeroAndPositive(string op, string? value, string expected)
    {
        await Seed(new TestItem { Name = "Absent", Score = 1 },
            new TestItem { Name = "Zero", Score = 2, OptionalScore = 0 },
            new TestItem { Name = "Ten", Score = 3, OptionalScore = 10 });
        var input = ItemsRead();
        input.filters = [Filter("OptionalScore", op, value)];
        Assert.Equal(expected.Split(','), Names(await Read(input)));
    }

    [Theory]
    [InlineData("==", "2.5", "Middle")]
    [InlineData(">", "2.5", "High")]
    [InlineData("<=", "2.5", "Low,Middle")]
    public async Task DecimalOperators_PreserveFractionalPrecision(string op, string value, string expected)
    {
        await Seed(new TestItem { Name = "Low", Score = 1, Amount = 2.49m },
            new TestItem { Name = "Middle", Score = 2, Amount = 2.50m },
            new TestItem { Name = "High", Score = 3, Amount = 2.51m });
        var input = ItemsRead();
        input.filters = [Filter("Amount", op, value)];
        Assert.Equal(expected.Split(','), Names(await Read(input)));
    }

    [Theory]
    [InlineData("==", "Middle")]
    [InlineData("!=", "Before,After")]
    [InlineData(">", "After")]
    [InlineData(">=", "Middle,After")]
    [InlineData("<", "Before")]
    [InlineData("<=", "Before,Middle")]
    public async Task UtcTimestampOperators_CompareInstants(string op, string expected)
    {
        var middle = new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        await Seed(new TestItem { Name = "Before", Score = 1, CreatedOn = middle.AddSeconds(-1) },
            new TestItem { Name = "Middle", Score = 2, CreatedOn = middle },
            new TestItem { Name = "After", Score = 3, CreatedOn = middle.AddSeconds(1) });
        var input = ItemsRead();
        input.filters = [Filter("CreatedOn", op, middle.ToString("O"))];
        Assert.Equal(expected.Split(','), Names(await Read(input)));
    }

    [Fact]
    public async Task CalendarDateFilter_MatchesTimeOfDayWithinDate()
    {
        await Seed(new TestItem { Name = "Morning", Score = 1, CreatedOn = new(2025, 6, 15, 8, 0, 0) },
            new TestItem { Name = "Evening", Score = 2, CreatedOn = new(2025, 6, 15, 20, 0, 0) },
            new TestItem { Name = "Tomorrow", Score = 3, CreatedOn = new(2025, 6, 16) });
        var input = ItemsRead();
        input.filters = [Filter("CreatedOn", "==", "2025-06-15")];
        Assert.Equal(["Morning", "Evening"], Names(await Read(input)));
    }

    [Theory]
    [InlineData("==", true)]
    [InlineData("!=", false)]
    public async Task GuidFilters_SelectAndExcludeSpecifiedId(string op, bool match)
    {
        var items = await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("TestItemId", op, items[1].TestItemId.ToString())];
        Assert.Equal(match ? new[] { "Bravo" } : ["Alpha", "Alpine", "Delta"], Names(await Read(input)));
    }

    [Fact]
    public async Task MissingId_ReturnsEmptyResultWithZeroTotals()
    {
        await SeedItems();
        var input = ItemsRead();
        input.id = JsonSerializer.SerializeToElement(Guid.NewGuid());
        var output = await Read(input);
        Assert.Empty(output.results);
        Assert.Equal(0, output.totalResults);
        Assert.Equal(0, output.pages);
    }

    [Theory]
    [InlineData("==", "x' OR '1'='1")]
    [InlineData("contains", "\" OR true || \"")]
    public async Task StringFilter_TreatsQuerySyntaxAsLiteralData(string op, string value)
    {
        await Seed(new TestItem { Name = "Match", Note = value }, new TestItem { Name = "Control", Note = "unrelated" });
        var input = ItemsRead();
        input.filters = [Filter("Note", op, value)];
        Assert.Equal(["Match"], Names(await Read(input)));
    }

    [Theory]
    [InlineData("==", "Missing")]
    [InlineData("!=", "Literal,Value")]
    public async Task NullStringFilter_DistinguishesNullFromLiteralNull(string op, string expected)
    {
        await Seed(new TestItem { Name = "Missing", Score = 1 },
            new TestItem { Name = "Literal", Score = 2, Note = "null" },
            new TestItem { Name = "Value", Score = 3, Note = "text" });
        var input = ItemsRead();
        input.filters = [Filter("Note", op, null)];
        Assert.Equal(expected.Split(','), Names(await Read(input)));
    }

    [Fact]
    public async Task QueryableHiddenField_CanFilterWithoutBeingReturned()
    {
        await Seed(new TestItem { Name = "Match", SearchToken = "token" }, new TestItem { Name = "Other" });
        var input = ItemsRead();
        input.filters = [Filter("SearchToken", "==", "token")];
        Assert.Equal(["Match"], Names(await Read(input)));
    }

    [Fact]
    public async Task FalseBooleanFilter_DoesNotTreatFalseAsMissing()
    {
        await SeedItems();
        var input = ItemsRead();
        input.filters = [Filter("Active", "==", "false")];
        Assert.Equal(["Bravo", "Delta"], Names(await Read(input)));
    }

    [Fact]
    public async Task NegativeNumericFilter_UsesSignedComparison()
    {
        await Seed(new TestItem { Name = "Negative", Score = -1 }, new TestItem { Name = "Zero", Score = 0 });
        var input = ItemsRead();
        input.filters = [Filter("Score", "<", "0")];
        Assert.Equal(["Negative"], Names(await Read(input)));
    }

    [Fact]
    public async Task DecimalQuery_UsesInvariantWireValuesUnderFrenchCulture()
    {
        await Seed(new TestItem { Name = "Match", Amount = 12.5m }, new TestItem { Name = "Other", Amount = 125m });
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var input = new ServiceQuery("Name").From("TestItem").Where("Amount", "==", 12.5m).ToReadInput();
            Assert.Equal(["Match"], Names(await Read(input)));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
