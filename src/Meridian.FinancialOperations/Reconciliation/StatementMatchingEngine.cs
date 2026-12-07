namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Matches normalized broker statement positions, cash balances, and transactions against
/// Meridian's internal portfolio, cash, and ledger views using deterministic staged rules.
/// Transaction matching uses retained external IDs before evaluating unique economic pairs
/// and bounded one-to-many or many-to-one settlement groups.
/// </summary>
public sealed partial class StatementMatchingEngine
{
    private const string PositionExactRuleId = "statement-position-exact-v1";
    private const string PositionToleranceRuleId = "statement-position-tolerance-v1";
    private const string PositionCandidateRuleId = "statement-position-candidate-v1";
    private const string PositionBreakRuleId = "statement-position-break-v1";
    private const string CashExactRuleId = "statement-cash-exact-v1";
    private const string CashToleranceRuleId = "statement-cash-tolerance-v1";
    private const string CashCandidateRuleId = "statement-cash-candidate-v1";
    private const string CashBreakRuleId = "statement-cash-break-v1";
    private const string TransactionExternalIdRuleId = "statement-transaction-external-id-v1";
    private const string TransactionExactRuleId = "statement-transaction-exact-v1";
    private const string TransactionToleranceRuleId = "statement-transaction-tolerance-v1";
    private const string TransactionSplitRuleId = "statement-transaction-split-v1";
    private const string TransactionCandidateRuleId = "statement-transaction-candidate-v1";
    private const string TransactionBreakRuleId = "statement-transaction-break-v1";
    private const int MaxTransactionSplitLegs = 4;

    public StatementMatchingResult Run(StatementMatchingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ToleranceProfile);

        var results = new List<StatementMatchResult>(
            request.StatementPositions.Count + request.StatementCashBalances.Count + request.StatementTransactions.Count
            + request.InternalPositions.Count + request.InternalCashBalances.Count + request.InternalLedgerTransactions.Count);

        MatchPositions(request, results);
        MatchCash(request, results);
        MatchTransactions(request, results);

