using System;
using System.IO;
using System.Security.Cryptography;
using Tcs.Core.Persistence;

namespace Tcs.Evidence;

/// <summary>
/// Immutable local filesystem implementation of <see cref="IEvidenceStore"/>.
/// Stores content under relative paths <c>{projectId}/{testRunId}/{attemptId}/{evidenceId}{ext}</c>
/// using <see cref="FileMode.CreateNew"/> so historical evidence can never be overwritten.
/// </summary>
public sealed class LocalFileEvidenceStore : IEvidenceStore
{
    private readonly string _rootDirectory;
    private readonly TimeProvider _timeProvider;

    public LocalFileEvidenceStore(string rootDirectory, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Evidence root directory must not be empty.", nameof(rootDirectory));
        }

        _rootDirectory = Path.GetFullPath(rootDirectory);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string RootDirectory => _rootDirectory;

    public StoredEvidence Save(EvidenceSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Content);

        ValidatePathSegment(request.ProjectId, nameof(request.ProjectId));
        ValidatePathSegment(request.TestRunId, nameof(request.TestRunId));
        ValidatePathSegment(request.AttemptId, nameof(request.AttemptId));

        var extension = NormalizeExtension(request.FileExtension);
        var evidenceId = Guid.NewGuid().ToString("N");
        var relativePath = $"{request.ProjectId}/{request.TestRunId}/{request.AttemptId}/{evidenceId}{extension}";
        var fullPath = ResolveSafeFullPath(relativePath);

        var parentDir = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Unable to determine target evidence directory.");
        Directory.CreateDirectory(parentDir);

        // FileMode.CreateNew guarantees existing evidence files can never be silently overwritten.
        using (var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(request.Content, 0, request.Content.Length);
        }

        var hashHex = Convert.ToHexString(SHA256.HashData(request.Content)).ToLowerInvariant();
        var capturedAt = _timeProvider.GetUtcNow();

        return new StoredEvidence(
            evidenceId,
            request.ProjectId,
            request.TestRunId,
            request.AttemptId,
            request.StepResultId,
            request.Kind,
            relativePath,
            hashHex,
            capturedAt,
            request.Description);
    }

    public byte[] Read(string relativeFilePath)
    {
        var fullPath = ResolveSafeFullPath(relativeFilePath);
        return File.ReadAllBytes(fullPath);
    }

    public bool Exists(string relativeFilePath)
    {
        var fullPath = ResolveSafeFullPath(relativeFilePath);
        return File.Exists(fullPath);
    }

    public bool VerifyIntegrity(string relativeFilePath, string expectedSha256Hex)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            throw new ArgumentException("Expected hash must not be empty.", nameof(expectedSha256Hex));
        }

        var fullPath = ResolveSafeFullPath(relativeFilePath);
        if (!File.Exists(fullPath))
        {
            return false;
        }

        var actualBytes = File.ReadAllBytes(fullPath);
        var actualHex = Convert.ToHexString(SHA256.HashData(actualBytes)).ToLowerInvariant();
        return string.Equals(actualHex, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private string ResolveSafeFullPath(string relativeFilePath)
    {
        if (string.IsNullOrWhiteSpace(relativeFilePath))
        {
            throw new ArgumentException("Evidence relative file path must not be empty.", nameof(relativeFilePath));
        }

        var osRelative = relativeFilePath.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(osRelative))
        {
            throw new ArgumentException("Evidence file path must be relative to the store root.", nameof(relativeFilePath));
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(_rootDirectory) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(_rootDirectory, osRelative));
        if (!candidate.StartsWith(fullRoot, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"Evidence path '{relativeFilePath}' escapes the configured root directory.");
        }

        return candidate;
    }

    private static void ValidatePathSegment(string segment, string paramName)
    {
        if (string.IsNullOrWhiteSpace(segment)
            || segment is "." or ".."
            || segment.Contains('/')
            || segment.Contains('\\')
            || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Invalid evidence path segment '{segment}'.", paramName);
        }
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return ".bin";
        }

        var trimmed = extension.Trim();
        if (!trimmed.StartsWith('.'))
        {
            trimmed = "." + trimmed;
        }

        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Invalid file extension '{extension}'.", nameof(extension));
        }

        return trimmed.ToLowerInvariant();
    }
}
