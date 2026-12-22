namespace Tcs.Data.Models;

public sealed record ProjectRecord
{
    public string Id { get; init; } = string.Empty;
    public string ProjectCode { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string Status { get; init; } = "ACTIVE";
    public string CreatedBy { get; init; } = string.Empty;
    public string CreatedAt { get; init; } = string.Empty;
    public string UpdatedAt { get; init; } = string.Empty;
}

public sealed record TcsDocumentRecord
{
    public string Id { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string DocumentCode { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string Status { get; init; } = "ACTIVE";
    public string CreatedBy { get; init; } = string.Empty;
    public string CreatedAt { get; init; } = string.Empty;
    public string UpdatedAt { get; init; } = string.Empty;
}

public sealed record TcsRevisionRecord
{
    public string Id { get; init; } = string.Empty;
    public string TcsDocumentId { get; init; } = string.Empty;
    public string TemplateRevisionId { get; init; } = string.Empty;
    public string SourceFileName { get; init; } = string.Empty;
    public string SourceFileHash { get; init; } = string.Empty;
    public int RevisionNumber { get; init; }
    public string ImportedBy { get; init; } = string.Empty;
    public string ImportedAt { get; init; } = string.Empty;
    public string Status { get; init; } = "ACTIVE";
}

public sealed record TestRunRecord
{
    public string Id { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string? ParentTestRunId { get; init; }
    public string RunName { get; init; } = string.Empty;
    public int RunNumber { get; init; }
    public string Status { get; init; } = "DRAFT";
    public string? Outcome { get; init; }
    public string AdapterType { get; init; } = string.Empty;
    public string FailureContinuationPolicy { get; init; } = "STOP";
    public string CreatedBy { get; init; } = string.Empty;
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? PauseRequestedAt { get; init; }
    public string? PauseEffectiveAt { get; init; }
    public string? ArchivedAt { get; init; }
    public string CreatedAt { get; init; } = string.Empty;
}

public sealed record ExecutionAttemptRecord
{
    public string Id { get; init; } = string.Empty;
    public string TestRunDatasetId { get; init; } = string.Empty;
    public int AttemptNumber { get; init; }
    public string Status { get; init; } = "NOT_EXECUTED";
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? ExecutedBy { get; init; }
    public string? ExecutionMode { get; init; }
    public string? FailureSummary { get; init; }
}

public sealed record StepResultRecord
{
    public string Id { get; init; } = string.Empty;
    public string AttemptId { get; init; } = string.Empty;
    public int StepSequence { get; init; }
    public string ActionType { get; init; } = string.Empty;
    public string? TargetReference { get; init; }
    public string? MappingRevisionId { get; init; }
    public string? ResolvedConfidence { get; init; }
    public string? ExpectedResult { get; init; }
    public string? ActualResult { get; init; }
    public string ResultState { get; init; } = "NOT_EXECUTED";
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record FailureRecord
{
    public string Id { get; init; } = string.Empty;
    public string? AttemptId { get; init; }
    public string? StepResultId { get; init; }
    public string Category { get; init; } = string.Empty;
    public string? Code { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? TechnicalDetails { get; init; }
    public string? ExternalDefectRef { get; init; }
    public bool Resolved { get; init; }
    public string? ResolutionNotes { get; init; }
}

public sealed record EvidenceRecord
{
    public string Id { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string TestRunId { get; init; } = string.Empty;
    public string AttemptId { get; init; } = string.Empty;
    public string? StepResultId { get; init; }
    public string EvidenceType { get; init; } = "SCREENSHOT";
    public string FilePath { get; init; } = string.Empty;
    public string FileHash { get; init; } = string.Empty;
    public string CapturedAt { get; init; } = string.Empty;
    public string? Description { get; init; }
}
