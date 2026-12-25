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

    /// <summary>
    /// What a deposit or payment can settle. The reviewer must choose one, even when only one fits: an
    /// equal amount does not prove what it was for.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BankSettlementOption>? Settlements { get; init; }
}

/// <summary>One posted, open item this bank movement can settle.</summary>
/// <param name="Id">Opaque key the reviewer sends back; the server derives the item again from it.</param>
/// <param name="Kind">What is settled: <c>Capital call</c>, <c>Payable</c> or <c>Loan</c>.</param>
/// <param name="DueDate">When a capital call is due, or the date a payable was accrued or a loan activity recorded.</param>
/// <param name="OpenAmount">The exact amount still open before this movement.</param>
public sealed record BankSettlementOption(
    string Id,
    string Kind,
    string Reference,
    string Party,
    DateOnly DueDate,
    string OpenAmount,
    string OffsetAccountPath)
{
    public const string PayableKind = "Payable";
    public const string PayablePrefix = "payable:";
    public const string LoanKind = "Loan";
    public const string LoanPrefix = "loan:";

    /// <summary>
    /// Whether an option ID names a payable. Every other ID needs capital-call and loan access, so an unknown one is refused.
    /// </summary>
    public static bool IsPayable(string? id) => id?.Trim().StartsWith(PayablePrefix, StringComparison.Ordinal) == true;

    /// <summary>Whether an option ID names a recorded loan activity.</summary>
    public static bool IsLoan(string? id) => id?.Trim().StartsWith(LoanPrefix, StringComparison.Ordinal) == true;
}

/// <summary>The other account's own reconciliation case for one bank transfer. Both cases share one journal.</summary>
public sealed record BankTransferCounterpart(
    string BreakId,
    Guid FinancialAccountId,
    string AccountName,
    string ExternalTransactionId);