        return new StatementMatchingResult(results);
    }

    private static void MatchPositions(StatementMatchingRequest request, List<StatementMatchResult> results)
    {
        var matchedStatements = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedInternal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tolerance = request.ToleranceProfile;

        MatchStage(
            request.StatementPositions,
            request.InternalPositions,
            PartitionOf,
            PartitionOf,
            matchedStatements,
            matchedInternal,
            (statement, internalPosition) => SamePositionIdentity(statement, internalPosition)
                && statement.Quantity == internalPosition.Quantity
                && OptionalMarketValueEquals(statement.MarketValue, internalPosition.MarketValue)
                && (tolerance.Rules is null || OptionalPriceEquals(PositionPrice(statement), PositionPrice(internalPosition))),
            static (_, _) => 0m,
            (statement, internalPosition) => CreatePositionResult(
                statement,
                internalPosition,
                StatementMatchTier.Exact,
                1.00m,
                [PositionExactRuleId],
                PositionVariance(statement, internalPosition),
                new StatementMatchTolerance(0m, 0m),
                "Exact position match on account, security, as-of date, quantity, and market value when provided."),
            results);

        if (tolerance.Rules is { } rules)
        {
            MatchConfiguredPositionRules(request, matchedStatements, matchedInternal, rules, results);
        }
        else
        {
            MatchStage(
                request.StatementPositions,
                request.InternalPositions,
                PartitionOf,
                PartitionOf,
                matchedStatements,
                matchedInternal,
                (statement, internalPosition) => SamePositionIdentity(statement, internalPosition)
                    && Abs(statement.Quantity - internalPosition.Quantity) <= tolerance.PositionQuantity
                    && OptionalMarketValueWithinTolerance(statement.MarketValue, internalPosition.MarketValue, tolerance.PositionMarketValue),
                static (statement, internalPosition) => PositionVariance(statement, internalPosition).LargestAbsoluteAmount,
                (statement, internalPosition) => CreatePositionResult(
                    statement,
                    internalPosition,
                    StatementMatchTier.Tolerance,
                    ConfidenceFromVariance(PositionVariance(statement, internalPosition).LargestAbsoluteAmount, PositionToleranceAmount(statement, internalPosition, tolerance)),
                    [PositionToleranceRuleId],
                    PositionVariance(statement, internalPosition),
                    new StatementMatchTolerance(tolerance.PositionQuantity, StatementMarketValueTolerance(statement, internalPosition, tolerance)),
                    "Position matched inside configured quantity and market-value tolerances."),
                results);
        }

        MatchBestCandidate(
            request.StatementPositions,
            request.InternalPositions,
            PartitionOf,
            PartitionOf,
            matchedStatements,
            matchedInternal,
            (statement, internalPosition) => SameText(statement.Account, internalPosition.Account) && SameText(statement.SecurityId, internalPosition.SecurityId),
            (statement, internalPosition) => PositionVariance(statement, internalPosition).LargestAbsoluteAmount + Math.Abs(statement.AsOfDate.DayNumber - internalPosition.AsOfDate.DayNumber),
            (statement, internalPosition) => CreatePositionResult(
                statement,
                internalPosition,
                StatementMatchTier.Candidate,
                0.55m,
                [PositionCandidateRuleId],
                PositionVariance(statement, internalPosition),
                new StatementMatchTolerance(tolerance.PositionQuantity, StatementMarketValueTolerance(statement, internalPosition, tolerance)),
                "Position candidate shares account and security but requires operator review for date or amount variance."),
            results);

        AddUnmatchedPositions(request.StatementPositions, request.InternalPositions, matchedStatements, matchedInternal, tolerance, results);
    }

    private static void MatchCash(StatementMatchingRequest request, List<StatementMatchResult> results)
    {
        var matchedStatements = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedInternal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tolerance = request.ToleranceProfile;

        MatchStage(
            request.StatementCashBalances,
            request.InternalCashBalances,
            PartitionOf,
            PartitionOf,
            matchedStatements,
            matchedInternal,
            (statement, internalCash) => SameCashIdentity(statement, internalCash) && statement.EndingBalance == internalCash.Balance,
            static (_, _) => 0m,
            (statement, internalCash) => CreateCashResult(
                statement,
                internalCash,
                StatementMatchTier.Exact,
                1.00m,
                [CashExactRuleId],
                CashVariance(statement, internalCash),
                new StatementMatchTolerance(Amount: tolerance.CashBalance),
                "Exact cash match on account, currency, statement ending balance, and internal cash balance."),
            results);

        if (tolerance.Rules is { } rules)
        {
            MatchConfiguredCashRules(request, matchedStatements, matchedInternal, rules, results);
        }
        else
        {
            MatchStage(
                request.StatementCashBalances,
                request.InternalCashBalances,
                PartitionOf,
                PartitionOf,
                matchedStatements,
                matchedInternal,
                (statement, internalCash) => SameCashIdentity(statement, internalCash)
                    && Abs(statement.EndingBalance - internalCash.Balance) <= tolerance.CashBalance,
                static (statement, internalCash) => Abs(statement.EndingBalance - internalCash.Balance),
                (statement, internalCash) => CreateCashResult(
                    statement,
                    internalCash,
                    StatementMatchTier.Tolerance,
                    ConfidenceFromVariance(Abs(statement.EndingBalance - internalCash.Balance), tolerance.CashBalance),
                    [CashToleranceRuleId],
                    CashVariance(statement, internalCash),
                    new StatementMatchTolerance(Amount: tolerance.CashBalance),
                    "Cash balance matched inside configured balance tolerance."),
                results);
        }

        MatchBestCandidate(
            request.StatementCashBalances,
            request.InternalCashBalances,
            PartitionOf,
            PartitionOf,
            matchedStatements,
            matchedInternal,
            SameCashIdentity,
            (statement, internalCash) => Abs(statement.EndingBalance - internalCash.Balance),
            (statement, internalCash) => CreateCashResult(
                statement,
                internalCash,
                StatementMatchTier.Candidate,
                0.60m,
                [CashCandidateRuleId],
                CashVariance(statement, internalCash),
                new StatementMatchTolerance(Amount: tolerance.CashBalance),
                "Cash candidate shares account and currency but exceeds configured balance tolerance."),
            results);

        AddUnmatchedCash(request.StatementCashBalances, request.InternalCashBalances, matchedStatements, matchedInternal, tolerance, results);
    }

    private static void MatchTransactions(StatementMatchingRequest request, List<StatementMatchResult> results)
    {
        var matchedStatements = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedInternal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tolerance = request.ToleranceProfile;

        RecordTransactionsOutsideStatementWindow(request, matchedStatements, matchedInternal, results);
        MatchExternalTransactionIds(request, matchedStatements, matchedInternal, results);

        MatchUniqueTransactionPairs(
            request,
            matchedStatements,
            matchedInternal,
            (statement, internalTransaction) => SameTransactionIdentity(statement, internalTransaction)
                && statement.Quantity == internalTransaction.Quantity
                && statement.NetAmount == internalTransaction.NetAmount
                && (tolerance.Rules is null || OptionalPriceEquals(TransactionPrice(statement), TransactionPrice(internalTransaction))),
            (statement, internalTransaction) => CreateTransactionResult(
                statement,
                internalTransaction,
                StatementMatchTier.Exact,
                1.00m,
                [TransactionExactRuleId],
                TransactionVariance(statement, internalTransaction),
                TransactionTolerance(tolerance),
                "Exact transaction match on account, instrument and currency, dates, type, quantity, and net amount."),
            results);

        if (tolerance.Rules is { } rules)
        {
            // Exact pairs, then exact splits, then declared rules. Within a rule pairs precede
            // splits, and both complete before the next rule gets an opportunity to match.
            MatchTransactionSplits(request, matchedStatements, matchedInternal,
                tolerance with { TransactionNetAmount = 0m }, results,
                new TransactionToleranceRule(TransactionSplitRuleId, 0m, TimeSpan.Zero, 0m), exact: true);
            foreach (var rule in rules.TransactionRules)
            {
                MatchConfiguredTransactionRule(request, matchedStatements, matchedInternal, rule, results);
                MatchTransactionSplits(request, matchedStatements, matchedInternal,
                    tolerance with { TransactionNetAmount = Math.Abs(rule.AbsoluteCashTolerance) }, results, rule);
            }
        }
        else
        {
            MatchUniqueTransactionPairs(
                request,
                matchedStatements,
                matchedInternal,
                (statement, internalTransaction) => SameTransactionIdentity(statement, internalTransaction)
                    && Abs(statement.Quantity - internalTransaction.Quantity) <= tolerance.TransactionQuantity
                    && Abs(statement.NetAmount - internalTransaction.NetAmount) <= tolerance.TransactionNetAmount,
                (statement, internalTransaction) => CreateTransactionResult(
                    statement,
                    internalTransaction,
                    StatementMatchTier.Tolerance,
                    ConfidenceFromVariance(TransactionVariance(statement, internalTransaction).LargestAbsoluteAmount, Math.Max(tolerance.TransactionQuantity, tolerance.TransactionNetAmount)),
                    [TransactionToleranceRuleId],
                    TransactionVariance(statement, internalTransaction),
                    TransactionTolerance(tolerance),
                    "Transaction matched inside configured quantity and net-amount tolerances."),
                results);
            MatchTransactionSplits(request, matchedStatements, matchedInternal, tolerance, results);
        }

        MatchUniqueTransactionPairs(
            request,
            matchedStatements,
            matchedInternal,
            (statement, internalTransaction) => Math.Abs(statement.TradeDate.DayNumber - internalTransaction.TradeDate.DayNumber) <= tolerance.CandidateDateWindowDays,
            (statement, internalTransaction) => CreateTransactionResult(
                statement,
                internalTransaction,
                StatementMatchTier.Candidate,
                0.50m,
                [TransactionCandidateRuleId],
                TransactionVariance(statement, internalTransaction),
                TransactionTolerance(tolerance),
                "Transaction candidate shares account, instrument and currency, type, and nearby dates but requires operator review."),
            results);

        AddUnmatchedTransactions(request.StatementTransactions, request.InternalLedgerTransactions, matchedStatements, matchedInternal, tolerance, results);
    }

    /// <summary>
    /// Runs one pair-matching stage: every admissible pair competes in a total deterministic order
    /// (score, then statement id, then internal id) and the kernel selects a non-overlapping
    /// assignment, so selection depends only on the population contents, never on the order either
    /// side happens to be enumerated in.
    /// </summary>
    private static void MatchStage<TStatement, TInternal>(
        IReadOnlyList<TStatement> statements,
        IReadOnlyList<TInternal> internalItems,
        Func<TStatement, PairPartition> statementPartition,
        Func<TInternal, PairPartition> internalPartition,
        HashSet<string> matchedStatements,
        HashSet<string> matchedInternal,
        Func<TStatement, TInternal, bool> isMatch,
        Func<TStatement, TInternal, decimal> scorePair,
        Func<TStatement, TInternal, StatementMatchResult> createResult,
        List<StatementMatchResult> results)
        where TStatement : class, IStatementMatchItem
        where TInternal : class, IStatementMatchItem
    {
        // Every admissible pair shares a partition, and the matched sets do not change until the
        // assignment below, so each statement scans only its own partition's unmatched items. The
        // partition keeps population order, so the pair list is the full scan's, minus pairs that
        // could never qualify.
        var internalByPartition = new Dictionary<PairPartition, List<TInternal>>();
        foreach (var internalItem in internalItems)
        {
            if (matchedInternal.Contains(internalItem.MatchId))
                continue;

            var key = internalPartition(internalItem);
            if (!internalByPartition.TryGetValue(key, out var partition))
                internalByPartition[key] = partition = [];
            partition.Add(internalItem);
        }

        var pairs = new List<(TStatement Statement, TInternal Internal, decimal Score)>();
        foreach (var statement in statements)
        {
            if (matchedStatements.Contains(statement.MatchId)
                || !internalByPartition.TryGetValue(statementPartition(statement), out var partition))
                continue;

            foreach (var internalItem in partition)
            {
                if (!isMatch(statement, internalItem))
                    continue;

                pairs.Add((statement, internalItem, scorePair(statement, internalItem)));
            }
        }

        var ordered = pairs
            .OrderBy(static pair => pair.Score)
            .ThenBy(static pair => pair.Statement.MatchId, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Internal.MatchId, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Statement.EvidenceReference, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Internal.EvidenceReference, StringComparer.Ordinal);
        foreach (var pair in ReconciliationMatchKernel.SelectDeterministicAssignment(
            ordered,
            static pair => new[] { StatementMemberKey(pair.Statement), InternalMemberKey(pair.Internal) }))
        {
            matchedStatements.Add(pair.Statement.MatchId);
            matchedInternal.Add(pair.Internal.MatchId);
            results.Add(createResult(pair.Statement, pair.Internal));
        }
    }

    private static void MatchBestCandidate<TStatement, TInternal>(
        IReadOnlyList<TStatement> statements,
        IReadOnlyList<TInternal> internalItems,
        Func<TStatement, PairPartition> statementPartition,
        Func<TInternal, PairPartition> internalPartition,
        HashSet<string> matchedStatements,
        HashSet<string> matchedInternal,
        Func<TStatement, TInternal, bool> isCandidate,
        Func<TStatement, TInternal, decimal> scoreCandidate,
        Func<TStatement, TInternal, StatementMatchResult> createResult,
        List<StatementMatchResult> results)
        where TStatement : class, IStatementMatchItem
        where TInternal : class, IStatementMatchItem
        => MatchStage(
            statements,
            internalItems,
            statementPartition,
            internalPartition,
            matchedStatements,
            matchedInternal,
            isCandidate,
            scoreCandidate,
            createResult,
            results);

    /// <summary>
    /// Deterministic one-to-many / many-to-one transaction matching over the sided kernel. Anchors
    /// are visited in ordinal id order; each anchor's candidate legs are partitioned by the same
    /// identity constraints the pair stages apply (account, instrument-and-currency, trade and
    /// settlement dates, type) BEFORE the kernel's bounded search, so the
    /// <see cref="ReconciliationMatchKernel.MaxSplitSearchCandidates"/> cap lands on legs that could
    /// actually match instead of being exhausted by larger cross-identity amounts. The accept
    /// callback then holds the subset's aggregate quantity to the transaction-quantity tolerance —
    /// legs with the right cash but the wrong share count must stay a break, because a silently
    /// absorbed quantity mismatch surfaces nowhere. Splits discover legs by net cash movement, so a
    /// zero-net-amount anchor and zero-amount legs never split (the kernel searches same-sign
    /// non-zero amounts only); such movements stay in the pair, candidate, and break lanes.
    /// </summary>
    private static void MatchTransactionSplits(
        StatementMatchingRequest request,
        HashSet<string> matchedStatements,
        HashSet<string> matchedInternal,
        StatementMatchingToleranceProfile tolerance,
        List<StatementMatchResult> results,
        TransactionToleranceRule? rule = null,
        bool exact = false)
    {
        var candidates = new List<TransactionSplit>();
        // The matched sets change only in AssignTransactionSplits below, so each side's unmatched
        // population is partitioned once per stage instead of rescanned for every anchor.
        var internalLegs = SplitLegIndex<InternalLedgerTransaction>.Create(
            request.InternalLedgerTransactions,
            matchedInternal,
            static internalTransaction => SplitPartition.Of(internalTransaction.Account, internalTransaction.TradeDate, internalTransaction.TransactionType),
            static internalTransaction => internalTransaction.TransactionId);
        var statementLegs = SplitLegIndex<NormalizedStatementTransaction>.Create(
            request.StatementTransactions,
            matchedStatements,
            static statement => SplitPartition.Of(statement.Account, statement.TradeDate, statement.TransactionType),
            static statement => statement.TransactionId);

        // Statement-anchored: one statement movement settled internally as several ledger legs.
        foreach (var statement in request.StatementTransactions
            .Where(item => !matchedStatements.Contains(((IStatementMatchItem)item).MatchId))
            .OrderBy(static item => item.TransactionId, StringComparer.Ordinal))
        {
            var legs = CollectSplitPool(
                internalLegs.Partition(SplitPartition.Of(statement.Account, statement.TradeDate, statement.TransactionType)),
                internalTransaction => SameSplitIdentity(statement, internalTransaction, rule),
                static internalTransaction => internalTransaction.TransactionId);
            if (!TryMatchSplit(
                statement.NetAmount,
                statement.Quantity,
                legs,
                static leg => leg.TransactionId,
                static leg => leg.NetAmount,
                static leg => leg.Quantity,
                tolerance,
                out var selectedLegs,
                out var amountVariance,
                out var quantityVariance,
                out var ambiguous,
                accept: subset => rule is null || AllowsTransaction(rule,
                    subset.Sum(static leg => leg.NetAmount), statement.NetAmount, TimeSpan.Zero,
                    SplitPrice(subset, static leg => leg.Quantity, TransactionPrice), TransactionPrice(statement))))
            {
                if (ambiguous)
                    candidates.Add(new([statement], legs, null));
                continue;
            }

            var result = new StatementMatchResult(
                StatementMatchKind.Transaction,
                rule is null ? (amountVariance == 0m && quantityVariance == 0m ? StatementMatchTier.Exact : StatementMatchTier.Tolerance)
                    : exact ? StatementMatchTier.Exact : StatementMatchTier.Tolerance,
                SplitConfidence(amountVariance, quantityVariance, tolerance),
                rule is null || exact ? [TransactionSplitRuleId] : [rule.RuleId, TransactionSplitRuleId],
                statement.EvidenceReference,
                null,
                new StatementMatchVariance(Quantity: quantityVariance, Amount: amountVariance),
                TransactionTolerance(tolerance),
                $"Statement transaction settled as {selectedLegs.Count} internal ledger legs sharing account, instrument and currency, dates, and type within configured tolerances.")
            {
                InternalEvidenceReferences = selectedLegs.Select(static leg => leg.EvidenceReference).ToArray(),
                BrokerRecords = [statement],
                InternalRecords = selectedLegs
            };
            candidates.Add(new([statement], selectedLegs, result));
        }

        // Internal-anchored mirror: one internal posting the custodian reports as several rows.
        foreach (var internalTransaction in request.InternalLedgerTransactions
            .Where(item => !matchedInternal.Contains(((IStatementMatchItem)item).MatchId))
            .OrderBy(static item => item.TransactionId, StringComparer.Ordinal))
        {
            var legs = CollectSplitPool(
                statementLegs.Partition(SplitPartition.Of(internalTransaction.Account, internalTransaction.TradeDate, internalTransaction.TransactionType)),
                statement => SameSplitIdentity(statement, internalTransaction, rule),
                static statement => statement.TransactionId);
            if (!TryMatchSplit(
                internalTransaction.NetAmount,
                internalTransaction.Quantity,
                legs,
                static leg => leg.TransactionId,
                static leg => leg.NetAmount,
                static leg => leg.Quantity,
                tolerance,
                out var selectedLegs,
                out var amountVariance,
                out var quantityVariance,
                out var ambiguous,
                accept: subset => rule is null || AllowsTransaction(rule,
                    internalTransaction.NetAmount, subset.Sum(static leg => leg.NetAmount), TimeSpan.Zero,
                    TransactionPrice(internalTransaction), SplitPrice(subset, static leg => leg.Quantity, TransactionPrice))))
            {
                if (ambiguous)
                    candidates.Add(new(legs, [internalTransaction], null));
                continue;
            }

            // Variance keeps the statement-minus-internal convention of the pair stages.
            var result = new StatementMatchResult(
                StatementMatchKind.Transaction,
                rule is null ? (amountVariance == 0m && quantityVariance == 0m ? StatementMatchTier.Exact : StatementMatchTier.Tolerance)
                    : exact ? StatementMatchTier.Exact : StatementMatchTier.Tolerance,
                SplitConfidence(amountVariance, quantityVariance, tolerance),
                rule is null || exact ? [TransactionSplitRuleId] : [rule.RuleId, TransactionSplitRuleId],
                null,
                internalTransaction.EvidenceReference,
                new StatementMatchVariance(Quantity: -quantityVariance, Amount: -amountVariance),
                TransactionTolerance(tolerance),
                $"Internal ledger transaction reported by the custodian as {selectedLegs.Count} statement rows sharing account, instrument and currency, dates, and type within configured tolerances.")
            {
                BrokerEvidenceReferences = selectedLegs.Select(static leg => leg.EvidenceReference).ToArray(),
                BrokerRecords = selectedLegs,
                InternalRecords = [internalTransaction]
            };
            candidates.Add(new(selectedLegs, [internalTransaction], result));
        }

        AssignTransactionSplits(candidates, matchedStatements, matchedInternal, results);
    }

    /// <summary>
    /// Collects the identity-partitioned, still-unmatched candidate legs for one split anchor in a
    /// deterministic order. A duplicated raw id keeps only its deterministically-first record,
    /// because the kernel maps legs back by id. <paramref name="partition"/> is already restricted
    /// to unmatched legs and sorted by (leg id, evidence reference), so filtering it yields the
    /// same sequence as filtering and sorting the whole population.
    /// </summary>
    private static IReadOnlyList<TLeg> CollectSplitPool<TLeg>(
        IReadOnlyList<TLeg> partition,
        Func<TLeg, bool> sharesIdentity,
        Func<TLeg, string> legId)
        where TLeg : class, IStatementMatchItem
    {
        var pool = new List<TLeg>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var leg in partition)
        {
            if (sharesIdentity(leg) && seen.Add(legId(leg)))
            {
                pool.Add(leg);
            }
        }

        return pool;
    }

    /// <summary>
    /// The identity parts every split requires on both sides, with or without a configured rule:
    /// account and transaction type compared as <see cref="SameText"/> compares them (trimmed,
    /// ordinal, case-insensitive) and the exact trade date. Partitioning is only a pre-filter;
    /// <see cref="SameSplitIdentity"/> still decides every leg.
    /// </summary>
    private readonly record struct SplitPartition(string Account, DateOnly TradeDate, string TransactionType)
    {
        public static SplitPartition Of(string? account, DateOnly tradeDate, string? transactionType)
            => new(account?.Trim() ?? string.Empty, tradeDate, transactionType?.Trim() ?? string.Empty);

        public bool Equals(SplitPartition other)
            => TradeDate == other.TradeDate
                && string.Equals(Account, other.Account, StringComparison.OrdinalIgnoreCase)
                && string.Equals(TransactionType, other.TransactionType, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Account),
                TradeDate,
                StringComparer.OrdinalIgnoreCase.GetHashCode(TransactionType));
    }

    /// <summary>
    /// One side's still-unmatched split legs, sorted once by (leg id, evidence reference) and
    /// grouped by <see cref="SplitPartition"/>. Grouping keeps the sorted order inside each group.
    /// </summary>
    private sealed class SplitLegIndex<TLeg>
        where TLeg : class, IStatementMatchItem
    {
        private readonly Dictionary<SplitPartition, TLeg[]> _partitions;

        private SplitLegIndex(Dictionary<SplitPartition, TLeg[]> partitions) => _partitions = partitions;

        public static SplitLegIndex<TLeg> Create(
            IReadOnlyList<TLeg> population,
            HashSet<string> matchedKeys,
            Func<TLeg, SplitPartition> partitionOf,
            Func<TLeg, string> legId)
            => new(population
                .Where(item => !matchedKeys.Contains(item.MatchId))
                .OrderBy(legId, StringComparer.Ordinal)
                .ThenBy(static item => item.EvidenceReference, StringComparer.Ordinal)
                .GroupBy(partitionOf)
                .ToDictionary(static group => group.Key, static group => group.ToArray()));

        public IReadOnlyList<TLeg> Partition(SplitPartition key)
            => _partitions.TryGetValue(key, out var legs) ? legs : [];
    }

    private static bool TryMatchSplit<TLeg>(
        decimal anchorNetAmount,
        decimal anchorQuantity,
        IReadOnlyList<TLeg> legs,
        Func<TLeg, string> legId,
        Func<TLeg, decimal> legNetAmount,
        Func<TLeg, decimal> legQuantity,
        StatementMatchingToleranceProfile tolerance,
        out IReadOnlyList<TLeg> selectedLegs,
        out decimal amountVariance,
        out decimal quantityVariance,
        out bool ambiguous,
        Func<IReadOnlyList<TLeg>, bool>? accept = null)
        where TLeg : class
    {
        selectedLegs = [];
        amountVariance = 0m;
        quantityVariance = 0m;
        ambiguous = false;
        if (legs.Count < 2)
        {
            return false;
        }

        var legById = legs.ToDictionary(legId, StringComparer.Ordinal);
        if (!ReconciliationMatchKernel.TryFindUniqueSplit(
            anchorNetAmount,
            legs.Select(leg => new ReconciliationMatchKernel.SplitCandidate(legId(leg), legNetAmount(leg))).ToArray(),
            tolerance.TransactionNetAmount,
            MaxTransactionSplitLegs,
            accept: subset => Abs(anchorQuantity - subset.Sum(leg => legQuantity(legById[leg.Id]))) <= tolerance.TransactionQuantity
                && (accept is null || accept(subset.Select(leg => legById[leg.Id]).ToArray())),
            out var kernelLegs,
            out var residual,
            out ambiguous))
        {
            return false;
        }

        selectedLegs = kernelLegs
            .Select(leg => legById[leg.Id])
            .OrderBy(legId, StringComparer.Ordinal)
            .ToArray();
        amountVariance = residual;
        quantityVariance = anchorQuantity - selectedLegs.Sum(legQuantity);
        return true;
    }

    private static decimal SplitConfidence(
        decimal amountVariance,
        decimal quantityVariance,
        StatementMatchingToleranceProfile tolerance)
        => ConfidenceFromVariance(
            Math.Max(Abs(amountVariance), Abs(quantityVariance)),
            Math.Max(tolerance.TransactionNetAmount, tolerance.TransactionQuantity));

    /// <summary>
    /// Side-qualified, case-normalized member keys for the kernel's ordinal consumed set. The
    /// qualification keeps a raw id that legitimately appears on both sides — a bank reference
    /// propagated into the ledger — from letting one side's consumption block the other side's
    /// match; upper-casing preserves the engine's case-insensitive id semantics.
    /// </summary>
    private static string StatementMemberKey<T>(T item) where T : class, IStatementMatchItem
        => $"statement:{item.MatchId.ToUpperInvariant()}";

    private static string InternalMemberKey<T>(T item) where T : class, IStatementMatchItem
        => $"internal:{item.MatchId.ToUpperInvariant()}";

    private static void AddUnmatchedPositions(
        IReadOnlyList<NormalizedStatementPosition> statements,
        IReadOnlyList<InternalPortfolioPosition> internalItems,
        HashSet<string> matchedStatements,
        HashSet<string> matchedInternal,
        StatementMatchingToleranceProfile tolerance,
        List<StatementMatchResult> results)
    {
        foreach (var statement in statements.Where(statement => !matchedStatements.Contains(((IStatementMatchItem)statement).MatchId)))
        {
            results.Add(new StatementMatchResult(
                StatementMatchKind.Position,
                StatementMatchTier.Unmatched,
                0m,
                [PositionBreakRuleId],
                statement.EvidenceReference,
                null,
                new StatementMatchVariance(Quantity: statement.Quantity, MarketValue: statement.MarketValue),
                new StatementMatchTolerance(tolerance.PositionQuantity, tolerance.PositionMarketValue),
                "Broker statement position did not match any internal portfolio position.")
            { BrokerRecords = [statement] });
        }

        // Statement rows surface in retained-import order; internal records arrive in provider
        // enumeration order, which is not retained anywhere, so sort them for a permutation-stable
        // result sequence (break ids derive from the enumeration ordinal downstream).
        foreach (var internalItem in internalItems
            .Where(internalItem => !matchedInternal.Contains(((IStatementMatchItem)internalItem).MatchId))
            .OrderBy(static internalItem => internalItem.PositionId, StringComparer.Ordinal))
        {
            results.Add(new StatementMatchResult(
                StatementMatchKind.Position,
                StatementMatchTier.Unmatched,
                0m,
                [PositionBreakRuleId],
                null,
                internalItem.EvidenceReference,
                new StatementMatchVariance(Quantity: -internalItem.Quantity, MarketValue: internalItem.MarketValue is null ? null : -internalItem.MarketValue),
                new StatementMatchTolerance(tolerance.PositionQuantity, tolerance.PositionMarketValue),
                "Internal portfolio position did not match any broker statement position.")
            { InternalRecords = [internalItem] });
        }
    }

    private static void AddUnmatchedCash(
        IReadOnlyList<NormalizedStatementCashBalance> statements,
        IReadOnlyList<InternalCashBalance> internalItems,
        HashSet<string> matchedStatements,
        HashSet<string> matchedInternal,
        StatementMatchingToleranceProfile tolerance,
        List<StatementMatchResult> results)
    {
        foreach (var statement in statements.Where(statement => !matchedStatements.Contains(((IStatementMatchItem)statement).MatchId)))
        {
            results.Add(new StatementMatchResult(
                StatementMatchKind.Cash,
                StatementMatchTier.Unmatched,
                0m,
                [CashBreakRuleId],
                statement.EvidenceReference,
                null,
                new StatementMatchVariance(Amount: statement.EndingBalance),
                new StatementMatchTolerance(Amount: tolerance.CashBalance),
                "Broker statement cash balance did not match any internal cash balance.")
            { BrokerRecords = [statement] });
        }

        foreach (var internalItem in internalItems
            .Where(internalItem => !matchedInternal.Contains(((IStatementMatchItem)internalItem).MatchId))
            .OrderBy(static internalItem => internalItem.CashBalanceId, StringComparer.Ordinal))
        {
            results.Add(new StatementMatchResult(
                StatementMatchKind.Cash,
                StatementMatchTier.Unmatched,
                0m,
                [CashBreakRuleId],
                null,
                internalItem.EvidenceReference,
                new StatementMatchVariance(Amount: -internalItem.Balance),
                new StatementMatchTolerance(Amount: tolerance.CashBalance),
                "Internal cash balance did not match any broker statement cash balance.")
            { InternalRecords = [internalItem] });
        }
    }

    private static void AddUnmatchedTransactions(
        IReadOnlyList<NormalizedStatementTransaction> statements,
        IReadOnlyList<InternalLedgerTransaction> internalItems,
        HashSet<string> matchedStatements,
        HashSet<string> matchedInternal,
        StatementMatchingToleranceProfile tolerance,
        List<StatementMatchResult> results)
    {
        foreach (var statement in statements.Where(statement => !matchedStatements.Contains(((IStatementMatchItem)statement).MatchId)))
        {
            results.Add(new StatementMatchResult(
                StatementMatchKind.Transaction,
                StatementMatchTier.Unmatched,
                0m,
                [TransactionBreakRuleId],
                statement.EvidenceReference,
                null,
                new StatementMatchVariance(Quantity: statement.Quantity, Amount: statement.NetAmount),
                TransactionTolerance(tolerance),
                "Broker statement transaction did not match any internal ledger transaction.")
            { BrokerRecords = [statement] });
        }

        foreach (var internalItem in internalItems
            .Where(internalItem => !matchedInternal.Contains(((IStatementMatchItem)internalItem).MatchId))
            .OrderBy(static internalItem => internalItem.TransactionId, StringComparer.Ordinal))
        {
            results.Add(new StatementMatchResult(
                StatementMatchKind.Transaction,
                StatementMatchTier.Unmatched,
                0m,
                [TransactionBreakRuleId],
                null,
                internalItem.EvidenceReference,
                new StatementMatchVariance(Quantity: -internalItem.Quantity, Amount: -internalItem.NetAmount),
                TransactionTolerance(tolerance),
                "Internal ledger transaction did not match any broker statement transaction.")
            { InternalRecords = [internalItem] });
        }
    }

    private static StatementMatchResult CreatePositionResult(
        NormalizedStatementPosition statement,
        InternalPortfolioPosition internalPosition,
        StatementMatchTier tier,
        decimal confidence,
        IReadOnlyList<string> ruleIds,
        StatementMatchVariance variance,
        StatementMatchTolerance tolerance,
        string explanation) => new(
            StatementMatchKind.Position,
            tier,
            confidence,
            ruleIds,
            statement.EvidenceReference,
            internalPosition.EvidenceReference,
            variance,
            tolerance,
            explanation)
        { BrokerRecords = [statement], InternalRecords = [internalPosition] };

    private static StatementMatchResult CreateCashResult(
        NormalizedStatementCashBalance statement,
        InternalCashBalance internalCash,
        StatementMatchTier tier,
        decimal confidence,
        IReadOnlyList<string> ruleIds,
        StatementMatchVariance variance,
        StatementMatchTolerance tolerance,
        string explanation) => new(
            StatementMatchKind.Cash,
            tier,
            confidence,
            ruleIds,
            statement.EvidenceReference,
            internalCash.EvidenceReference,
            variance,
            tolerance,
            explanation)
        { BrokerRecords = [statement], InternalRecords = [internalCash] };

    private static StatementMatchResult CreateTransactionResult(
        NormalizedStatementTransaction statement,
        InternalLedgerTransaction internalTransaction,
        StatementMatchTier tier,
        decimal confidence,
        IReadOnlyList<string> ruleIds,
        StatementMatchVariance variance,
        StatementMatchTolerance tolerance,
        string explanation) => new(
            StatementMatchKind.Transaction,
            tier,
            confidence,
            ruleIds,
            statement.EvidenceReference,
            internalTransaction.EvidenceReference,
            variance,
            tolerance,
            explanation)
        { BrokerRecords = [statement], InternalRecords = [internalTransaction] };

    /// <summary>
    /// The identity parts every position stage requires (account and security) and every cash stage
    /// requires (account and currency), compared as <see cref="SameText"/> compares them: trimmed,
    /// ordinal, case-insensitive. Partitioning is only a pre-filter; each stage's predicate still
    /// decides every pair.
    /// </summary>
    private readonly record struct PairPartition(string Account, string Instrument)
    {
        public static PairPartition Of(string? account, string? instrument)
            => new(account?.Trim() ?? string.Empty, instrument?.Trim() ?? string.Empty);

        public bool Equals(PairPartition other)
            => string.Equals(Account, other.Account, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Instrument, other.Instrument, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Account),
                StringComparer.OrdinalIgnoreCase.GetHashCode(Instrument));
    }

    private static PairPartition PartitionOf(NormalizedStatementPosition position) => PairPartition.Of(position.Account, position.SecurityId);

    private static PairPartition PartitionOf(InternalPortfolioPosition position) => PairPartition.Of(position.Account, position.SecurityId);

    private static PairPartition PartitionOf(NormalizedStatementCashBalance cash) => PairPartition.Of(cash.Account, cash.Currency);

    private static PairPartition PartitionOf(InternalCashBalance cash) => PairPartition.Of(cash.Account, cash.Currency);

    private static bool SamePositionIdentity(NormalizedStatementPosition statement, InternalPortfolioPosition internalPosition) =>
        SameText(statement.Account, internalPosition.Account)
        && SameText(statement.SecurityId, internalPosition.SecurityId)
        && statement.AsOfDate == internalPosition.AsOfDate;

    private static bool SameCashIdentity(NormalizedStatementCashBalance statement, InternalCashBalance internalCash) =>
        statement.IsForStatementPeriodEnd
        && SameText(statement.Account, internalCash.Account)
        && SameText(statement.Currency, internalCash.Currency)
        && statement.AsOfDate == internalCash.AsOfDate;

    private static bool SameTransactionIdentity(NormalizedStatementTransaction statement, InternalLedgerTransaction internalTransaction) =>
        SameText(statement.Account, internalTransaction.Account)
        && SameTransactionInstrumentAndCurrency(statement, internalTransaction)
        && statement.TradeDate == internalTransaction.TradeDate
        && statement.SettlementDate == internalTransaction.SettlementDate
        && SameText(statement.TransactionType, internalTransaction.TransactionType);

    private static bool SameTransactionInstrumentAndCurrency(NormalizedStatementTransaction statement, InternalLedgerTransaction internalTransaction)
    {
        if (!SameNullableText(statement.Currency, internalTransaction.Currency))
            return false;

        if (!string.IsNullOrWhiteSpace(statement.SecurityId) || !string.IsNullOrWhiteSpace(internalTransaction.SecurityId))
            return SameNullableText(statement.SecurityId, internalTransaction.SecurityId);

        return SameNullableText(statement.Currency, internalTransaction.Currency);
    }

    private static bool OptionalMarketValueEquals(decimal? statementMarketValue, decimal? internalMarketValue) =>
        statementMarketValue is null || internalMarketValue is null || statementMarketValue == internalMarketValue;

    private static bool OptionalMarketValueWithinTolerance(decimal? statementMarketValue, decimal? internalMarketValue, decimal tolerance) =>
        statementMarketValue is null || internalMarketValue is null || Abs(statementMarketValue.Value - internalMarketValue.Value) <= tolerance;

    private static StatementMatchVariance PositionVariance(NormalizedStatementPosition statement, InternalPortfolioPosition internalPosition) =>
        new(
            Quantity: statement.Quantity - internalPosition.Quantity,
            MarketValue: statement.MarketValue is null || internalPosition.MarketValue is null ? null : statement.MarketValue - internalPosition.MarketValue);

    private static StatementMatchVariance CashVariance(NormalizedStatementCashBalance statement, InternalCashBalance internalCash) =>
        new(Amount: statement.EndingBalance - internalCash.Balance);

    private static StatementMatchVariance TransactionVariance(NormalizedStatementTransaction statement, InternalLedgerTransaction internalTransaction) =>
        new(
            Quantity: statement.Quantity - internalTransaction.Quantity,
            Amount: statement.NetAmount - internalTransaction.NetAmount);

    private static decimal PositionToleranceAmount(
        NormalizedStatementPosition statement,
        InternalPortfolioPosition internalPosition,
        StatementMatchingToleranceProfile tolerance)
    {
        var quantityTolerance = tolerance.PositionQuantity;
        var marketValueTolerance = StatementMarketValueTolerance(statement, internalPosition, tolerance);
        return Math.Max(quantityTolerance, marketValueTolerance);
    }

    private static decimal StatementMarketValueTolerance(
        NormalizedStatementPosition statement,
        InternalPortfolioPosition internalPosition,
        StatementMatchingToleranceProfile tolerance) =>
        statement.MarketValue is null || internalPosition.MarketValue is null ? 0m : tolerance.PositionMarketValue;

    private static StatementMatchTolerance TransactionTolerance(StatementMatchingToleranceProfile tolerance) =>
        new(tolerance.TransactionQuantity, tolerance.TransactionNetAmount);

    private static decimal ConfidenceFromVariance(decimal variance, decimal tolerance)
    {
        if (tolerance <= 0m)
            return variance == 0m ? 1.00m : 0.75m;

        var normalized = Math.Clamp(1m - (variance / tolerance), 0m, 1m);
        return decimal.Round(0.75m + (normalized * 0.20m), 2);
    }

    private static bool SameText(string left, string right) => string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameNullableText(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right))
            return true;

        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static decimal Abs(decimal value) => Math.Abs(value);
}

