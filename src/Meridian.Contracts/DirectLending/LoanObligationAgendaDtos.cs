namespace Meridian.Contracts.DirectLending;

/// <summary>
/// Read-only debt-service agenda across every loan in the book: each loan's
/// <see cref="LoanObligationFulfillmentDto"/> obligations placed on one dated list. It is a
/// presentation of retained Direct Lending records. It requests no projection, runs no
/// reconciliation, opens no case and posts nothing, and an expected amount is never reported as
/// received cash.
/// </summary>
/// <remarks>
/// <para><see cref="Status"/> is <c>Current</c> when every loan's obligation view is current,
/// <c>Partial</c> when at least one loan is partial or unavailable, and <c>Unavailable</c> when no
/// loan's obligations could be established. A loan that could not be read is listed in
/// <see cref="Loans"/> with its reason; it never contributes zero to <see cref="Totals"/>.</para>
/// <para>Totals are per component and currency. Amounts in different currencies are never combined.</para>
/// </remarks>
public sealed record LoanObligationAgendaDto(
    DateOnly AsOf,
    int HorizonDays,
    int DueSoonDays,
    string Status,
    string StatusDetail,
    string AttributionMethod,
    IReadOnlyList<LoanObligationAgendaItemDto> Items,
    IReadOnlyList<LoanObligationAgendaTotalDto> Totals,
    IReadOnlyList<LoanObligationAgendaLoanDto> Loans,
    IReadOnlyList<string> Warnings,
    DateTimeOffset GeneratedAt);

/// <summary>
/// One loan obligation on the agenda, carrying the loan and projection run it came from so an
/// operator can open the loan's own obligation view.
/// </summary>
/// <param name="Attention">
/// <c>PastDue</c> (due before the as-of date with an amount outstanding), <c>DueToday</c>,
/// <c>DueSoon</c> (outstanding and due within <see cref="LoanObligationAgendaDto.DueSoonDays"/>),
/// <c>Covered</c> (fulfilled by retained receipts) or <c>Scheduled</c>. A due date passing never makes
/// an obligation covered.
/// </param>
public sealed record LoanObligationAgendaItemDto(
    Guid LoanId,
    string? FacilityName,
    Guid ProjectionRunId,
    int LoanTermsVersion,
    Guid ProjectedCashFlowId,
    int FlowSequenceNumber,
    string FlowType,
    string Component,
    DateOnly DueDate,
    string Currency,
    decimal ExpectedAmount,
    decimal AttributedAmount,
    decimal OutstandingAmount,
    string FulfillmentStatus,
    string TimingStatus,
    int DaysPastDue,
    int? DaysLate,
    decimal? PriorExpectedAmount,
    int ReceiptCount,
    string Attention);

/// <summary>Book-wide totals for one component and currency inside the window.</summary>
public sealed record LoanObligationAgendaTotalDto(
    string Component,
    string Currency,
    int LoanCount,
    int ObligationCount,
    decimal ExpectedAmount,
    decimal AttributedAmount,
    decimal OutstandingAmount,
    decimal PastDueOutstandingAmount,
    decimal ExcessAmount);

/// <summary>
/// How one loan's obligations were read. <see cref="ViewStatus"/> is the loan view's own status
/// (<c>Current</c>, <c>Partial</c>, <c>Unavailable</c>) or <c>ReadFailed</c> when the read itself
/// failed.
/// </summary>
public sealed record LoanObligationAgendaLoanDto(
    Guid LoanId,
    string? FacilityName,
    string LoanStatus,
    string ViewStatus,
    string StatusDetail,
    LoanObligationProjectionBasisDto? Basis,
    int ObligationCount,
    int PastDueCount,
    int UnattributedReceiptCount,
    int PossibleDuplicateReceiptCount,
    int RetiredObligationCount,
    LoanObligationReconciliationContextDto? Reconciliation,
    IReadOnlyList<string> Warnings);
