using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>One account's case for a bank transfer, with the comparison it came from.</summary>
public sealed record BankTransferSide(ReconciliationBreakQueueItem Item, StatementRunWorkflowResult Run, string AccountName, Guid? EntityId);

/// <summary>
/// A transfer between two of the fund's own accounts leaves the ledger short on both. One journal
/// corrects both cases, and only when each bank confirms its own side.
/// </summary>
public static partial class BankJournalProposalPolicy
{
    private const string OneTransferCategory = "Transfer";

    public static bool IsTransfer(ReconciliationBreakQueueItem item) =>
        item.StatementEvidence?.Match.BankActivity?.Classifications is [{ Category: OneTransferCategory }];

    /// <summary>
    /// The open cases that hold the other side of this transfer, chosen by the cash-transfer tracer from
    /// every open bank movement of the fund. Several cases can hold one movement after a renewed comparison.
    /// </summary>
    public static (IReadOnlyList<ReconciliationBreakQueueItem> Counterparts, string? BlockedReason) FindTransferCounterparts(
        ReconciliationBreakQueueItem item, IReadOnlyList<ReconciliationBreakQueueItem> population)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(population);
        if (Observe(item) is not [{ } own])
            return ([], NotEligible);

        // The same movement can sit in an older case of this account. It is not a second transfer.
        var observed = population.Where(other => other.BreakId != item.BreakId && other.FundProfileId == item.FundProfileId &&
                other.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview &&
                other.Lineage?.ClearedAt is null)
            .SelectMany(other => Observe(other).Select(movement => (Item: other, Movement: movement))).ToArray();
        var fund = Guid.Empty;
        var movements = observed.Select(row => row.Movement).Prepend(own).ToArray();
        var trace = CashTransferTracer.Trace(
            movements.Select(movement => movement.FundAccountId).Distinct()
                .Select(account => new CashTransferTraceAccount(account, fund, account.ToString("D"), "Bank", null)).ToArray(),
            movements, new(own.BookingDate.AddDays(CashTransferTracer.DefaultWindowDays)), DateTimeOffset.UnixEpoch);

        bool IsOwn(CashTransferLegDto? leg) => leg is not null && leg.FundAccountId == own.FundAccountId &&
            leg.BookingDate == own.BookingDate && leg.Amount == own.Amount;
        var found = trace.Transfers.Where(transfer => transfer.Currency == own.Currency && (IsOwn(transfer.Outflow) || IsOwn(transfer.Inflow))).ToArray();
        if (found.Length > 1 || found.Any(transfer => transfer.Status == CashTransferTraceStatus.Ambiguous))
            return ([], "More than one movement fits this transfer. Compare the bank references and record the journal manually.");
        if (found is not [{ Outflow: { } outflow, Inflow: { } inflow } pair])
            return ([], "No other account of this fund has an open case for the opposite movement. " +
                "Reconcile the other account's statement, or check whether the ledger already holds that side on its own.");

