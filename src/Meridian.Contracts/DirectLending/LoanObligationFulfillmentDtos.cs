namespace Meridian.Contracts.DirectLending;

/// <summary>
/// Read-only view of one loan's contractual obligations — the flows of its latest completed
/// projection run — beside the retained receipts attributed to them. It is a presentation of
/// existing Direct Lending records: it creates no reconciliation run, case, allocation or journal,
/// and an expected amount is never reported as received cash.
/// </summary>
/// <remarks>
/// <para><see cref="Status"/> is <c>Current</c>, <c>Partial</c> (shown with a warning such as a newer
/// projection run that did not complete, or held-cash coverage that could not be established) or
/// <c>Unavailable</c> (no completed projection run, or the loan was not found).</para>
/// <para>Attribution is oldest-due-first within one balance component (interest, principal, fees,
/// commitment fee, penalty) and one currency. It is the methodology named in
/// <see cref="AttributionMethod"/>, used for presentation only: it does not change the servicing
/// allocation the payment already received.</para>
/// </remarks>
public sealed record LoanObligationFulfillmentDto(
    Guid LoanId,
    string? FacilityName,
    DateOnly AsOf,
    int HorizonDays,
    string Status,
    string StatusDetail,
    string AttributionMethod,
    LoanObligationProjectionBasisDto? Basis,
    LoanObligationProjectionBasisDto? PriorBasis,
    IReadOnlyList<LoanObligationDto> Obligations,
    IReadOnlyList<LoanObligationRetiredDto> RetiredObligations,
    IReadOnlyList<LoanObligationUnattributedReceiptDto> UnattributedReceipts,
    IReadOnlyList<LoanObligationComponentTotalDto> Totals,
    LoanObligationReconciliationContextDto? Reconciliation,
    IReadOnlyList<string> Warnings,
    DateTimeOffset GeneratedAt);

/// <summary>The retained projection run whose flows are the expected obligations.</summary>
public sealed record LoanObligationProjectionBasisDto(
    Guid ProjectionRunId,
    int LoanTermsVersion,
    string TermsHash,
    string EngineVersion,
    DateOnly ProjectionAsOf,
    DateTimeOffset GeneratedAt);

/// <summary>
/// One expected obligation. <see cref="ExpectedAmount"/> is the projected contractual amount,
/// <see cref="AttributedAmount"/> the retained receipts attributed to it, and
/// <see cref="OutstandingAmount"/> the difference. None of these is a posted accounting balance.
/// </summary>
/// <param name="FulfillmentStatus"><c>Unfulfilled</c>, <c>Partial</c>, <c>Fulfilled</c>, or <c>NothingDue</c> when the projected amount is not positive.</param>
/// <param name="TimingStatus"><c>Upcoming</c>, <c>DueToday</c> or <c>PastDue</c> relative to the as-of date.</param>
/// <param name="DaysPastDue">Calendar days from the due date to the as-of date while an amount remains outstanding; otherwise 0.</param>
/// <param name="DaysLate">Calendar days the last attributed receipt settled after the due date, once fulfilled; otherwise null.</param>
/// <param name="PriorExpectedAmount">The expectation for the same component, due date and currency in the prior completed run, when it differed.</param>
public sealed record LoanObligationDto(
    Guid ProjectedCashFlowId,
    int FlowSequenceNumber,
    string FlowType,
    string Component,
    DateOnly DueDate,
    DateOnly? AccrualStartDate,
    DateOnly? AccrualEndDate,
    string Currency,
    decimal ExpectedAmount,
    decimal AttributedAmount,
    decimal OutstandingAmount,
    string FulfillmentStatus,
    string TimingStatus,
    int DaysPastDue,
    int? DaysLate,
    decimal? AnnualRate,
    decimal? PrincipalBasis,
    decimal? PriorExpectedAmount,
    IReadOnlyList<LoanObligationReceiptSliceDto> Receipts);

/// <summary>Part of one retained cash receipt attributed to an obligation.</summary>
/// <param name="Source"><c>Receipt</c> for a payment's own allocation, or <c>HeldCashApplication</c> when retained unapplied cash was applied later.</param>
public sealed record LoanObligationReceiptSliceDto(
    Guid CashTransactionId,
    Guid? PaymentAllocationId,
    DateOnly SettlementDate,
    decimal Amount,
    string Source,
    string? ExternalRef);

/// <summary>
/// An obligation from the prior completed run that no longer appears in the current run (for
/// example after an amended maturity or schedule). It is listed for inspection and receives no
/// attribution.
/// </summary>
public sealed record LoanObligationRetiredDto(
    Guid ProjectedCashFlowId,
    Guid ProjectionRunId,
    string FlowType,
    DateOnly DueDate,
    string Currency,
    decimal ExpectedAmount);

/// <summary>
/// A retained receipt, or part of one, that is not counted toward any obligation in the window.
/// </summary>
/// <param name="Reason">
/// <c>ExceedsExpected</c>, <c>CurrencyMismatch</c>, <c>NoObligationInWindow</c>, <c>HeldAsUnapplied</c>,
/// <c>Unallocated</c>, <c>InvalidAllocation</c>, <c>UnsupportedAllocation</c>, <c>PossibleDuplicate</c> or
/// <c>Reversed</c>.
/// </param>
public sealed record LoanObligationUnattributedReceiptDto(
    Guid CashTransactionId,
    Guid? PaymentAllocationId,
    string? Component,
    DateOnly SettlementDate,
    string Currency,
    decimal Amount,
    string Reason,
    string Detail,
    string? ExternalRef);

/// <summary>Per component and currency totals inside the window. Currencies are never combined.</summary>
public sealed record LoanObligationComponentTotalDto(
    string Component,
    string Currency,
    int ObligationCount,
    decimal ExpectedAmount,
    decimal AttributedAmount,
    decimal OutstandingAmount,
    decimal PastDueOutstandingAmount,
    decimal ExcessAmount);

/// <summary>The latest retained reconciliation run for the loan, for drill-through to its results and exceptions.</summary>
public sealed record LoanObligationReconciliationContextDto(
    Guid ReconciliationRunId,
    Guid? ProjectionRunId,
    DateOnly? AsOfDate,
    string Status,
    DateTimeOffset RequestedAt,
    int MatchedCount,
    int UnmatchedCount,
    int OpenExceptionCount,
    bool UsesCurrentProjection);
