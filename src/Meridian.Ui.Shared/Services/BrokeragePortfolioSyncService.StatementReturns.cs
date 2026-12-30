using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;
using Meridian.FSharp.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Trace a measured movement to the accepted event and its accounting decision.</summary>
public sealed record ReturnMovement(DateOnly Date, decimal Amount, string Currency, string Category,
    string TransactionId, string? EconomicId, string? Revision, string? Run, string Decision,
    Guid? Journal, string? Evidence, Guid? Counterparty = null, string? OtherEconomicId = null,
    string? OtherRevision = null, Guid? Batch = null)
{
    internal StatementTradeReceipt? Trade { get; init; }
    internal bool Capital => StatementReturns.IsCapital(Category);
    internal bool TransferUnconfirmed { get; init; }
    internal ReturnCashObservation Observation => new(TransactionId, Date, Amount, Currency, Category, Run is not null);

    internal AccountCapitalFlow CapitalFlow(Guid account) => new(account, TransactionId, Date, Amount, Category == "Transfer")
    {
        Currency = Currency,
        TransferJournal = Category == "Transfer" ? Journal : null,
        TransferUnconfirmed = TransferUnconfirmed,
        Counterparty = Counterparty,
        EconomicId = EconomicId,
        Revision = Revision,
        OtherEconomicId = OtherEconomicId,
        OtherRevision = OtherRevision
    };
}

public sealed partial class BrokeragePortfolioSyncService
{
    internal static AccountReturnHistory ProjectHistory(Guid account, string currency,
        IReadOnlyList<AccountBalanceSnapshotDto> timeline, IReadOnlyList<BrokerageCashFlowEntryDto> synced,
        BrokerageActivityCoverageReportDto coverage, StatementReturnEvidence evidence)
    {
        var balances = timeline.OrderBy(b => b.AsOfDate).ToArray();
        if (balances.Length < 2 || balances.DistinctBy(b => b.AsOfDate).Count() != balances.Length
            || balances.Any(b => b.AccountId != account || b.SecuritiesMarketValue is null || b.PendingSettlement is not (null or 0)))
            return new([], [], ["Verify distinct closing balances, securities values and unsettled cash for this account."], []);
        if (CashCurrency(currency) is null || balances.Any(b => CashCurrency(b.Currency) != currency))
            return new([], [], [$"Supply balances in {currency}. Currency translation is unavailable."], []);

        var from = balances[0].AsOfDate;
        var to = balances[^1].AsOfDate;
        var (ordered, issues) = ProjectMovements(currency, from, to, synced, coverage, evidence, requireCoverage: true);
        var values = balances.Select(b => new AccountValuation(b.AsOfDate, ReturnEquity(b))).ToArray();
        var snapshots = balances.Select(b => new ReturnCashBalance(b.AsOfDate, b.CashBalance, ReturnEquity(b) - b.CashBalance)).ToArray();
        var observations = ordered.Select(m => m.Observation).ToArray();
        var bridge = StatementReturns.Bridge(snapshots, observations);
        foreach (var residual in bridge.Residuals)
            issues.Add(FormattableString.Invariant($"Unexplained cash residual {residual.Difference} {currency} at {residual.Date:yyyy-MM-dd}. Reconcile missing or duplicated activity and settlement dates."));

        var controls = new List<ReturnCashControl>();
        foreach (var window in evidence.Windows)
        {
            if (window.OpeningCash is { } opening && window.Start != DateOnly.MinValue)
                controls.Add(new(window.Start.AddDays(-1), opening, window.RunId));
            if (window.ClosingCash is { } closing)
                controls.Add(new(window.End, closing, window.RunId));
        }
        foreach (var disputed in StatementReturns.DisputedControls(snapshots[0], to, observations, [.. controls]))
            issues.Add(FormattableString.Invariant($"Cash control for {disputed.Source} on {disputed.Date:yyyy-MM-dd} reports {disputed.Cash} {currency}. Reconcile the recorded balance before measuring returns."));

        var notes = new List<string>();
        if (issues.Count == 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Opening {bridge.Opening} + net capital {bridge.Capital} + investment cash {bridge.InvestmentCash} + change in securities and accruals {bridge.Revaluation} = closing {bridge.Closing} {currency}."));
            // The family panel has account-read authority. Retain ledger identities and
            // free-form review evidence only on the internal, account-scoped history.
            var reviewed = ordered.Count(m => m.Run is not null && m.Category != "Duplicate");
            notes.Add($"{reviewed} reviewed statement movement(s). Broker confirmations are counted once.");
        }

        return new(values, [.. ordered.Where(m => m.Capital).Select(m => m.CapitalFlow(account))], issues, notes)
        { Currency = currency, Movements = ordered };
    }

