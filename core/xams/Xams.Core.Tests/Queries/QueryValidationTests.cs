using Xams.Core.Dtos.Data;
using Xams.Core.Tests.Infrastructure;
using Xunit;

namespace Xams.Core.Tests;

[Collection(FrameworkTestCollection.Name)]
public sealed class QueryValidationTests : FrameworkTestBase
{
    private static ReadInput Invalid(Action<ReadInput> configure)
    {
        var input = ItemsRead();
        configure(input);
        return input;
    }

    private static Join Join() => new()
    {
        fromTable = "TestItem", fromField = "TestCategoryId", toTable = "TestCategory",
        toField = "TestCategoryId", alias = "category", fields = ["Name"]
    };

    public static IEnumerable<object[]> RejectedRequests()
    {
        yield return ["null fields", Invalid(x => x.fields = null!), "No fields selected"];
        yield return ["empty fields", Invalid(x => x.fields = []), "No fields selected"];
        yield return ["mixed wildcard", Invalid(x => x.fields = ["*", "Name"]), "Wildcard"];
        yield return ["hidden projection", Invalid(x => x.fields = ["Secret"]), "hidden"];
        yield return ["queryable hidden projection", Invalid(x => x.fields = ["SearchToken"]), "hidden"];
        yield return ["hidden filter", Invalid(x => x.filters = [Filter("Secret", "==", "hidden")]), "hidden"];
        yield return ["nested hidden filter", Invalid(x => x.filters = [new() { logicalOperator = "AND", filters = [Filter("Secret", "==", "hidden")] }]), "hidden"];
        yield return ["invalid group", Invalid(x => x.filters = [new() { logicalOperator = "XOR", filters = [Filter("Score", "==", "10")] }]), "Logical Operator"];
        yield return ["nested invalid group", Invalid(x => x.filters = [new() { logicalOperator = "AND", filters = [new() { logicalOperator = "XOR", filters = [Filter("Score", "==", "10")] }] }]), "Logical Operator"];
        yield return ["group and leaf mixed", Invalid(x => x.filters = [new() { logicalOperator = "AND", field = "Name", value = "Alpha" }]), "Filter can only"];
        yield return ["missing order field", Invalid(x => x.orderBy = [new() { field = "Missing" }]), "Missing"];
        yield return ["unknown filter alias", Invalid(x => x.filters = [Filter("missing.Name", "==", "First")]), "Join missing"];
        yield return ["unknown join filter field", Invalid(x => { x.joins = [Join()]; x.filters = [Filter("category.Missing", "==", "First")]; }), "Missing"];
        yield return ["duplicate aliases", Invalid(x => x.joins = [Join(), Join()]), "Duplicate aliases"];
        yield return ["reserved alias", Invalid(x => { var join = Join(); join.alias = "system_tu"; x.joins = [join]; }), "reserved alias"];
        yield return ["invalid join type", Invalid(x => { var join = Join(); join.type = "cross"; x.joins = [join]; }), "Join type"];
        yield return ["invalid join source", Invalid(x => { var join = Join(); join.fromTable = "Missing"; x.joins = [join]; }), "does not exist"];
        yield return ["invalid join source field", Invalid(x => { var join = Join(); join.fromField = "Missing"; x.joins = [join]; }), "Missing"];
        yield return ["invalid join target field", Invalid(x => { var join = Join(); join.toField = "Missing"; x.joins = [join]; }), "Missing"];
        yield return ["invalid join projection", Invalid(x => { var join = Join(); join.fields = ["Missing"]; x.joins = [join]; }), "Missing"];
        yield return ["except missing source", Invalid(x => x.except = [new() { fromField = "", query = new() { tableName = "TestItem", fields = ["TestItemId"] } }]), "fromField"];
        yield return ["except multiple fields", Invalid(x => x.except = [new() { fromField = "TestItemId", query = new() { tableName = "TestItem", fields = ["TestItemId", "Name"] } }]), "only select one"];
        yield return ["except wildcard", Invalid(x => x.except = [new() { fromField = "TestItemId", query = new() { tableName = "TestItem", fields = ["*"] } }]), "cannot select all"];
        yield return ["except empty projection", Invalid(x => x.except = [new() { fromField = "TestItemId", query = new() { tableName = "TestItem", fields = [] } }]), "requires a field"];
    }

    [Theory]
    [MemberData(nameof(RejectedRequests))]
    public async Task MalformedOrForbiddenQuery_ReturnsFailureWithoutRows(string scenario, ReadInput input, string message)
    {
        await SeedItems();
        var response = await ReadRaw(input);
        Assert.False(response.Succeeded, scenario);
        Assert.Contains(message, response.FriendlyMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(response.Data);
    }
}
