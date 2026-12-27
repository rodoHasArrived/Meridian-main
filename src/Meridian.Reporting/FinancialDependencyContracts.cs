using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Meridian.Reporting;

/// <summary>Stable retained identities. A label, ticker or rendered monetary value is never a key.</summary>
public sealed record FinancialReferenceDto(string Kind, string Id)
{
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        "Evidence", "FinancialTransaction", "FinancialRevision", "StatementRun", "FinancialImportBatch",
        "ClassificationRule", "ClassificationDecision", "ClassificationEvidence", "PrimaryAccount", "JournalEntry", "TaxLot",
        "Classification", "EconomicEvent", "Journal", "Line", "Lot", "LotRecord",
        "Disposal", "Amortization", "CorporateAction", "Security", "Position", "Investor", "Allocation",
        "Period", "Checkpoint", "Reconciliation", "ReconciliationCase", "Amount", "BookNAV", "Report",
        "Release", "Artifact", "Valuation", "Account", "PostingRule"
    };

    public void Validate()
    {
        if (!Kinds.Contains(Kind) || string.IsNullOrWhiteSpace(Id) || Id.Length > 2048
            || Id != Id.Trim() || Id.Any(char.IsControl))
            throw new ArgumentException("Select a supported dependency type and a retained identity.");
    }
}

/// <summary>Directed evidence. A potential link indicates exposure without proven amount causation.</summary>
public sealed record FinancialDependencyLinkDto(
    FinancialReferenceDto From, FinancialReferenceDto To, string Relationship, bool Potential = false);

/// <summary>The retained run selection fixes tenant, organization, fund and book for the entire query.</summary>
public sealed record FinancialDependencyRequestDto(string RunId, FinancialReferenceDto Source);

public sealed record FinancialDependencyRunDto(
    ReportingIncomeComparisonRunDto Report, string? SnapshotHash, string Confidence,
    ImmutableArray<FinancialDependencyLinkDto> Links, ImmutableArray<string> Gaps);

public sealed record FinancialReportLineReferenceDto(
    Guid ReportId, int Version, string Period, string LineKey, string EvidenceId);

/// <summary>Coverage is bounded to accessible retained populations. Empty results never certify absence.</summary>
public sealed record FinancialDependencyResultDto(
    FinancialReferenceDto Source, string IndexVersion, string PopulationHash,
    ImmutableArray<FinancialDependencyRunDto> Runs, ImmutableArray<string> Gaps)
{
    public ImmutableArray<FinancialReportLineReferenceDto> RelatedReportLines { get; init; } = [];
}

/// <summary>Each retained revision has its own immutable cache key. Rebuilding does not retarget older keys.</summary>
public sealed record FinancialDependencyKey(
    string TenantId, string OrganizationId, string CompanyId, string FundId, string BookId,
    string RunId, string SnapshotHash, string PopulationHash, string IndexVersion);

/// <summary>Only facts captured in the certified snapshot belong in this projection.</summary>
public sealed record FinancialDependencyMembership(
    FinancialDependencyKey Key, ImmutableArray<FinancialDependencyLinkDto> Links,
    ImmutableArray<string> Gaps)
{
    public const string Version = "financial-dependency/v1";
}

/// <summary>
/// Rebuildable acceleration only. Missing, unavailable or damaged memberships must be resolved
/// against authorized retained source bytes. Release and reconciliation authority live elsewhere.
/// </summary>
public interface IFinancialDependencyIndex
{
    ValueTask<IReadOnlyDictionary<FinancialDependencyKey, FinancialDependencyMembership>> ReadAsync(
        IReadOnlyList<FinancialDependencyKey> keys, CancellationToken ct = default);
    ValueTask StoreAsync(FinancialDependencyMembership membership, CancellationToken ct = default);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FinancialDependencyKey))]
[JsonSerializable(typeof(FinancialDependencyMembership))]
[JsonSerializable(typeof(FinancialDependencyRequestDto))]
[JsonSerializable(typeof(FinancialDependencyResultDto))]
public sealed partial class FinancialDependencyJsonContext : JsonSerializerContext;
