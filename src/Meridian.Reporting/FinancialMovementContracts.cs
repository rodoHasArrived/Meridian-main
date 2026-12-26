using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Meridian.Reporting;

/// <summary>Retained reports containing the complete posted journal, scoped to its book and original period.</summary>
public sealed record FinancialJournalCandidatesDto(
    IReadOnlyList<ReportingIncomeComparisonRunDto> Reports, bool CanPreview, bool CanRegister);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FinancialJournalCandidatesDto))]
public sealed partial class FinancialJournalCandidatesJsonContext : JsonSerializerContext;

/// <summary>Keys identify a single ledger control row. Labels and amounts are always server-derived.</summary>
public sealed record FinancialMovementRequestDto(
    string BaselineRunId, string CurrentRunId, string Statement, string RowKey, string Measure);

/// <summary>A supported measure, including the stable key of an account or investor row.</summary>
public sealed record FinancialMovementMeasureDto(string Statement, string RowKey, string Measure, string Label);

/// <summary>Exact publication and accounting interval retained for one input.</summary>
public sealed record FinancialMovementRunDto(
    ReportingIncomeComparisonRunDto Report, string BookId, DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd,
    DateTimeOffset Cutoff, string Methodology, string CheckpointId);

/// <summary>Contributions carry signed changes. A baseline-only posting is subtracted.</summary>
public sealed record FinancialMovementContributionDto(
    string ContributionId, string Kind, string Category, string SourceRunId, Guid JournalEntryId,
    ImmutableArray<Guid> LedgerEntryIds,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal Amount);

/// <summary>Retained, exact amounts for a single selected measure across two explicit runs.</summary>
public sealed record FinancialMovementComparisonDto(
    string ComparisonId, string ExplanationVersion, DateTimeOffset RetainedAtUtc,
    FinancialMovementRunDto Baseline, FinancialMovementRunDto Current, FinancialMovementMeasureDto Measure,
    string Status,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal BaselineAmount,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal CurrentAmount,
    [property: JsonConverter(typeof(ReportingIncomeNullableDecimalJsonConverter))] decimal? Movement,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal ExplainedAmount,
    [property: JsonConverter(typeof(ReportingIncomeNullableDecimalJsonConverter))] decimal? ResidualAmount,
    ImmutableArray<ReportingIncomeComparisonDifferenceDto> Differences,
    ImmutableArray<FinancialMovementContributionDto> Contributions,
    ImmutableArray<string> Warnings);

/// <summary>Support is read from the same frozen manifest as the selected contribution.</summary>
public sealed record FinancialMovementSupportDto(
    string ComparisonId, FinancialMovementContributionDto Contribution,
    IReadOnlyList<IReadOnlyDictionary<string, string>> Records, IReadOnlyList<string> EvidenceReferences);

/// <summary>Both retained manifests carry their own immutable access policy.</summary>
public sealed record RetainedFinancialMovementComparison(
    string Format, ReportingOutputManifest BaselineManifest, ReportingOutputManifest CurrentManifest,
    FinancialMovementComparisonDto Comparison);

/// <summary>One journal's signed part of a selected statement row under its retained calculation.</summary>
public sealed record FinancialMovementPart(
    Guid JournalEntryId, string Category, decimal Amount, ImmutableArray<Guid> LedgerEntryIds, string Kind = "Journal");

/// <summary>
/// One verified projection. Journal fingerprints cover the entire retained population, including
/// journals that no longer contribute to the selected measure because the reporting window moved.
/// </summary>
public sealed record FinancialMovementInput(
    FinancialMovementRunDto Run, string PopulationIdentity, FinancialMovementMeasureDto Measure, decimal Amount,
    IReadOnlyDictionary<Guid, string> JournalFingerprints, IReadOnlyList<FinancialMovementPart> Parts)
{
    /// <summary>Retained control elections distinguish an FX treatment change from a new posting.</summary>
    public ImmutableHashSet<Guid> CashFxRevaluationJournalIds { get; init; } = [];
}
