using Meridian.Contracts.Ledger;

namespace Meridian.Contracts.Reconciliation;

/// <summary>Read-only projection of an eligible bank movement in the authorized book's chart.
/// The proposal fingerprint is an optimistic concurrency token, never posting authority.</summary>
public sealed record BankJournalProposal(
    string Fingerprint,
    string Category,
    string Rule,
    Guid StatementLineId,
    Guid BankLineId,
    DateOnly AccountingDate,
    string Amount,
    string Currency,
    AccountingTemplateLineSideDto CashSide,
    string CashAccountPath,
    IReadOnlyList<string> OffsetAccountPaths,
    string ChartVersion);
