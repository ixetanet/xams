using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Xams.Core.Attributes;

namespace Xams.Core.Tests.Infrastructure;

[Table(nameof(TestItem))]
public sealed class TestItem
{
    public Guid TestItemId { get; set; } = Guid.NewGuid();
    [UIRequired, UICharacterLimit(20), MaxLength(20)]
    public string Name { get; set; } = "Valid item";
    [UINumberRange(0, 100)]
    public int Score { get; set; } = 10;
    public bool Active { get; set; }
    public string? Note { get; set; }
    public int? OptionalScore { get; set; }
    public DateTime CreatedOn { get; set; }
    public DateTime? DueOn { get; set; }
    public decimal Amount { get; set; }
    [UIHide(queryable: true)]
    public string? SearchToken { get; set; }
    [UIHide]
    public string? Secret { get; set; }
    [UICreateOnly]
    public string? Code { get; set; }
    [UIReadOnly]
    public string? ServerValue { get; set; }
    public Guid? OwningUserId { get; set; }
    public Guid? OwningTeamId { get; set; }
    public Guid? TestCategoryId { get; set; }
    public TestCategory? TestCategory { get; set; }
}

[Table(nameof(TestTrackedRecord)), UIDisplayName("Tracked record")]
public sealed class TestTrackedRecord
{
    public Guid TestTrackedRecordId { get; set; } = Guid.NewGuid();
    [UIRequired, UIDisplayName("Record name"), UIOrder(1)]
    public string Name { get; set; } = "Tracked";
    public Guid? OwningUserId { get; set; }
    public Guid? OwningTeamId { get; set; }
    [OwningUser]
    public Guid? ReviewerId { get; set; }
    public Guid CreatedById { get; set; }
    public Guid UpdatedById { get; set; }
    public DateTime CreatedDate { get; set; }
    public DateTime UpdatedDate { get; set; }
    public bool IsActive { get; set; }
    public Guid? TestCategoryId { get; set; }
    public TestCategory? TestCategory { get; set; }
    [UISetFieldFromLookup(nameof(TestCategoryId))]
    public string? CategoryLabel { get; set; }
}

[Table(nameof(TestNumberRecord))]
public sealed class TestNumberRecord
{
    public Guid TestNumberRecordId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Numbers";
    [UINumberRange(0, 100)] public decimal DecimalValue { get; set; }
    [UINumberRange(0, 100)] public double DoubleValue { get; set; }
    [UINumberRange(0, 100)] public float FloatValue { get; set; }
    [UINumberRange(0, 100)] public long LongValue { get; set; }
    [UINumberRange(0, 100)] public int? NullableValue { get; set; }
}

[Table(nameof(TestChild))]
public sealed class TestChild
{
    public Guid TestChildId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Child";
    public Guid TestItemId { get; set; }
    public TestItem TestItem { get; set; } = null!;
}

[Table(nameof(TestGrandchild))]
public sealed class TestGrandchild
{
    public Guid TestGrandchildId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Grandchild";
    public Guid TestChildId { get; set; }
    public TestChild TestChild { get; set; } = null!;
}

[Table(nameof(TestCategory))]
public sealed class TestCategory
{
    public Guid TestCategoryId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Category";
}

// The display name comes from Title, not from the Name property
[Table(nameof(TestTitledRecord))]
public sealed class TestTitledRecord
{
    public Guid TestTitledRecordId { get; set; } = Guid.NewGuid();
    [UIName]
    public string Title { get; set; } = "Title";
    public string Name { get; set; } = "Name";
}

// Label is computed by the database from Name
[Table(nameof(TestComputedRecord))]
public sealed class TestComputedRecord
{
    public Guid TestComputedRecordId { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Computed";
    public string? Label { get; set; }
}