        var other = IsOwn(outflow) ? inflow : outflow;
        if (pair.DaysBetweenLegs != 0)
            return ([], $"The banks booked this transfer on different days ({outflow.BookingDate:yyyy-MM-dd} out, {inflow.BookingDate:yyyy-MM-dd} in). " +
                "Cash was in transit between them, so record each side on its own date.");
        return (observed.Where(row => row.Movement.FundAccountId == other.FundAccountId && row.Movement.BookingDate == other.BookingDate &&
            row.Movement.Amount == other.Amount && row.Movement.Currency == own.Currency &&
            string.Equals(row.Movement.ExternalId, other.Reference, StringComparison.OrdinalIgnoreCase)).Select(row => row.Item).ToArray(), null);
    }

    /// <summary>The exact two-cash-line journal for both cases, seen from <paramref name="own"/>.</summary>
    public static BankJournalReview EvaluateTransfer(BankTransferSide own, BankTransferSide other, AccountingConfigurationWorkspaceDto chart)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(other);
        if (Verify(own.Item, own.Run, out var signed) is { } blocked)
            return BankJournalReview.Block(blocked);
        if (!IsTransfer(own.Item))
            return BankJournalReview.Block(NotEligible);
        if (!IsTransfer(other.Item))
            return BankJournalReview.Block($"The bank for {other.AccountName} does not call the opposite movement a transfer. " +
                "Confirm what it is and record the journal manually.");
        if (Verify(other.Item, other.Run, out var opposite) is { } otherBlocked)
            return BankJournalReview.Block($"The other side of this transfer, in {other.AccountName}, cannot be used yet. {otherBlocked}");
        var bank = own.Item.StatementEvidence!.Match.BankActivity!;
        var otherBank = other.Item.StatementEvidence!.Match.BankActivity!;
        var movement = bank.Classifications![0];
        if (opposite != -signed || bank.Currency != otherBank.Currency || bank.AccountId == otherBank.AccountId ||
            movement.BookingDate != otherBank.Classifications![0].BookingDate ||
            own.Item.TenantId != other.Item.TenantId || own.Item.CompanyId != other.Item.CompanyId)
            return BankJournalReview.Block(NotEligible);
        if (own.Item.FundProfileId != other.Item.FundProfileId || own.Item.LedgerBookId != other.Item.LedgerBookId ||
            own.Item.AccountingPeriodId != other.Item.AccountingPeriodId)
            return BankJournalReview.Block("The two accounts are reconciled to different ledger books or periods, so one journal cannot record both sides.");
        if (own.EntityId != other.EntityId)
            return BankJournalReview.Block("The two accounts belong to different legal entities. Record this as an intercompany transfer.");
        if (VerifyChart(own.Item, bank.Currency, chart, out var book) is { } chartBlocked)
            return BankJournalReview.Block(chartBlocked);

        var nodes = ActiveNodes(chart);
        if (CashNodes(nodes, bank) is not [var cash] || CashNodes(nodes, otherBank) is not [var otherCash] || !HasUniqueNodes(chart, nodes))
            return BankJournalReview.Block("Review the chart for one unambiguous cash account for each side of the transfer.");

        // Both cases must confirm the same terms, so the order never depends on which one is open.
        var sides = new[] { (Side: own, Cash: cash), (Side: other, Cash: otherCash) };
        if (signed > 0)
            Array.Reverse(sides);
        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            Rule = "bank-transfer-proposal-v1",
            own.Item.TenantId,
            own.Item.CompanyId,
            own.Item.AccountingPeriodId,
            book.LedgerBookId,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion,
            chart.ConfigurationVersion,
            Sides = sides.Select(side => new
            {
                side.Side.Item.BreakId,
                side.Side.Item.SourceBreakId,
                side.Side.Item.StatementEvidence!.RunId,
                side.Side.Item.StatementEvidence.MatchArtifactSha256,
                side.Side.Run.BankEvidenceDigest,
                Bank = side.Side.Item.StatementEvidence.Match.BankActivity,
                side.Side.EntityId,
                side.Cash
            })
        }));
        return new(new(fingerprint, movement.Category, movement.Rule, movement.LineId, bank.Feed[0].LineId, movement.BookingDate,
            Math.Abs(signed).ToString(CultureInfo.InvariantCulture), bank.Currency,
            signed > 0 ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit,
            cash.Path, [otherCash.Path], chart.ConfigurationVersion)
        {
            Counterpart = new(other.Item.BreakId, otherBank.AccountId, other.AccountName,
                other.Item.StatementEvidence!.Match.SourceAllocations[0].ExternalTransactionId!)
        }, null)
        { ExternalAccountId = own.Run.Import.ExternalAccountId };
    }

    private static CashMovementObservation[] Observe(ReconciliationBreakQueueItem item)
    {
        if (item.StatementEvidence is not { Match: { BankActivity: { Classifications: { Count: > 0 } rows } bank } match } evidence)
            return [];
        var bankId = rows.Count == 1 && match.SourceAllocations is [{ ExternalTransactionId: { } id }] && !string.IsNullOrWhiteSpace(id) ? id.Trim() : null;
        return rows.Where(row => TryAmount(row.Amount, out _)).Select(row => new CashMovementObservation(bank.AccountId,
            CashMovementSource.StatementEvidence, evidence.RunId, row.BookingDate, row.ValueDate,
            decimal.Parse(row.Amount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture),
            bank.Currency, DeclaredTransfer: row.Category == OneTransferCategory, ExternalId: bankId ?? row.LineId.ToString("D"),
            TypeLabel: row.Category)).ToArray();
    }
}
