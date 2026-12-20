using System.ComponentModel.DataAnnotations.Schema;
using Xams.Core.Attributes;
using Xams.Core.Contexts;
using Xams.Core.Dtos;
using Xams.Core.Interfaces;
using Xams.Core.Utils;

namespace Xams.Core.Tests.Infrastructure;

[Table(nameof(TestWorkflow))]
public sealed class TestWorkflow
{
    public Guid TestWorkflowId { get; set; } = Guid.NewGuid();
    [UIRequired] public string Name { get; set; } = "Workflow";
    public int Counter { get; set; }
    public string? PreviousName { get; set; }
    public string? HookStamp { get; set; }
}

[ServiceLogic(nameof(TestWorkflow), DataOperation.Create | DataOperation.Update | DataOperation.Delete,
    LogicStage.PreValidation | LogicStage.PreOperation | LogicStage.PostOperation)]
public sealed class WorkflowTestHook : IServiceLogic
{
    public async Task<Response<object?>> Execute(ServiceContext context)
    {
        if (!context.TransactionBag.TryGetValue("HookTrace", out var existing))
            context.TransactionBag["HookTrace"] = existing = new List<string>();
        ((List<string>)existing).Add($"{context.DataOperation}:{context.LogicStage}");
        var item = context.GetEntity<TestWorkflow>();
        if (context.LogicStage == LogicStage.PreValidation && context.DataOperation != DataOperation.Delete)
            item.Name = item.Name.Trim();

        if (context.LogicStage == LogicStage.PreOperation)
        {
            if (item.Name == "reject") return ServiceResult.Error("Hook rejected");
            if (item.Name == "throw") throw new InvalidOperationException("Hook threw");
            if (context.DataOperation == DataOperation.Update)
                item.PreviousName = context.GetPreEntity<TestWorkflow>().Name;
        }

        if (context.LogicStage == LogicStage.PostOperation && context.DataOperation != DataOperation.Delete)
        {
            if (item.Name == "postfail") return ServiceResult.Error("Post hook rejected");
            item.HookStamp = $"{context.DataOperation}:{context.ExecutingUserId}";
            var db = context.GetDbContext<TestDbContext>();
            db.Update(item);
            await db.SaveChangesAsync();
        }
        return ServiceResult.Success();
    }
}

[Table(nameof(TestBoard))]
public sealed class TestBoard
{
    public Guid TestBoardId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Board";
    [UIMultiSelect(nameof(TestBoardTag.TestBoardId), nameof(TestBoardTag.TestTagId))]
    public ICollection<TestBoardTag> Tags { get; set; } = new List<TestBoardTag>();
}

[Table(nameof(TestTag))]
public sealed class TestTag
{
    public Guid TestTagId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Tag";
}

[Table(nameof(TestBoardTag))]
public sealed class TestBoardTag
{
    public Guid TestBoardTagId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Link";
    public Guid TestBoardId { get; set; }
    public TestBoard TestBoard { get; set; } = null!;
    public Guid TestTagId { get; set; }
    public TestTag TestTag { get; set; } = null!;
}