    private static (ReturnMovement[] Movements, List<string> Issues) ProjectMovements(
        string currency, DateOnly from, DateOnly to, IReadOnlyList<BrokerageCashFlowEntryDto> synced,
        BrokerageActivityCoverageReportDto coverage, StatementReturnEvidence evidence, bool requireCoverage)
    {
        var issues = evidence.Issues.ToList();
        var statement = new List<ReturnWindow>();
        foreach (var window in evidence.Windows)
        {
            if (CashCurrency(window.Currency) != currency || window.Start == default || window.Start > window.End
                || string.IsNullOrWhiteSpace(window.RunId))
                issues.Add($"Check statement dates, identity and {currency} denomination for {window.RunId}.");
            else
                statement.Add(new(window.Start, window.End));
        }
        var broker = new List<ReturnWindow>();
        if (coverage.Status is "Gaps" or "Covered" or "NoWindow")
        {
            foreach (var interval in coverage.CoveredIntervals)
                if (StatementReturns.CompleteDays(interval.FromInclusive, interval.UntilExclusive) is { } days)
                    broker.Add(days);
        }
        if (requireCoverage)
            foreach (var gap in StatementReturns.Gaps(from, to, [.. statement, .. broker]))
                issues.Add($"Sync or supply accepted activity from {gap.First:yyyy-MM-dd} through {gap.Last:yyyy-MM-dd}.");

        var events = new Dictionary<string, ReturnMovement>(StringComparer.Ordinal);
        var transactions = new Dictionary<string, ReturnMovement>(StringComparer.Ordinal);
        var duplicates = new List<ReturnMovement>();
        foreach (var decision in evidence.Decisions)
        {
            var source = decision.Source;
            var row = source.Record;
            if (row.TradeDate == default)
            {
                issues.Add($"Supply the missing activity date for {source.EconomicId}.");
                continue;
            }
            if (row.TradeDate <= from || row.TradeDate > to)
                continue;

            var id = string.IsNullOrWhiteSpace(row.ExternalTransactionId) ? source.EconomicId : row.ExternalTransactionId;
            if (string.IsNullOrWhiteSpace(source.EconomicId) || string.IsNullOrWhiteSpace(source.RevisionId)
                || string.IsNullOrWhiteSpace(source.RunId) || CashCurrency(row.Currency) != currency)
            {
                issues.Add($"{row.TradeDate:yyyy-MM-dd} {id}: restore the statement identity, revision and {currency} denomination.");
                continue;
            }
            var category = StatementCategory(decision);
            if (category is null)
            {
                issues.Add($"{row.TradeDate:yyyy-MM-dd} {id}: unclassified or unresolved ({decision.Status}). Review statement accounting and post or independently resolve the movement.");
                continue;
            }
            var journal = decision.Recognition;
            var review = decision.Review;
            var trade = decision.Trade;
            var cash = category == "Declaration" ? 0m : row.CashMovement;
            if (trade is not null)
                cash = trade.Cash;
            else if (category is "Purchase" or "Sale" && StatementTradeLedger.IsTrade(source))
            {
                if (StatementTradeCash.Read(row) is not { } terms)
                {
                    issues.Add($"{id}: reconcile trade amounts and fees before measuring returns.");
                    continue;
                }
                cash = row.Quantity > 0m ? -terms.Net : terms.Net;
            }
            var movement = new ReturnMovement(row.TradeDate, cash, currency, category, id,
                source.EconomicId, source.RevisionId, source.RunId, trade is not null
                    ? trade.FromOrder ? "Verified broker execution" : trade.SelfAttested ? "Self-attested statement trade" : "Posted statement trade"
                    : journal is not null && decision.Status == ClassificationStatus.Posted
                    ? $"Posted {journal.Treatment}" + (journal.RuleId is null ? "" : $" rule {journal.RuleId} v{journal.RuleRevision}")
                    : $"Approved exclusion {review?.CommandId}",
                decision.Status == ClassificationStatus.Posted ? trade?.PrincipalJournalId ?? journal?.JournalEntryId : null,
                review?.EvidenceId ?? journal?.Key, review?.Review?.CounterpartyAccountId,
                review?.Review?.CounterpartyEconomicId, review?.Review?.CounterpartyRevisionId, source.BatchId)
            { Trade = trade };

            if (decision.Status == ClassificationStatus.Excluded && review?.Review?.CounterpartyEconomicId is not null)
                duplicates.Add(movement);
            else if (events.TryGetValue(source.EconomicId, out var prior) || transactions.TryGetValue(id, out prior))
            {
                if (prior != movement)
                    issues.Add($"Resolve overlapping statement revisions for {id}.");
            }
            else
            {
                transactions.Add(id, movement);
                events.Add(source.EconomicId, movement);
            }
        }

        // An independently approved copy may carry the ID that the broker kept.
        // Bind that ID only to the exact surviving event and revision. The F# rule
        // still checks the provider's date, category, amount and currency.
        foreach (var copy in duplicates)
        {
            if (copy.OtherEconomicId is null || !events.TryGetValue(copy.OtherEconomicId, out var kept)
                || kept.Revision != copy.OtherRevision || kept.Amount != copy.Amount || kept.Date != copy.Date
                || copy.EconomicId == kept.EconomicId || copy.Category != kept.Category
                || (transactions.TryGetValue(copy.TransactionId, out var existing) && existing != kept))
                issues.Add($"Verify the retained transaction and revision for duplicate {copy.TransactionId}.");
            else
                transactions[copy.TransactionId] = kept;
        }

        var candidates = events.Values.ToList();
        var syncRows = new List<(ReturnMovement Movement, string? Symbol)>();
        foreach (var entry in synced)
        {
            var date = DateOnly.FromDateTime(entry.PostedAt.UtcDateTime);
            if (date <= from || date > to)
                continue;
            var identity = !string.IsNullOrWhiteSpace(entry.TransactionId) && transactions.TryGetValue(entry.TransactionId, out var retained)
                ? retained.TransactionId : entry.TransactionId;
            var category = StatementReturns.BrokerCategory(entry.Category, entry.IsFinancingCharge, entry.Amount);
            syncRows.Add((new ReturnMovement(date, entry.Amount, CashCurrency(entry.Currency) ?? string.Empty,
                category, identity, null, null, null, "Synchronized", null, entry.TransactionId)
            { TransferUnconfirmed = UnconfirmedTransfer(entry, coverage) }, entry.Symbol));
        }

        var proofs = candidates.Where(m => m.Trade is not null).Select(m => m.Trade!.Confirmation(m.Observation)).ToArray();
        var confirmations = proofs.Length == 0 || syncRows.Count == 0 ? null :
            TradeConfirmations.Classify(proofs, [.. transactions.Keys], [.. broker],
                [.. syncRows.Select(s => new BrokerTradeCash(s.Movement.Observation, s.Symbol!))]);
        for (var i = 0; i < syncRows.Count; i++)
        {
            var row = syncRows[i].Movement;
            if (confirmations?[i] == CashTreatment.ConfirmingCopy)
                continue;
            if (confirmations?[i] == CashTreatment.ConflictingIdentity)
                issues.Add($"Reconcile the fill and fee components for {row.TransactionId} on {row.Date:yyyy-MM-dd}.");
            candidates.Add(row);
        }

        var decisions = StatementReturns.Classify(currency, [.. statement], [.. broker], [.. candidates.Select(m => m.Observation)]);
        var accepted = new List<ReturnMovement>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var movement = candidates[i];
            switch (decisions[i])
            {
                case CashTreatment.Include:
                    accepted.Add(movement);
                    break;
                case CashTreatment.ConfirmingCopy:
                    break;
                case CashTreatment.IncompleteBrokerDay:
                    issues.Add($"Verify broker row {movement.TransactionId} against the statement or sync all of {movement.Date:yyyy-MM-dd}.");
                    break;
                case CashTreatment.PossibleDuplicate:
                    issues.Add($"Confirm whether broker row {movement.TransactionId} duplicates statement activity on {movement.Date:yyyy-MM-dd}.");
                    break;
                case CashTreatment.MissingFromOtherSource:
                    issues.Add($"Reconcile {movement.TransactionId} on {movement.Date:yyyy-MM-dd}. One complete source omits this capital movement.");
                    break;
                default:
                    issues.Add($"Reconcile {movement.TransactionId} on {movement.Date:yyyy-MM-dd}. Check transaction identity, classification, currency and amount.");
                    break;
            }
        }
        foreach (var copy in duplicates)
            accepted.Add(copy with { Amount = 0m, Category = "Duplicate" });

