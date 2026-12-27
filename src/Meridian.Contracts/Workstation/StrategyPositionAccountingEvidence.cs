namespace Meridian.Contracts.Workstation;

/// <summary>Exact native position and monetary basis facts; missing retained evidence remains unavailable.</summary>
public sealed record StrategyPositionAccountingEvidence(
    string Symbol, string? FinancialAccountId, Guid? SecurityId, bool IsShort,
    decimal? Quantity, decimal? MonetaryBasis, string? QuantityUnit, decimal? Multiplier,
    string? Currency, string? CoverageFailure = null, IReadOnlyList<string>? EvidenceReferences = null)
{
    /// <summary>Retained paper acquisition/relief run attribution; missing is never inferred from a ticker.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StrategyRunId { get; init; }

    /// <summary>UTC dates and signed changes in face held. Null on earlier snapshots with no date evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyFaceChange>? FaceChanges { get; init; }
}

/// <summary>Positive adds to the holding and negative reduces it, in native face units.</summary>
public sealed record StrategyFaceChange(DateOnly EffectiveDate, decimal FaceChange);
