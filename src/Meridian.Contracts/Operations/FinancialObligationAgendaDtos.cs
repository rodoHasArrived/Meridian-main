namespace Meridian.Contracts.Operations;

/// <summary>
/// Read-only financial obligation agenda: dated expectations and deadlines from several owning
/// domains placed on one list. Each source keeps its own figures and status vocabulary; the agenda
/// only places rows on dates, labels attention and totals amounts within one category and currency.
/// It requests no projection, runs no reconciliation, opens no case and posts nothing.
/// </summary>
/// <remarks>
/// <para>Every source is reported in <see cref="Sources"/> with its own availability. A source that is
/// not authorized, not configured, needs a ledger book, or failed to read contributes no rows and is
/// never counted as zero.</para>
/// <para><see cref="Status"/> is <c>Current</c> when every requested source is included, <c>Partial</c>
/// when at least one is not, and <c>Unavailable</c> when none is.</para>
/// </remarks>
public sealed record FinancialObligationAgendaDto(
    DateOnly AsOf,
    int HorizonDays,
    int DueSoonDays,
    Guid? LedgerBookId,
    string Status,
    string StatusDetail,
    IReadOnlyList<FinancialObligationAgendaSourceDto> Sources,
    IReadOnlyList<FinancialObligationAgendaItemDto> Items,
    IReadOnlyList<FinancialObligationAgendaTotalDto> Totals,
    IReadOnlyList<string> Warnings,
    DateTimeOffset GeneratedAt);

/// <summary>
/// One source's contribution. <see cref="Status"/> is <c>Included</c>, <c>Partial</c> (rows included
/// with a source warning), <c>Unavailable</c> (the source answered but established nothing),
/// <c>RequiresLedgerBook</c>, <c>NotAuthorized</c>, <c>NotConfigured</c>, <c>NoRetainedObservation</c>,
/// <c>NoAuthority</c> (Meridian holds no record that could establish these rows) or <c>ReadFailed</c>.
/// </summary>
/// <param name="Source"><c>Loans</c>, <c>BondIncome</c>, <c>CapitalCalls</c>, <c>Dividends</c>, <c>Settlements</c> or <c>Intercompany</c>.</param>
/// <param name="ObservedAsOf">The date of the retained observation the rows come from, when it differs from a live read.</param>
/// <param name="Authority">The owning read model, for drill-through and audit.</param>
public sealed record FinancialObligationAgendaSourceDto(
    string Source,
    string Label,
    string Status,
    string Detail,
    int ItemCount,
    DateOnly? ObservedAsOf,
    string Authority);

/// <summary>
/// One dated row. Amounts are present only when the owning source establishes them; otherwise they
/// are null and <see cref="AmountBasis"/> says why. A null amount is never zero.
/// </summary>
/// <param name="Category"><c>DebtService</c>, <c>Income</c>, <c>CapitalCall</c>, <c>Settlement</c>, <c>CorporateAction</c> or <c>Intercompany</c>.</param>
/// <param name="EventKind">The source's own kind, for example <c>Interest</c>, <c>Coupon</c>, <c>PaymentDate</c> or <c>AgreementExpiry</c>.</param>
/// <param name="Direction"><c>Receivable</c>, <c>Payable</c> or <c>None</c> when the row is a deadline without cash.</param>
/// <param name="SettledAmount">Received, paid or covered by the source's own evidence; never inferred from a passed date.</param>
/// <param name="SourceStatus">The owning source's status, unchanged.</param>
/// <param name="Attention">
/// <c>PastDue</c> (amount outstanding, or a deadline the source still reports as open, after its date),
/// <c>NeedsReview</c> (the source reports a dispute, an unposted receipt or incomplete evidence),
/// <c>DueToday</c>, <c>DueSoon</c>, <c>Covered</c>, <c>Scheduled</c>, or <c>Elapsed</c> when the date
/// passed and the source does not track the outcome.
/// </param>
/// <param name="DrillThrough">Workstation route of the owning screen, when one exists.</param>
public sealed record FinancialObligationAgendaItemDto(
    string ItemId,
    string Source,
    string Category,
    string EventKind,
    string Subject,
    string? SubjectId,
    DateOnly DueDate,
    string DateKind,
    string Direction,
    string? Currency,
    decimal? ExpectedAmount,
    decimal? SettledAmount,
    decimal? OutstandingAmount,
    string AmountBasis,
    string SourceStatus,
    string Attention,
    string Detail,
    string? DrillThrough);

/// <summary>Totals for rows with established amounts, within one category and currency. Currencies are never combined.</summary>
public sealed record FinancialObligationAgendaTotalDto(
    string Category,
    string Currency,
    int ItemCount,
    decimal ExpectedAmount,
    decimal SettledAmount,
    decimal OutstandingAmount,
    decimal PastDueOutstandingAmount);