public sealed record StatementMatchingRequest(
    IReadOnlyList<NormalizedStatementPosition> StatementPositions,
    IReadOnlyList<NormalizedStatementCashBalance> StatementCashBalances,
    IReadOnlyList<NormalizedStatementTransaction> StatementTransactions,
    IReadOnlyList<InternalPortfolioPosition> InternalPositions,
    IReadOnlyList<InternalCashBalance> InternalCashBalances,
    IReadOnlyList<InternalLedgerTransaction> InternalLedgerTransactions,
    StatementMatchingToleranceProfile ToleranceProfile)
{
    /// <summary>The authorized inclusive trade-date window of the retained statement run.</summary>
    public DateOnly? StatementPeriodStart { get; init; }
    public DateOnly? StatementPeriodEnd { get; init; }
}

public sealed record StatementMatchingToleranceProfile(
    decimal PositionQuantity,
    decimal PositionMarketValue,
    decimal CashBalance,
    decimal TransactionQuantity,
    decimal TransactionNetAmount,
    int CandidateDateWindowDays = 2)
{
    /// <summary>Complete policy, evaluated in declared order after exact matches.</summary>
    public StatementToleranceProfile? Rules { get; init; }

    public static StatementMatchingToleranceProfile FromProfile(StatementToleranceProfile profile) => new(
        profile.PositionRules.Select(static rule => Math.Abs(rule.QuantityTolerance)).DefaultIfEmpty().Max(),
        profile.PositionRules.Select(static rule => Math.Abs(rule.MarketValueTolerance)).DefaultIfEmpty().Max(),
        profile.CashRules.Select(static rule => Math.Abs(rule.AbsoluteCashTolerance)).DefaultIfEmpty().Max(),
        0m,
        profile.TransactionRules.Select(static rule => Math.Abs(rule.AbsoluteCashTolerance)).DefaultIfEmpty().Max())
    {
        Rules = profile
    };
}

