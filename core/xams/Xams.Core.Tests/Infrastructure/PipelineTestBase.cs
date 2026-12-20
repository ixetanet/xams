using Xams.Core.Attributes;
using Xams.Core.Base;
using Xams.Core.Dtos;
using Xams.Core.Pipeline;
using Xams.Core.Pipeline.Stages;
using Xams.Core.Utils;

namespace Xams.Core.Tests.Infrastructure;

public abstract class PipelineTestBase : FrameworkTestBase
{
    protected PipelineTestBase()
    {
    }

    protected PipelineTestBase(bool auditEnabled, TestProvider provider = TestProvider.Sqlite)
        : base(auditEnabled, provider)
    {
    }

    protected PipelineContext Context(object? entity, DataOperation operation = DataOperation.Create,
        object? before = null, Dictionary<string, dynamic>? fields = null, Guid userId = default) => new()
    {
        TableName = entity?.Metadata().TableName ?? nameof(TestItem), Entity = entity, PreEntity = before,
        DataOperation = operation, Fields = fields, DataService = Service, DataRepository = Repository,
        UserId = userId, TransactionBag = new()
    };

    protected static Task<Response<object?>> Run(PipelineContext context, params BasePipelineStage[] stages)
    {
        for (var i = 0; i < stages.Length - 1; i++) stages[i].SetNext(stages[i + 1]);
        return stages[0].Execute(context);
    }

    protected Task<Response<object?>> ValidateCreate(object entity, Dictionary<string, dynamic>? fields = null) =>
        Run(Context(entity, fields: fields), new PipeValidateNonNullableProperties(), new PipeUIServices(), new PipeEntityCreate());

    protected Task<Response<object?>> ValidateUpdate(object entity, object before, Dictionary<string, dynamic>? fields = null) =>
        Run(Context(entity, DataOperation.Update, before, fields), new PipePatchEntity(),
            new PipeValidateNonNullableProperties(), new PipeUIServices(), new PipeEntityUpdate());
}
