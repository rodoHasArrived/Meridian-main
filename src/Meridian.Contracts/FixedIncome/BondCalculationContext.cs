using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// Explicit economic and recorded-information cutoffs for bond calculations. Recorded timestamps
/// describe eligibility among retained rows, not historical transaction visibility.
/// </summary>
public sealed record BondCalculationContext(
    DateTimeOffset AsOf,
    DateOnly? SettlementDate = null,
    DateTimeOffset? KnownAt = null,
    long? SecurityVersion = null,
    IReadOnlyList<BondPinnedCurveInput>? Curves = null)
{
    /// <summary>Explicit immutable observed-reset selections; absence never reads a changing latest fixing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? ObservedFixingReceiptIds { get; init; }
}

/// <summary>An immutable market-input version selected for a calculation role.</summary>
public sealed record BondPinnedCurveInput(string Role, Guid CurveId, Guid CurveVersionId);

/// <summary>A replayable dependency, including the retained content hash when available.</summary>
public sealed record BondCalculationInput(
    string Kind,
    string Key,
    long? Version = null,
    string? ContentSha256 = null,
    Guid? VersionId = null,
    DateTimeOffset? AsOf = null,
    DateTimeOffset? RecordedAt = null);

/// <summary>
/// Opening face at a UTC economic date. Payment cutoffs use unadjusted contractual dates.
/// The quote uses exact face, schedules use four decimal places and the report displays currency
/// minor units. Display rounding never feeds a valuation or a posting.
/// </summary>
public sealed record BondOpeningPrincipal(
    BondCalculationInput Input,
    string Currency,
    int CurrencyPrecision,
    string PaymentCalendar,
    decimal OriginalFace,
    decimal AppliedFactor,
    string FactorSource,
    DateOnly? FactorDate,
    decimal CompletedPayments,
    decimal OutstandingFace,
    decimal ScheduleOpening,
    decimal DisplayAmount);