public sealed record NormalizedStatementPosition(
    string PositionId,
    string Account,
    string SecurityId,
    DateOnly AsOfDate,
    decimal Quantity,
    decimal? MarketValue,
    string EvidenceReference) : IStatementMatchItem
{
    /// <summary>Unit price in the same currency as the monetary amount, when explicitly available.</summary>
    public decimal? Price { get; init; }

    string IStatementMatchItem.MatchId => PositionId;
}

public sealed record NormalizedStatementCashBalance(
    string CashBalanceId,
    string Account,
    string Currency,
    decimal EndingBalance,
    string EvidenceReference,
    DateOnly AsOfDate,
    bool IsForStatementPeriodEnd = true) : IStatementMatchItem
{
    internal string? ComparisonCurrency { get; init; }

    string IStatementMatchItem.MatchId => CashBalanceId;
}

public sealed record NormalizedStatementTransaction(
    string TransactionId,
    string? ExternalTransactionId,
    string Account,
    string? SecurityId,
    string? Currency,
    DateOnly TradeDate,
    DateOnly SettlementDate,
    string TransactionType,
    decimal Quantity,
    decimal NetAmount,
    string EvidenceReference) : IStatementMatchItem
{
    /// <summary>Unit price in the same currency as the monetary amount, when explicitly available.</summary>
    public decimal? Price { get; init; }

    string IStatementMatchItem.MatchId => TransactionId;
}

