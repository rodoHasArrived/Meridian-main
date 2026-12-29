using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Reporting;

/// <summary>Ownership and remediation instructions only. The server discovers publications from the preview.</summary>
public sealed record FinancialImpactOpenDto(
    string SimulationId, string CorrectionReference, string Owner, string RequiredAction);

/// <summary>Every decision is bound to an exact register version. Only the server supplies actors and timestamps.</summary>
public sealed record FinancialImpactDecisionDto(
    string RunId, string ImpactId, long ExpectedVersion, string Decision, string Note,
    string? ReplacementRunId = null, string? SimulationId = null);

/// <summary>Immutable original release evidence. A new review can never overwrite a predecessor's artifact list.</summary>
public sealed record FinancialPublicationDto(
    string RunId, int Revision, string SnapshotHash, string ManifestHash, ImmutableArray<ReportingArtifactReference> Artifacts);

public sealed record FinancialImpactMaterialityDto(
    string PolicyId, string Version, string Currency, string PolicyHash, string Outcome, string CheckpointHash);

/// <summary>Reproducible evidence from the approved ledger population, never supplied by a decision request.</summary>
public sealed record FinancialCorrectionProofDto(
    string Method, string SimulationId, Guid JournalEntryId, string PreviousPopulationHash,
    string ReplacementPopulationHash, ImmutableArray<Guid> PostedJournalIds, string EffectHash)
{
    public string ComputeHash() => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
        this, FinancialRestatementJsonContext.Default.FinancialCorrectionProofDto));
}

/// <summary>Reads immutable artifacts and certified journals without opening another governance transaction.</summary>
public interface IFinancialCorrectionProofSource
{
    ValueTask<FinancialCorrectionProofDto> VerifyAsync(FinancialImpactRevisionDto review,
        GovernedReportingRun source, GovernedReportingRun publication, GovernedReportingRun replacement, CancellationToken ct);
}

/// <summary>One append-only revision in the review chain for a released report and correction.</summary>
public sealed record FinancialImpactRevisionDto(
    string ImpactId, long Version, string? PreviousHash, string RevisionHash,
    ReportingOperationalScope Scope, string SeriesId, FinancialPublicationDto Publication,
    string CorrectionReference, Guid JournalEntryId, string SimulationId, string SimulationRunId,
    string PreparedBy, string Owner, string RequiredAction, string Status,
    string Decision, string Actor, DateTimeOffset AtUtc, string Note, string EvidenceReference,
    string? ReplacementRunId = null, string? ReplacementSnapshotHash = null, long? ReplacementVersion = null,
    FinancialImpactMaterialityDto? Materiality = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FinancialCorrectionProofDto? CorrectionProof { get; init; }

    public string ComputeHash() => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
        this with { RevisionHash = "" }, FinancialRestatementJsonContext.Default.FinancialImpactRevisionDto));
}

public sealed record FinancialImpactActionDto(string ImpactId, long ExpectedVersion, ImmutableArray<string> Decisions);

public sealed record FinancialImpactRegisterDto(ImmutableArray<FinancialImpactRevisionDto> History)
{
    /// <summary>Authorized transitions for the selected actor and version. Commands recheck every condition.</summary>
    public ImmutableArray<FinancialImpactActionDto> Actions { get; init; } = [];
}

/// <summary>Only server-verified proposals, correction links and publication identities cross this boundary.</summary>
public sealed record FinancialImpactTarget(string RunId, string SnapshotHash, string ManifestHash);

/// <summary>Implemented inside the reporting governance transaction so release and impact review serialize.</summary>
public interface IFinancialRestatementTransaction
{
    ValueTask<IReadOnlyList<FinancialImpactRevisionDto>> ReadImpactsAsync(
        string tenantId, string seriesId, CancellationToken ct = default);
    ValueTask AppendImpactAsync(FinancialImpactRevisionDto revision, CancellationToken ct = default);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FinancialImpactOpenDto))]
[JsonSerializable(typeof(FinancialImpactDecisionDto))]
[JsonSerializable(typeof(FinancialImpactRevisionDto))]
[JsonSerializable(typeof(FinancialCorrectionProofDto))]
[JsonSerializable(typeof(FinancialImpactRegisterDto))]
[JsonSerializable(typeof(ReportingReviewMaterialityPolicy))]
public sealed partial class FinancialRestatementJsonContext : JsonSerializerContext;
