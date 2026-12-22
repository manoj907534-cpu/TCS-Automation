using System;
using Tcs.Core.Persistence;
using Tcs.Data.Models;
using Tcs.Data.Repositories;

namespace Tcs.Data.Sqlite;

/// <summary>
/// SQLite + Dapper implementation of <see cref="IEvidenceMetadataStore"/>.
/// </summary>
public sealed class SqliteEvidenceMetadataStore : IEvidenceMetadataStore
{
    private readonly SqliteDatabase _database;

    public SqliteEvidenceMetadataStore(SqliteDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void RecordEvidence(StoredEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        using var uow = new SqliteUnitOfWork(_database);
        var repo = new EvidenceRepository(uow.Connection);
        repo.Insert(new EvidenceRecord
        {
            Id = evidence.EvidenceId,
            ProjectId = evidence.ProjectId,
            TestRunId = evidence.TestRunId,
            AttemptId = evidence.AttemptId,
            StepResultId = evidence.StepResultId,
            EvidenceType = evidence.Kind switch
            {
                EvidenceKind.Screenshot => "SCREENSHOT",
                EvidenceKind.Attachment => "ATTACHMENT",
                _ => throw new ArgumentOutOfRangeException(nameof(evidence), evidence.Kind, null)
            },
            FilePath = evidence.RelativeFilePath,
            FileHash = evidence.FileHashSha256,
            CapturedAt = evidence.CapturedAt.ToUniversalTime().ToString("O"),
            Description = evidence.Description
        });
    }
}