public sealed record InternalPortfolioPosition(
    string PositionId,
    string Account,
    string SecurityId,
    DateOnly AsOfDate,
    decimal Quantity,
    decimal? MarketValue,
    string EvidenceReference) : IStatementMatchItem
{
    /// <summary>Unit price in the same currency as the monetary amount, when explicitly available.</summary>
    public decimal? Price { get; init; }

    /// <summary>
    /// Meridian's accrued interest receivable for the holding (absolute, in the run's base currency),
    /// when the internal book carries one. Null means the book states no accrued interest; a
    /// custodian row that states accrued interest against such a holding is a break, not a match.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AccruedInterest { get; init; }

    string IStatementMatchItem.MatchId => PositionId;
}

public sealed record InternalCashBalance(
    string CashBalanceId,
    string Account,
    string Currency,
    decimal Balance,
    string EvidenceReference,
    DateOnly AsOfDate) : IStatementMatchItem
{
    internal string? ComparisonCurrency { get; init; }

    string IStatementMatchItem.MatchId => CashBalanceId;
}

public sealed record InternalLedgerTransaction(
    string TransactionId,
    string? ExternalTransactionId,
    string Account,
    string? SecurityId,
    string? Currency,
    DateOnly TradeDate,
    DateOnly SettlementDate,
    string TransactionType,
    decimal Quantity,
    decimal NetAmount,
    string EvidenceReference) : IStatementMatchItem
{
    /// <summary>Unit price in the same currency as the monetary amount, when explicitly available.</summary>
    public decimal? Price { get; init; }

    string IStatementMatchItem.MatchId => TransactionId;
}