        return ([.. accepted.OrderBy(m => m.Date).ThenBy(m => m.TransactionId, StringComparer.Ordinal)],
            [.. issues.Distinct(StringComparer.Ordinal)]);
    }

    private static string? StatementCategory(ClassificationDecision decision)
    {
        if (decision is { Status: ClassificationStatus.Posted, Trade: { } receipt } && StatementTradeLedger.IsTrade(decision.Source))
            return receipt.Cash < 0m ? "Purchase" : "Sale";
        if (decision is { Status: ClassificationStatus.Posted, Recognition: { } claim }
            && claim.JournalEntryId != Guid.Empty && claim.Treatment == decision.Treatment
            && TransactionClassifier.SameRevision(claim.Source, decision.Source))
            return claim.Treatment switch
            {
                StatementTreatment.InternalTransfer => "Transfer",
                StatementTreatment.CashInterest => "Interest",
                StatementTreatment.DividendDeclaration => "Declaration",
                StatementTreatment.DividendReceipt => "Dividend",
                StatementTreatment.Commission => "Fee",
                StatementTreatment.WithholdingTax => WithholdingTaxCategory,
                StatementTreatment.BorrowFee or StatementTreatment.PaymentInLieu => "Financing",
                _ => null
            };

        if (decision is not
            {
                Status: ClassificationStatus.Excluded,
                Review: { Review: { Action: ClassificationReviewAction.ApproveExclusion } review } change
            }
            || string.IsNullOrWhiteSpace(change.EvidenceId) || !TransactionClassifier.SameRevision(review.Source, decision.Source))
            return null;
        // The review names a possible duplicate. Its own economic category must
        // independently agree with the survivor before its ID can confirm that row.
        var row = decision.Source.Record;
        if (review.CounterpartyEconomicId is not null && StatementTradeLedger.IsTrade(decision.Source) && StatementTradeLedger.Supported(row))
            return row.Quantity > 0m ? "Purchase" : "Sale";
        static string Code(string? type) => BrokerCashTransferTypes.TryClassify(type, out var normalized)
            ? normalized! : type ?? string.Empty;
        return StatementReturns.ReviewedCategory(Code(row.ActivityType), Code(row.ProviderActivityCode), Code(row.ActivitySubtype),
            row.CashMovement, row.Quantity, row.Price, row.SecurityId.HasValue, row.Symbol);
    }
}
