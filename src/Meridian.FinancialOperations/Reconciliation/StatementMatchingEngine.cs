using Meridian.FSharp.Ledger;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Matches normalized broker statement positions, cash balances, and transactions against
/// Meridian's internal portfolio, cash, and ledger views using deterministic staged rules.
/// The F# <c>StatementMatching</c> kernel decides every match; this class supplies the rows and
/// turns each decision into a result with its rule ids, evidence, and explanation.
/// Settlement windows of a day or more, and the candidate trade-date window, are measured in
/// business days on the supplied <see cref="IAccountingCalendar"/> (weekends only by default), so a
/// Friday settlement and its Monday booking are one day apart, as in <see cref="ReconciliationMatchingEngine"/>.
/// </summary>
public sealed class StatementMatchingEngine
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
    private const string AmbiguousTransactionBreakCode = "TRANSACTION_AMBIGUOUS";
    private const string OutsideWindowBreakCode = "TRANSACTION_OUTSIDE_STATEMENT_WINDOW";
    private const int MaxTransactionSplitLegs = 4;

    /// <summary>Quantity agrees, but no FX rate allowed the stated market value to be compared.</summary>
    internal const string PositionValueUnavailableBreakCode = "POSITION_MARKET_VALUE_UNAVAILABLE";

    private readonly IAccountingCalendar? _calendar;

    /// <param name="calendar">Business days for settlement and candidate windows; weekends only when omitted.</param>
    /// <param name="calendarDayWindows">Measure every window in calendar days, as matcher revisions before v7 did.</param>
    public StatementMatchingEngine(IAccountingCalendar? calendar = null, bool calendarDayWindows = false) =>
        _calendar = calendarDayWindows ? null : calendar ?? BusinessDayAccountingCalendar.Default;

    public StatementMatchingResult Run(StatementMatchingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ToleranceProfile);

        var results = new List<StatementMatchResult>(
            request.StatementPositions.Count + request.StatementCashBalances.Count + request.StatementTransactions.Count
            + request.InternalPositions.Count + request.InternalCashBalances.Count + request.InternalLedgerTransactions.Count);

        MatchPositions(request, results);
        Func<DateOnly, DateOnly, int>? businessDays = _calendar is null ? null : _calendar.CountBusinessDaysBetween;
        MatchCash(request, businessDays, results);
        MatchTransactions(request, businessDays, results);

        return new StatementMatchingResult(results);
    }

    private static void MatchPositions(StatementMatchingRequest request, List<StatementMatchResult> results)
    {
        var tolerance = request.ToleranceProfile;
        var rules = tolerance.Rules?.PositionRules;
        var outcome = StatementMatching.Positions(
            request.StatementPositions.Select(row => new StatementPositionRow(
                row.PositionId, row.EvidenceReference, row.Account, row.SecurityId, row.AsOfDate,
                row.Quantity, row.MarketValue, row.Price,
                valueNotComparable: request.Revision != StatementMatcherRevision.V4 && row.MarketValueNotCompared is not null)).ToArray(),
            // v5 also reviewed positions the book states no value for.
            request.InternalPositions.Select(row => new StatementPositionRow(
                row.PositionId, row.EvidenceReference, row.Account, row.SecurityId, row.AsOfDate,
                row.Quantity, row.MarketValue, row.Price,
                valueNotComparable: request.Revision == StatementMatcherRevision.V5)).ToArray(),
            tolerance.PositionQuantity,
            tolerance.PositionMarketValue,
            rules?.Select(static rule => rule.Limits).ToArray());

        foreach (var pair in outcome.Pairs)
        {
            var (ruleIds, explanation) = pair.Stage switch
            {
                StatementMatchStage.Exact => (new[] { PositionExactRuleId },
                    "Exact position match on account, security, as-of date, quantity, and market value when provided."),
                StatementMatchStage.Tolerance when pair.Rule >= 0 => ([rules![pair.Rule].RuleId, PositionToleranceRuleId],
                    "Position matched the configured quantity, market-value, and price rule."),
                StatementMatchStage.Tolerance => ([PositionToleranceRuleId],
                    "Position matched inside configured quantity and market-value tolerances."),
                _ when pair.OnlyValueUnavailable => ([PositionCandidateRuleId],
                    "Position candidate agrees on account, security, as-of date, and quantity, but requires operator review because its market value could not be compared."),
                _ => ([PositionCandidateRuleId],
                    "Position candidate shares account and security but requires operator review for date or amount variance.")
            };
            results.Add(Matched(StatementMatchKind.Position, pair.Stage, pair.Confidence, ruleIds,
                request.StatementPositions[pair.Statement], request.InternalPositions[pair.Internal],
                new StatementMatchVariance(Quantity: pair.QuantityVariance, MarketValue: pair.AmountVariance),
                new StatementMatchTolerance(pair.AllowedQuantity, pair.AllowedAmount), explanation) with
            { BreakCode = pair.OnlyValueUnavailable ? PositionValueUnavailableBreakCode : null });
        }

        // Statement rows surface in retained-import order; internal records arrive in provider
        // enumeration order, which is not retained anywhere, so the kernel sorts them for a
        // permutation-stable result sequence (break ids derive from the enumeration ordinal downstream).
        var limits = new StatementMatchTolerance(tolerance.PositionQuantity, tolerance.PositionMarketValue);
        foreach (var statement in outcome.UnmatchedStatements.Select(index => request.StatementPositions[index]))
        {
            results.Add(Unmatched(StatementMatchKind.Position, PositionBreakRuleId, statement, null,
                new StatementMatchVariance(Quantity: statement.Quantity, MarketValue: statement.MarketValue), limits,
                "Broker statement position did not match any internal portfolio position."));
        }

        foreach (var position in outcome.UnmatchedInternals.Select(index => request.InternalPositions[index]))
        {
            results.Add(Unmatched(StatementMatchKind.Position, PositionBreakRuleId, null, position,
                new StatementMatchVariance(Quantity: -position.Quantity, MarketValue: -position.MarketValue), limits,
                "Internal portfolio position did not match any broker statement position."));
        }
    }

    private static void MatchCash(StatementMatchingRequest request, Func<DateOnly, DateOnly, int>? businessDays, List<StatementMatchResult> results)
    {
        var tolerance = request.ToleranceProfile;
        var rules = tolerance.Rules?.CashRules;
        var outcome = StatementMatching.Cash(
            request.StatementCashBalances.Select(static row => new StatementCashRow(
                row.CashBalanceId, row.EvidenceReference, row.Account, row.Currency, row.AsOfDate,
                row.EndingBalance, row.IsForStatementPeriodEnd)).ToArray(),
            request.InternalCashBalances.Select(static row => new StatementCashRow(
                row.CashBalanceId, row.EvidenceReference, row.Account, row.Currency, row.AsOfDate,
                row.Balance, isPeriodEnd: true)).ToArray(),
            tolerance.CashBalance,
            rules?.Select(static rule => rule.Limits).ToArray(),
            businessDays);

        foreach (var pair in outcome.Pairs)
        {
            var (ruleIds, explanation) = pair.Stage switch
            {
                StatementMatchStage.Exact => (new[] { CashExactRuleId },
                    "Exact cash match on account, currency, statement ending balance, and internal cash balance."),
                StatementMatchStage.Tolerance when pair.Rule >= 0 => ([rules![pair.Rule].RuleId, CashToleranceRuleId],
                    "Cash matched the configured absolute/basis-point amount and settlement-window rule."),
                StatementMatchStage.Tolerance => ([CashToleranceRuleId],
                    "Cash balance matched inside configured balance tolerance."),
                _ => ([CashCandidateRuleId],
                    "Cash candidate shares account and currency but exceeds configured balance tolerance.")
            };
            results.Add(Matched(StatementMatchKind.Cash, pair.Stage, pair.Confidence, ruleIds,
                request.StatementCashBalances[pair.Statement], request.InternalCashBalances[pair.Internal],
                new StatementMatchVariance(Amount: pair.AmountVariance),
                new StatementMatchTolerance(Amount: pair.AllowedAmount), explanation));
        }

        var limit = new StatementMatchTolerance(Amount: tolerance.CashBalance);
        foreach (var statement in outcome.UnmatchedStatements.Select(index => request.StatementCashBalances[index]))
        {
            results.Add(Unmatched(StatementMatchKind.Cash, CashBreakRuleId, statement, null,
                new StatementMatchVariance(Amount: statement.EndingBalance), limit,
                "Broker statement cash balance did not match any internal cash balance."));
        }

        foreach (var cash in outcome.UnmatchedInternals.Select(index => request.InternalCashBalances[index]))
        {
            results.Add(Unmatched(StatementMatchKind.Cash, CashBreakRuleId, null, cash,
                new StatementMatchVariance(Amount: -cash.Balance), limit,
                "Internal cash balance did not match any broker statement cash balance."));
        }
    }

    private static void MatchTransactions(StatementMatchingRequest request, Func<DateOnly, DateOnly, int>? businessDays, List<StatementMatchResult> results)
    {
        var tolerance = request.ToleranceProfile;
        var rules = tolerance.Rules?.TransactionRules;
        var outcome = StatementMatching.Transactions(
            request.StatementTransactions.Select(static row => new StatementTransactionRow(
                row.TransactionId, row.ExternalTransactionId, row.EvidenceReference, row.Account, row.SecurityId, row.Currency,
                row.TradeDate, row.SettlementDate, row.TransactionType, row.Quantity, row.NetAmount, row.Price)).ToArray(),
            request.InternalLedgerTransactions.Select(static row => new StatementTransactionRow(
                row.TransactionId, row.ExternalTransactionId, row.EvidenceReference, row.Account, row.SecurityId, row.Currency,
                row.TradeDate, row.SettlementDate, row.TransactionType, row.Quantity, row.NetAmount, row.Price)).ToArray(),
            request.StatementPeriodStart,
            request.StatementPeriodEnd,
            new TransactionLimits(tolerance.TransactionQuantity, tolerance.TransactionNetAmount, tolerance.CandidateDateWindowDays),
            rules?.Select(static rule => rule.Limits).ToArray(),
            MaxTransactionSplitLegs,
            ReconciliationMatchKernel.MaxSplitSearchCandidates,
            businessDays);

        foreach (var decision in outcome.Decisions)
        {
            var statements = Array.ConvertAll(decision.Statements, index => request.StatementTransactions[index]);
            var internals = Array.ConvertAll(decision.Internals, index => request.InternalLedgerTransactions[index]);
            var ruleId = decision.Rule >= 0 ? rules![decision.Rule].RuleId : null;
            results.Add(decision.Outcome switch
            {
                TransactionOutcome.OutsideWindow => Unmatched(StatementMatchKind.Transaction, TransactionBreakRuleId,
                    statements.FirstOrDefault(), internals.FirstOrDefault(), new StatementMatchVariance(), Allowed(decision),
                    "The transaction trade date lies outside the authorized statement window.") with
                { BreakCode = OutsideWindowBreakCode },
                TransactionOutcome.RepeatedExternalId => AmbiguousTransaction(statements, internals, TransactionExternalIdRuleId,
                    "An external transaction ID occurs more than once on one side of this account."),
                TransactionOutcome.AmbiguousPairs => AmbiguousTransaction(statements, internals, TransactionCandidateRuleId,
                    "Several transactions satisfy the same fallback rule. Review the retained candidates."),
                TransactionOutcome.AmbiguousSplits => AmbiguousTransaction(statements, internals, TransactionSplitRuleId,
                    "The bounded split search cannot establish a unique settlement group."),
                TransactionOutcome.Split => SplitTransaction(decision, statements, internals, ruleId),
                _ => PairedTransaction(decision, statements[0], internals[0], ruleId)
            });
        }

        var limits = new StatementMatchTolerance(tolerance.TransactionQuantity, tolerance.TransactionNetAmount);
        foreach (var statement in outcome.UnmatchedStatements.Select(index => request.StatementTransactions[index]))
        {
            results.Add(Unmatched(StatementMatchKind.Transaction, TransactionBreakRuleId, statement, null,
                new StatementMatchVariance(Quantity: statement.Quantity, Amount: statement.NetAmount), limits,
                "Broker statement transaction did not match any internal ledger transaction."));
        }

        foreach (var transaction in outcome.UnmatchedInternals.Select(index => request.InternalLedgerTransactions[index]))
        {
            results.Add(Unmatched(StatementMatchKind.Transaction, TransactionBreakRuleId, null, transaction,
                new StatementMatchVariance(Quantity: -transaction.Quantity, Amount: -transaction.NetAmount), limits,
                "Internal ledger transaction did not match any broker statement transaction."));
        }
    }

    private static StatementMatchResult PairedTransaction(TransactionDecision decision,
        NormalizedStatementTransaction statement, InternalLedgerTransaction transaction, string? ruleId)
    {
        var byExternalId = decision.Outcome == TransactionOutcome.SharedExternalId;
        var (ruleIds, breakCode, explanation) = (decision.Stage, decision.Difference) switch
        {
            (StatementMatchStage.Tolerance, _) when ruleId is not null => (new[] { ruleId, TransactionToleranceRuleId }, (string?)null,
                "Transaction matched the configured amount, settlement-window, and price rule."),
            (StatementMatchStage.Tolerance, _) => ([TransactionToleranceRuleId], null, byExternalId
                ? "Transaction matched by external ID inside configured quantity and net-amount tolerances."
                : "Transaction matched inside configured quantity and net-amount tolerances."),
            (_, TransactionDifference.Identity) => ([TransactionExternalIdRuleId], "TRANSACTION_IDENTITY_CONFLICT",
                "The same external ID names different instruments, currencies, or transaction types."),
            (_, TransactionDifference.AmountAndTiming) => ([TransactionExternalIdRuleId], "TRANSACTION_AMOUNT_AND_TIMING_DIFFERENCE",
                "The same external ID has different economics and trade or settlement dates."),
            (_, TransactionDifference.Timing) => ([TransactionExternalIdRuleId], "TRANSACTION_TIMING_DIFFERENCE",
                "The same external ID has different trade or settlement dates."),
            (_, TransactionDifference.Amount) => ([TransactionExternalIdRuleId], "TRANSACTION_AMOUNT_DIFFERENCE",
                "The same external ID has different quantity, amount, or execution price."),
            (StatementMatchStage.Exact, _) => byExternalId
                ? ([TransactionExternalIdRuleId], null, "Exact transaction match on external transaction ID and transaction details.")
                : ([TransactionExactRuleId], null, "Exact transaction match on account, instrument and currency, dates, type, quantity, and net amount."),
            _ => ([TransactionCandidateRuleId], null,
                "Transaction candidate shares account, instrument and currency, type, and nearby dates but requires operator review.")
        };
        return Matched(StatementMatchKind.Transaction, decision.Stage, decision.Confidence, ruleIds, statement, transaction,
            new StatementMatchVariance(Quantity: decision.QuantityVariance, Amount: decision.AmountVariance), Allowed(decision),
            explanation) with
        { BreakCode = breakCode };
    }

    private static StatementMatchResult SplitTransaction(TransactionDecision decision,
        NormalizedStatementTransaction[] statements, InternalLedgerTransaction[] internals, string? ruleId)
    {
        // The side with one row names its evidence directly; the other lists every leg.
        var statementSettledInLegs = statements.Length == 1;
        return new StatementMatchResult(
            StatementMatchKind.Transaction,
            Tier(decision.Stage),
            decision.Confidence,
            ruleId is null ? [TransactionSplitRuleId] : [ruleId, TransactionSplitRuleId],
            statementSettledInLegs ? statements[0].EvidenceReference : null,
            statementSettledInLegs ? null : internals[0].EvidenceReference,
            new StatementMatchVariance(Quantity: decision.QuantityVariance, Amount: decision.AmountVariance),
            Allowed(decision),
            statementSettledInLegs
                ? $"Statement transaction settled as {internals.Length} internal ledger legs sharing account, instrument and currency, dates, and type within configured tolerances."
                : $"Internal ledger transaction reported by the custodian as {statements.Length} statement rows sharing account, instrument and currency, dates, and type within configured tolerances.")
        {
            BrokerEvidenceReferences = statementSettledInLegs ? null : Array.ConvertAll(statements, static leg => leg.EvidenceReference),
            InternalEvidenceReferences = statementSettledInLegs ? Array.ConvertAll(internals, static leg => leg.EvidenceReference) : null,
            BrokerRecords = statements,
            InternalRecords = internals
        };
    }

    private static StatementMatchResult AmbiguousTransaction(
        NormalizedStatementTransaction[] statements,
        InternalLedgerTransaction[] internals,
        string ruleId,
        string explanation)
    {
        var brokerEvidence = statements.Select(static trade => trade.EvidenceReference)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var internalEvidence = internals.Select(static trade => trade.EvidenceReference)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new StatementMatchResult(StatementMatchKind.Transaction, StatementMatchTier.Candidate,
            0m, [ruleId], brokerEvidence.FirstOrDefault(), internalEvidence.FirstOrDefault(),
            new StatementMatchVariance(), new StatementMatchTolerance(), explanation)
        {
            BreakCode = AmbiguousTransactionBreakCode,
            BrokerEvidenceReferences = brokerEvidence,
            InternalEvidenceReferences = internalEvidence,
            BrokerRecords = statements,
            InternalRecords = internals
        };
    }

    private static StatementMatchResult Matched(StatementMatchKind kind, StatementMatchStage stage, decimal confidence,
        IReadOnlyList<string> ruleIds, IStatementMatchItem statement, IStatementMatchItem internalItem,
        StatementMatchVariance variance, StatementMatchTolerance tolerance, string explanation) =>
        new(kind, Tier(stage), confidence, ruleIds, statement.EvidenceReference, internalItem.EvidenceReference,
            variance, tolerance, explanation)
        { BrokerRecords = [statement], InternalRecords = [internalItem] };

    private static StatementMatchResult Unmatched(StatementMatchKind kind, string ruleId,
        IStatementMatchItem? statement, IStatementMatchItem? internalItem,
        StatementMatchVariance variance, StatementMatchTolerance tolerance, string explanation) =>
        new(kind, StatementMatchTier.Unmatched, 0m, [ruleId], statement?.EvidenceReference, internalItem?.EvidenceReference,
            variance, tolerance, explanation)
        {
            BrokerRecords = statement is null ? [] : [statement],
            InternalRecords = internalItem is null ? [] : [internalItem]
        };

    private static StatementMatchTolerance Allowed(TransactionDecision decision) =>
        new(decision.AllowedQuantity, decision.AllowedAmount);

    private static StatementMatchTier Tier(StatementMatchStage stage) => stage switch
    {
        StatementMatchStage.Exact => StatementMatchTier.Exact,
        StatementMatchStage.Tolerance => StatementMatchTier.Tolerance,
        _ => StatementMatchTier.Candidate
    };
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

    /// <summary>Rules to apply. Only replay of evidence retained by an earlier revision sets it.</summary>
    internal StatementMatcherRevision Revision { get; init; } = StatementMatcherRevision.Current;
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
        profile.TransactionRules.Select(static rule => Math.Abs(rule.AbsoluteCashTolerance)).DefaultIfEmpty().Max(),
        profile.CandidateDateWindowDays)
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

    /// <summary>
    /// Why a stated market value could not be normalized for comparison. Such a position can only be a
    /// candidate: agreement on quantity alone is not enough to accept it.
    /// </summary>
    internal string? MarketValueNotCompared { get; init; }
    internal Meridian.Contracts.Reconciliation.StatementFxConversion? FxConversion { get; init; }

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

    internal Meridian.Contracts.Reconciliation.StatementFxConversion? FxConversion { get; init; }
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

    internal Meridian.Contracts.Reconciliation.StatementFxConversion? FxConversion { get; init; }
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

    internal Meridian.Contracts.Reconciliation.StatementFxConversion? FxConversion { get; init; }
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

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Guid> LedgerEntryIds { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public Meridian.Contracts.Reconciliation.StatementLedgerOperand? LedgerOperand { get; init; }
    internal Meridian.Contracts.Reconciliation.StatementFxConversion? FxConversion { get; init; }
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
    internal Meridian.Contracts.Reconciliation.BankActivityMatchEvidence? BankActivity { get; init; }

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
