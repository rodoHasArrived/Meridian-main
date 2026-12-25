using System.Text.Json.Serialization;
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
    string ChartVersion)
{
    /// <summary>The verified other side when the movement is a transfer between the fund's own accounts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BankTransferCounterpart? Counterpart { get; init; }
}

/// <summary>The other account's own reconciliation case for one bank transfer. Both cases share one journal.</summary>
public sealed record BankTransferCounterpart(
    string BreakId,
    Guid FinancialAccountId,
    string AccountName,
    string ExternalTransactionId);
