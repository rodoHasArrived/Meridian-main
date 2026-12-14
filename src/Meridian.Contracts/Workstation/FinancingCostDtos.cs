namespace Meridian.Contracts.Workstation;

/// <summary>
/// Provider-reported financing charges and credits across external accounts, read from retained
/// statement evidence. Every amount is a signed sum of what the provider reported, in the currency
/// the provider reported it in; a negative amount is cash leaving the account. Nothing here is a
/// ledger balance, an accrual Meridian computed, or an interest rate Meridian inferred.
/// </summary>
public sealed record FinancingCostCenterDto(
    DateTimeOffset GeneratedAtUtc = default,
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    IReadOnlyList<FinancingCostAccountDto> Accounts = default!,
    IReadOnlyList<FinancingCostCurrencyTotalDto> CurrencyTotals = default!,
    int AccountCount = default,
    int EvidenceFileCount = default,
    int DuplicateEventsSuppressed = default,
    int UnattributedEventCount = default,
    string AuthorityNote = default!,
    string NextAction = default!);

/// <summary>
/// One external account at one provider. <see cref="Currencies"/> holds one row per currency the
/// provider reported a financing event in; amounts in different currencies are never added.
/// </summary>
public sealed record FinancingCostAccountDto(
    string ProviderId = default!,
    string AccountId = default!,
    string? FundAccountId = null,
    DateTimeOffset? PrincipalAsOf = null,
    string? PrincipalCurrency = null,
    decimal? ReportedMarginLoan = null,
    bool? ActivityComplete = null,
    IReadOnlyList<FinancingCostCurrencyDto> Currencies = default!,
    IReadOnlyList<FinancingBorrowPositionDto> BorrowPositions = default!,
    IReadOnlyList<string> EvidencePaths = default!,
    IReadOnlyList<string> Notes = default!,
    IReadOnlyList<FinancingBorrowFeeCheckDto>? BorrowFeeChecks = null);

/// <summary>
/// The provider's stated daily borrow cost for one symbol beside the borrow fee it actually charged
/// on the latest fee date in the selected dates. A diagnostic of the provider's own figures: it is
/// not a ledger break, posts nothing and infers no rate.
/// </summary>
/// <param name="Status">
/// <c>Matched</c>: the latest daily fee is within the tolerance of the stated daily cost.
/// <c>Differs</c>: it is not. <c>NoFeeCharged</c>: a borrow with a stated cost had no charged fee
/// in the dates. <c>FeeWithoutBorrow</c>: a fee was charged for a symbol the latest statement has
/// no borrow for (often a short closed since). <c>CostNotReported</c>: the borrow states no daily
/// cost. <c>DatesTooFarApart</c>: the latest fee and the borrow snapshot are more than
/// <see cref="FinancingBorrowFeeCheck.MaximumDateGapDays"/> days apart, so they describe different positions.
/// </param>
/// <param name="ReportedDailyCost">The provider's stated daily cost, as a positive amount; null when not stated.</param>
/// <param name="LatestDailyFee">Charged borrow fees for the symbol on <see cref="LatestFeeDate"/>, as a positive amount.</param>
/// <param name="Variance"><see cref="LatestDailyFee"/> minus <see cref="ReportedDailyCost"/>; null unless both exist.</param>
public sealed record FinancingBorrowFeeCheckDto(
    string Symbol = default!,
    string? Currency = null,
    string Status = default!,
    decimal? ReportedDailyCost = null,
    DateOnly? SnapshotDate = null,
    decimal? LatestDailyFee = null,
    DateOnly? LatestFeeDate = null,
    int ChargedFeeDays = default,
    decimal? Variance = null,
    decimal Tolerance = default);

/// <summary>Thresholds of the borrow fee check.</summary>
public static class FinancingBorrowFeeCheck
{
    /// <summary>Largest gap, in calendar days, between the borrow snapshot and the latest fee that is still compared.</summary>
    public const int MaximumDateGapDays = 5;

    /// <summary>Relative tolerance on the stated daily cost.</summary>
    public const decimal RelativeTolerance = 0.05m;

    /// <summary>Smallest absolute tolerance, for rounding on small borrows.</summary>
    public const decimal MinimumTolerance = 0.01m;
}

/// <summary>
/// Financing events for one account in one currency. An amount is <c>null</c> when no event of
/// that kind was reported, which is different from events that sum to zero.
/// <para>
/// <see cref="ChargedNet"/> sums only events the provider reported as charged or paid. Events the
/// provider reported as accruals sit in <see cref="AccruedNotCharged"/>, and events whose basis the
/// retained evidence does not state sit in <see cref="UnclassifiedBasis"/>; neither is added to the
/// charged figures, because an accrual and the later charge for the same interest would count it
/// twice.
/// </para>
/// </summary>
public sealed record FinancingCostCurrencyDto(
    string? Currency = null,
    decimal? MarginInterest = null,
    decimal? BorrowFees = null,
    decimal? CreditInterest = null,
    decimal? BorrowRebates = null,
    decimal? ChargedNet = null,
    int ChargedEventCount = default,
    decimal? AccruedNotCharged = null,
    int AccruedEventCount = default,
    decimal? UnclassifiedBasis = null,
    int UnclassifiedEventCount = default,
    DateOnly? FirstEventDate = null,
    DateOnly? LastEventDate = null)
{
    /// <summary>Optional drill-through from the same statement read as the totals.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FinancingEventEvidenceDto? Evidence { get; init; }
}

/// <summary>
/// Exact signed amounts for the entire account, currency and date selection as invariant decimal
/// strings. A missing basis total means no events on that basis. Events are the latest 50 by
/// effective instant. Compare the list length with the sum of the parent row's three event counts
/// to detect truncation independently of provider paging completeness.
/// </summary>
public sealed record FinancingEventEvidenceDto(
    string? ChargedNet,
    string? AccruedNotCharged,
    string? UnclassifiedBasis,
    IReadOnlyList<FinancingEventDto> Events);

/// <summary>
/// One retained observation. Only Charged contributes to charged net. Accrued and Unclassified
/// contribute to their own totals. The event identifier may be absent or repeated. EvidencePath
/// identifies the contributing statement relative to the data root.
/// </summary>
public sealed record FinancingEventDto(
    string? EventId,
    string Kind,
    string Basis,
    string? Symbol,
    string SignedAmount,
    DateTimeOffset EffectiveAtUtc,
    DateTimeOffset RetainedAtUtc,
    string EvidencePath);

/// <summary>
/// A provider-reported borrow position from the account's most recent retained statement. The rate
/// and daily cost are the provider's own figures and are <c>null</c> when it did not report them.
/// </summary>
public sealed record FinancingBorrowPositionDto(
    string Symbol = default!,
    decimal Quantity = default,
    string Status = default!,
    string? Currency = null,
    decimal? BorrowRate = null,
    decimal? DailyCost = null,
    decimal? Collateral = null,
    DateOnly? RecallDate = null);

/// <summary>
/// Charged financing events in one currency across every visible account. Accounts are counted
/// when they reported at least one charged event in that currency.
/// </summary>
public sealed record FinancingCostCurrencyTotalDto(
    string? Currency = null,
    int AccountCount = default,
    decimal? MarginInterest = null,
    decimal? BorrowFees = null,
    decimal? CreditInterest = null,
    decimal? BorrowRebates = null,
    decimal? ChargedNet = null);
