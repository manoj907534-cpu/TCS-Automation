using System;

namespace Tcs.Core.Persistence;

public enum EvidenceKind
{
    Screenshot,
    Attachment
}

public sealed record EvidenceSaveRequest(
    string ProjectId,
    string TestRunId,
    string AttemptId,
    string? StepResultId,
    EvidenceKind Kind,
    byte[] Content,
    string FileExtension,
    string? Description = null);

public sealed record StoredEvidence(
    string EvidenceId,
    string ProjectId,
    string TestRunId,
    string AttemptId,
    string? StepResultId,
    EvidenceKind Kind,
    string RelativeFilePath,
    string FileHashSha256,
    DateTimeOffset CapturedAt,
    string? Description = null);

/// <summary>
/// Technology-independent abstraction for immutable, content-hashed evidence file storage.
/// Paths are relative to the configured evidence root so project backups remain portable.
/// </summary>
public interface IEvidenceStore
{
    StoredEvidence Save(EvidenceSaveRequest request);

    byte[] Read(string relativeFilePath);

    bool Exists(string relativeFilePath);

    bool VerifyIntegrity(string relativeFilePath, string expectedSha256Hex);
}

/// <summary>
/// Persists and queries evidence metadata records associated with execution lineage.
/// </summary>
public interface IEvidenceMetadataStore
{
    void RecordEvidence(StoredEvidence evidence);
}
