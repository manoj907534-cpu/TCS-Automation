using System;
using System.Collections.Generic;
using Tcs.Core.Domain;

namespace Tcs.Core.Workspace;

public sealed record ProjectSummary(
    string Id,
    string ProjectCode,
    string Name,
    string? Description,
    ProjectStatus Status,
    string CreatedBy);

public sealed record TemplateOption(
    string TemplateId,
    string TemplateName,
    string LatestRevisionId,
    int LatestRevisionNumber,
    string DefinitionJson);

public sealed record AtcRevisionOption(
    string Id,
    string TcsRevisionId,
    string AtcKey,
    int RevisionNumber,
    string Title,
    int StepCount,
    int DatasetCount);

public sealed record DatasetOption(
    string Id,
    string AtcRevisionId,
    string DatasetKey,
    string Name,
    int RevisionNumber);

public sealed record TestConfigurationSummary(
    string Id,
    string ProjectId,
    string Name,
    string ApplicationName,
    string ApplicationVersion,
    string TargetName,
    AdapterType AdapterType,
    RevisionStatus Status);

public sealed record TestRunSummary(
    string Id,
    string ProjectId,
    string RunName,
    int RunNumber,
    TestRunStatus Status,
    TestRunOutcome? Outcome,
    AdapterType AdapterType,
    FailureContinuationPolicy FailureContinuationPolicy,
    string CreatedBy,
    string? StartedAt,
    string? CompletedAt);

public sealed record TestRunValidationSummary(
    string Id,
    string TestRunId,
    string ValidatedAt,
    string ValidatorVersion,
    ValidationResult Result,
    string FindingsJson,
    bool Superseded);

public sealed record ModuleTraceItem(
    string ModuleName,
    string ModuleVersion,
    string? Role);

public sealed record ConfigurationSnapshotSummary(
    string ApplicationName,
    string ApplicationVersion,
    string MaskedTargetSnapshot,
    string AdapterType,
    string? AdapterVersion,
    IReadOnlyList<ModuleTraceItem> Modules);

public sealed record StepTraceItem(
    string Id,
    string AttemptId,
    int StepSequence,
    string ActionType,
    string? TargetReference,
    string? ExpectedResult,
    string? ActualResult,
    string ResultState,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record FailureTraceItem(
    string Id,
    string AttemptId,
    string? StepResultId,
    string Category,
    string? Code,
    string Message,
    string? TechnicalDetails);

public sealed record EvidenceTraceItem(
    string Id,
    string TestRunId,
    string AttemptId,
    string? StepResultId,
    string EvidenceType,
    string RelativeFilePath,
    string FileHash,
    string CapturedAt,
    string? Description);

public sealed record AttemptTraceItem(
    string AttemptId,
    string AtcKey,
    string AtcTitle,
    string? DatasetKey,
    bool IsDefaultPlaceholder,
    string? MaskedDatasetSnapshot,
    int AttemptNumber,
    string Status,
    string? StartedAt,
    string? CompletedAt,
    string? FailureSummary,
    IReadOnlyList<StepTraceItem> Steps,
    IReadOnlyList<FailureTraceItem> Failures,
    IReadOnlyList<EvidenceTraceItem> Evidence);

public sealed record TestRunTraceSummary(
    TestRunSummary TestRun,
    ConfigurationSnapshotSummary? ConfigurationSnapshot,
    IReadOnlyList<AttemptTraceItem> Attempts);

/// <summary>
/// Technology-independent persistence port used by the M8 operator workflow
/// so the WPF presentation layer never accesses SQLite or Dapper directly.
/// </summary>
public interface IOperatorWorkspaceStore
{
    void CreateProject(Project project);

    IReadOnlyList<ProjectSummary> ListProjects();

    IReadOnlyList<TemplateOption> ListTemplatesByProject(string projectId);

    IReadOnlyList<AtcRevisionOption> ListAtcRevisionsByTcsRevision(string tcsRevisionId);

    IReadOnlyList<AtcRevisionOption> ListAtcRevisionsByProject(string projectId);

    IReadOnlyList<DatasetOption> ListDatasetsByAtcRevision(string atcRevisionId);

    IReadOnlyList<TestConfigurationSummary> ListTestConfigurationSummariesByProject(string projectId);

    IReadOnlyList<TestRunSummary> ListTestRunsByProject(string projectId);

    int GetNextRunNumber(string projectId);

    IReadOnlyList<TestRunValidationSummary> ListValidationsByTestRun(string testRunId);

    TestRunTraceSummary? GetTestRunTrace(string testRunId, bool maskSensitiveValues = true);

    Tcs.Core.Persistence.ResolvedStepMapping EnsureStrongObjectMapping(
        string projectId,
        string atcKey,
        string logicalObjectKey,
        AdapterType adapterType,
        string targetLocator,
        string identificationMethod);
}
