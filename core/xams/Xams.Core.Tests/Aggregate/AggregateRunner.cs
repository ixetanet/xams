using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xams.Core.Contexts;
using Xams.Core.Services;
using Xams.Core.Tests.Infrastructure;
using Xams.Core.Utils;
using Xunit;

namespace Xams.Core.Tests.Aggregate;

/// <summary>
/// Runs the round trip a Get/Save action pair makes: read a query inside an action, hand the JSON to the client,
/// then save the edited JSON inside another action. Each step uses its own DataService, like separate requests.
/// </summary>
internal sealed class AggregateRunner(Func<DataService<TestDbContext>> createService, Guid userId)
{
    /// <summary>The records a Get action would return for the query, as the client receives them.</summary>
    public async Task<JsonArray> Load(ServiceQuery query)
    {
        using var service = createService();
        JsonArray? rows = null;
        var response = await service.ExecuteTransaction(userId, async pipelineContext =>
        {
            var output = await new ActionServiceContext(pipelineContext).Read(query, bypassSecurity: true);
            rows = JsonNode.Parse(JsonSerializer.Serialize(output.results))!.AsArray();
            return ServiceResult.Success();
        });
        Assert.True(response.Succeeded, response.FriendlyMessage);
        return rows!;
    }

    /// <summary>Builds an updater inside a Save action and saves it.</summary>
    public Task<AggregateChangeSet> Save(Func<ActionServiceContext, AggregateUpdater> build) =>
        Run(context => build(context).SaveAsync());

    /// <summary>
    /// Runs code inside a Save action. An exception it throws rolls the action back and is rethrown here.
    /// </summary>
    public async Task<T> Run<T>(Func<ActionServiceContext, Task<T>> action)
    {
        using var service = createService();
        T result = default!;
        Exception? thrown = null;
        var response = await service.ExecuteTransaction(userId, async pipelineContext =>
        {
            try
            {
                result = await action(new ActionServiceContext(pipelineContext));
            }
            catch (Exception e)
            {
                thrown = e;
                throw;
            }

            return ServiceResult.Success();
        });

        if (thrown != null)
        {
            ExceptionDispatchInfo.Capture(thrown).Throw();
        }

        Assert.True(response.Succeeded, response.FriendlyMessage);
        return result;
    }

    public static JsonElement Json(JsonNode node) => JsonSerializer.SerializeToElement(node);

    public static JsonObject Find(JsonArray rows, string keyField, Guid id) =>
        rows.Select(x => x!.AsObject()).Single(x => (string?)x[keyField] == id.ToString());
}
