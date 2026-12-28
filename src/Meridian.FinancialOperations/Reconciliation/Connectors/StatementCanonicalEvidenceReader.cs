using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed record StatementCanonicalEvidenceEnvelope(
    string RelativePath,
    StatementCanonicalEvidenceArtifact Artifact);

/// <summary>Reads retained connector evidence for shared operator read models.</summary>
public sealed class StatementCanonicalEvidenceReader(string dataRoot)
{
    private readonly string _root = Path.Combine(dataRoot, "reconciliation", "statement-connector-imports");

    public async Task<StatementCanonicalEvidenceArtifact?> ReadImportAsync(CanonicalStatementImport import, CancellationToken ct)
        => (await ReadImportEnvelopeAsync(import, ct).ConfigureAwait(false))?.Artifact;

    internal async Task<StatementCanonicalEvidenceEnvelope?> ReadImportEnvelopeAsync(CanonicalStatementImport import, CancellationToken ct)
    {
        if (!Sha256Digest.IsWellFormed(import.SourceFileHash) || !Sha256Digest.IsWellFormed(import.CanonicalArtifactHash))
            return null;
        var directory = $"sc-{import.SourceFileHash}-{import.CanonicalArtifactHash}".ToLowerInvariant();
        var ownerKey = Sha256Digest.ComputeUtf8(import.FundAccountId.Trim().ToUpperInvariant())[..16];
        var path = Path.Combine(_root, $"{directory}-{ownerKey}", "canonical-evidence.json");
        // Bank-statement imports key their directory on a review-scoped owner digest the reader
        // cannot recompute. The run retains its raw source under that directory, so recover the
        // name from the retained source path, accept only the import's own hash-prefixed shape,
        // and resolve it under this root rather than trusting the recorded absolute location.
        if (!File.Exists(path) && RetainedDirectoryFromSourcePath(import.SourcePath, directory) is { } retained)
            path = Path.Combine(_root, retained, "canonical-evidence.json");
        if (!File.Exists(path))
            path = Path.Combine(_root, directory, "canonical-evidence.json");
        if (!File.Exists(path))
            return null;
        await using var stream = File.OpenRead(path);
        var artifact = await JsonSerializer.DeserializeAsync(stream,
            StatementCanonicalEvidenceJsonContext.Default.StatementCanonicalEvidenceArtifact, ct).ConfigureAwait(false);
        if (artifact is null || (artifact.FundAccountId != null && !string.Equals(artifact.FundAccountId, import.FundAccountId, StringComparison.OrdinalIgnoreCase))
            // The sidecar records the upstream mapping. The retained import also binds the
            // canonical parser revision and profile, so verify the complete proof on replay.
            || (artifact.ExecutedMappingFingerprint is { } upstream
                && (string.IsNullOrWhiteSpace(import.MappingProfileId)
                    || !string.Equals(StatementExecutedMappingEvidence.ForCanonicalSource(import.MappingProfileId, upstream),
                        import.ExecutedMappingFingerprint, StringComparison.OrdinalIgnoreCase)))
            || !string.Equals(import.CanonicalArtifactHash,
            Sha256Digest.ComputeUtf8(StatementImportService.RenderCanonicalArtifact(artifact.Records, artifact.SelectedStatement?.Selector)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Statement evidence differs from the retained canonical artifact.");
        return new(Path.GetRelativePath(dataRoot, path).Replace('\\', '/'), artifact);
    }

    /// <summary>Reads the original delivery beside its evidence. Returns null when it is no longer retained.</summary>
    internal async Task<byte[]?> ReadSourceAsync(CanonicalStatementImport import, CancellationToken ct)
    {
        var name = import.SourcePath.Split('/', '\\')[^1];
        if (name.Length == 0 || await ReadImportEnvelopeAsync(import, ct).ConfigureAwait(false) is not { } envelope)
            return null;
        var path = Path.Combine(dataRoot, Path.GetDirectoryName(envelope.RelativePath)!, "source", name);
        if (!File.Exists(path))
            return null;
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (!string.Equals(Sha256Digest.Compute(bytes), import.SourceFileHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The retained statement source differs from its recorded hash.");
        return bytes;
    }

    internal static string? RetainedDirectoryFromSourcePath(string? sourcePath, string directory)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;
        var segments = sourcePath.Split('/', '\\');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!string.Equals(segments[i], "statement-connector-imports", StringComparison.Ordinal))
                continue;
            var candidate = segments[i + 1];
            var prefix = directory + "-";
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            var suffix = candidate[prefix.Length..];
            return suffix.Length is 16 or 32 && suffix.All(Uri.IsHexDigit) ? candidate : null;
        }
        return null;
    }

    public async Task<IReadOnlyList<StatementCanonicalEvidenceEnvelope>> ListAsync(
        CancellationToken ct = default)
    {
        if (!Directory.Exists(_root))
            return [];

        var results = new List<StatementCanonicalEvidenceEnvelope>();
        foreach (var path in Directory.EnumerateFiles(_root, "canonical-evidence.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var stream = File.OpenRead(path);
                var artifact = await JsonSerializer.DeserializeAsync(
                    stream,
                    StatementCanonicalEvidenceJsonContext.Default.StatementCanonicalEvidenceArtifact,
                    ct).ConfigureAwait(false);
                if (artifact is not null)
                {
                    results.Add(new StatementCanonicalEvidenceEnvelope(
                        Path.GetRelativePath(dataRoot, path).Replace('\\', '/'),
                        artifact));
                }
            }
            catch (JsonException)
            {
                // A corrupt sidecar is ignored here and remains available as retained evidence;
                // the margin read model must never guess from a partially decoded artifact.
            }
            catch (IOException)
            {
                // A concurrent atomic replacement may briefly make the file unavailable.
            }
        }

        return results
            .OrderByDescending(static result => result.Artifact.RetainedAtUtc)
            .ToArray();
    }
}