public sealed record StatementMatchingResult(IReadOnlyList<StatementMatchResult> Results);

public sealed record StatementMatchResult(
    StatementMatchKind Kind,
    StatementMatchTier MatchTier,
    decimal Confidence,
    IReadOnlyList<string> RuleIds,
    string? BrokerEvidenceReference,
    string? InternalEvidenceReference,
    StatementMatchVariance Variance,
    StatementMatchTolerance Tolerance,
    string Explanation)
{
    // The evidence reference identifies the underlying statement or journal. A journal can supply
    // several distinct match operands, such as a separate transaction record for each currency leg.
    internal IReadOnlyList<IStatementMatchItem> BrokerRecords { get; init; } = [];
    internal IReadOnlyList<IStatementMatchItem> InternalRecords { get; init; } = [];

    /// <summary>A specific review condition, when the match tier alone cannot describe the break.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BreakCode { get; init; }

    /// <summary>
    /// Every broker-side member of a many-to-one split group. Null for pair and unmatched results,
    /// whose only broker member is <see cref="BrokerEvidenceReference"/>.
    /// </summary>
    public IReadOnlyList<string>? BrokerEvidenceReferences { get; init; }

    /// <summary>
    /// Every internal-side member of a one-to-many split group. Null for pair and unmatched
    /// results, whose only internal member is <see cref="InternalEvidenceReference"/>.
    /// </summary>
    public IReadOnlyList<string>? InternalEvidenceReferences { get; init; }

    /// <summary>All broker-side evidence members, whether the result is a pair or a split group.</summary>
    public IReadOnlyList<string> AllBrokerEvidenceReferences
        => BrokerEvidenceReferences ?? (BrokerEvidenceReference is null ? [] : [BrokerEvidenceReference]);

    /// <summary>All internal-side evidence members, whether the result is a pair or a split group.</summary>
    public IReadOnlyList<string> AllInternalEvidenceReferences
        => InternalEvidenceReferences ?? (InternalEvidenceReference is null ? [] : [InternalEvidenceReference]);
}

public sealed record StatementMatchVariance(
    decimal? Quantity = null,
    decimal? MarketValue = null,
    decimal? Amount = null)
{
    public decimal LargestAbsoluteAmount => new[] { Quantity, MarketValue, Amount }
        .Where(static value => value.HasValue)
        .Select(static value => Math.Abs(value!.Value))
        .DefaultIfEmpty(0m)
        .Max();
}

public sealed record StatementMatchTolerance(
    decimal? Quantity = null,
    decimal? Amount = null);

public enum StatementMatchKind
{
    Position,
    Cash,
    Transaction
}

public enum StatementMatchTier
{
    Exact,
    Tolerance,
    Candidate,
    Unmatched
}

/// <summary>
/// Exposes normalized statement item fields used by matching rules.
/// </summary>
public interface IStatementMatchItem
{
    string MatchId { get; }

    /// <summary>
    /// The durable evidence reference the item contributes to a match or break. Also the final
    /// pair-ordering tie-breaker: match ids are expected to be unique per side, but a population
    /// that repeats one must still order totally, or the assignment would fall back to input
    /// enumeration order.
    /// </summary>
    string EvidenceReference { get; }
}
