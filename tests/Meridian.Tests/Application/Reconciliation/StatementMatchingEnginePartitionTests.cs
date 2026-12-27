using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Application.Reconciliation;

/// <summary>
/// Boundary evidence for the engine's identity partitions. Each stage tests a statement row only
/// against internal rows that share its partition, so these cases pin the identity variations
/// the stage predicates accept (case, surrounding whitespace, blank versus missing text, and the
/// date differences a stage or rule tolerates). A partition stricter than its predicate would
/// turn each of these matches into a pair of breaks.
/// </summary>
public sealed class StatementMatchingEnginePartitionTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 31);
    private static readonly DateOnly TradeDate = new(2026, 10, 14);
    private static readonly DateOnly SettlementDate = new(2026, 10, 16);

    [Fact]
    public void Run_WhenPositionIdentityDiffersOnlyByCaseAndWhitespace_MatchesExactly()
    {
        var result = Run(
            statementPositions: [new NormalizedStatementPosition("sp-1", "ACCT-1", "AAPL", AsOf, 100m, 19_000m, "stmt:p1")],
            internalPositions: [new InternalPortfolioPosition("ip-1", " acct-1 ", "aapl ", AsOf, 100m, 19_000m, "ledger:p1")]);

        result.Results.Should().ContainSingle()
            .Which.MatchTier.Should().Be(StatementMatchTier.Exact);
    }

    [Fact]
    public void Run_WhenPositionAsOfDatesDiffer_StillOffersCandidate()
    {
        var result = Run(
            statementPositions: [new NormalizedStatementPosition("sp-1", "ACCT-1", "AAPL", AsOf, 100m, 19_000m, "stmt:p1")],
            internalPositions: [new InternalPortfolioPosition("ip-1", "Acct-1", " AAPL", AsOf.AddDays(-1), 100m, 19_000m, "ledger:p1")]);

        var match = result.Results.Should().ContainSingle().Subject;
        match.MatchTier.Should().Be(StatementMatchTier.Candidate);
        match.RuleIds.Should().Equal("statement-position-candidate-v1");
    }

    [Fact]
    public void Run_WhenCashIdentityDiffersOnlyByCaseAndWhitespace_MatchesExactly()
    {
        var result = Run(
            statementCash: [new NormalizedStatementCashBalance("sc-1", "ACCT-1", "USD", 1_250.00m, "stmt:c1", AsOf)],
            internalCash: [new InternalCashBalance("ic-1", "acct-1", " usd ", 1_250.00m, "ledger:c1", AsOf)]);

        result.Results.Should().ContainSingle()
            .Which.MatchTier.Should().Be(StatementMatchTier.Exact);
    }

    [Fact]
    public void Run_WhenConfiguredCashRuleToleratesAsOfDifference_MatchesAcrossDates()
    {
        var profile = new StatementToleranceProfile(
            "partition-test",
            1,
            [new CashToleranceRule("cash-next-day", 1m, null, TimeSpan.FromDays(1))],
            [],
            []);

        var result = Run(
            statementCash: [new NormalizedStatementCashBalance("sc-1", "ACCT-1", "USD", 1_250.50m, "stmt:c1", AsOf)],
            internalCash: [new InternalCashBalance("ic-1", "Acct-1", "usd", 1_250.00m, "ledger:c1", AsOf.AddDays(-1))],
            tolerance: StatementMatchingToleranceProfile.FromProfile(profile));

        var match = result.Results.Should().ContainSingle().Subject;
        match.MatchTier.Should().Be(StatementMatchTier.Tolerance);
        match.RuleIds.Should().Equal("cash-next-day", "statement-cash-tolerance-v1");
    }

    [Fact]
    public void Run_WhenSplitLegsHaveBlankOrMissingSecurityAndCurrency_MatchesSplitGroup()
    {
        // A cash movement: null, empty and whitespace security and currency are all "blank", and
        // blank equals only blank. Case and whitespace vary on account and transaction type too.
        var result = Run(
            statementTransactions: [StatementTransaction("st-1", "ACCT-1", security: null, currency: null, "INTEREST", 0m, 500m)],
            internalTransactions:
            [
                InternalTransaction("lt-1", " acct-1", security: " ", currency: "", "interest ", 0m, 200m),
                InternalTransaction("lt-2", "ACCT-1 ", security: "", currency: " ", " Interest", 0m, 300m)
            ]);

        var match = result.Results.Should().ContainSingle().Subject;
        match.MatchTier.Should().Be(StatementMatchTier.Exact);
        match.RuleIds.Should().Equal("statement-transaction-split-v1");
        match.InternalEvidenceReferences.Should().Equal("ledger:lt-1", "ledger:lt-2");
    }

    [Fact]
    public void Run_WhenBlankSecurityMeetsNamedSecurity_KeepsThemApart()
    {
        var result = Run(
            statementTransactions: [StatementTransaction("st-1", "ACCT-1", security: null, currency: "USD", "BUY", 10m, -5_000m)],
            internalTransactions:
            [
                InternalTransaction("lt-1", "ACCT-1", security: "SPY", currency: "USD", "BUY", 6m, -3_000m),
                InternalTransaction("lt-2", "ACCT-1", security: "SPY", currency: "USD", "BUY", 4m, -2_000m)
            ]);

        result.Results.Should().HaveCount(3)
            .And.OnlyContain(item => item.MatchTier == StatementMatchTier.Unmatched);
    }

    [Fact]
    public void Run_WhenConfiguredRuleToleratesSettlementDifference_MatchesSplitAcrossSettlementDates()
    {
        var profile = new StatementToleranceProfile(
            "partition-test",
            1,
            [],
            [],
            [new TransactionToleranceRule("txn-settle-window", 0.05m, TimeSpan.FromDays(2), 0.01m)]);

        var result = Run(
            statementTransactions: [StatementTransaction("st-1", "ACCT-1", "SPY", "USD", "BUY", 10m, -5_000m)],
            internalTransactions:
            [
                InternalTransaction("lt-1", "acct-1", "spy", "usd", "buy", 6m, -3_000m, settlementDate: SettlementDate.AddDays(1)),
                InternalTransaction("lt-2", "ACCT-1", "SPY", "USD", "BUY", 4m, -2_000m, settlementDate: SettlementDate.AddDays(1))
            ],
            tolerance: StatementMatchingToleranceProfile.FromProfile(profile));

        var match = result.Results.Should().ContainSingle().Subject;
        match.MatchTier.Should().Be(StatementMatchTier.Tolerance);
        match.RuleIds.Should().Equal("txn-settle-window", "statement-transaction-split-v1");
    }

    [Fact]
    public void Run_WithManyAccountsAndSecurities_MatchesEachRowOnlyWithinItsOwnIdentity()
    {
        // Every account holds the same securities with the same quantities and values, so only
        // the account separates candidates. The result order must not depend on input order.
        const int accounts = 40;
        const int securities = 25;
        var statementPositions = new List<NormalizedStatementPosition>();
        var internalPositions = new List<InternalPortfolioPosition>();
        for (var account = 0; account < accounts; account++)
        {
            for (var security = 0; security < securities; security++)
            {
                var id = $"{account:D2}-{security:D2}";
                statementPositions.Add(new NormalizedStatementPosition(
                    $"sp-{id}", $"ACCT-{account:D2}", $"SEC-{security:D2}", AsOf, 100m, 1_000m, $"stmt:{id}"));
                internalPositions.Add(new InternalPortfolioPosition(
                    $"ip-{id}", $"acct-{account:D2} ", $"sec-{security:D2}", AsOf, account % 7 == 0 ? 100.5m : 100m, 1_000m, $"ledger:{id}"));
            }
        }

        var forward = Run(statementPositions: statementPositions, internalPositions: internalPositions);
        var reversed = Run(statementPositions: statementPositions, internalPositions: internalPositions.AsEnumerable().Reverse().ToArray());

        forward.Results.Should().HaveCount(accounts * securities);
        forward.Results.Should().OnlyContain(item =>
            item.BrokerEvidenceReference!.Substring("stmt:".Length) == item.InternalEvidenceReference!.Substring("ledger:".Length));
        forward.Results.Count(item => item.MatchTier == StatementMatchTier.Tolerance).Should().Be(6 * securities);
        reversed.Results.Select(Describe).Should().Equal(forward.Results.Select(Describe));
    }

    private static string Describe(StatementMatchResult result) =>
        $"{result.Kind}|{result.MatchTier}|{result.Confidence}|{string.Join(',', result.RuleIds)}|{result.BrokerEvidenceReference}|{result.InternalEvidenceReference}";

    private static StatementMatchingResult Run(
        IReadOnlyList<NormalizedStatementPosition>? statementPositions = null,
        IReadOnlyList<NormalizedStatementCashBalance>? statementCash = null,
        IReadOnlyList<NormalizedStatementTransaction>? statementTransactions = null,
        IReadOnlyList<InternalPortfolioPosition>? internalPositions = null,
        IReadOnlyList<InternalCashBalance>? internalCash = null,
        IReadOnlyList<InternalLedgerTransaction>? internalTransactions = null,
        StatementMatchingToleranceProfile? tolerance = null) =>
        new StatementMatchingEngine().Run(new StatementMatchingRequest(
            statementPositions ?? [],
            statementCash ?? [],
            statementTransactions ?? [],
            internalPositions ?? [],
            internalCash ?? [],
            internalTransactions ?? [],
            tolerance ?? new StatementMatchingToleranceProfile(
                PositionQuantity: 1m,
                PositionMarketValue: 100m,
                CashBalance: 0.10m,
                TransactionQuantity: 0.05m,
                TransactionNetAmount: 1.00m)));

    private static NormalizedStatementTransaction StatementTransaction(
        string id, string account, string? security, string? currency, string type, decimal quantity, decimal netAmount) =>
        new(id, null, account, security, currency, TradeDate, SettlementDate, type, quantity, netAmount, $"stmt:{id}")
        {
            Price = quantity == 0m ? null : Math.Abs(netAmount / quantity)
        };

    private static InternalLedgerTransaction InternalTransaction(
        string id, string account, string? security, string? currency, string type, decimal quantity, decimal netAmount,
        DateOnly? settlementDate = null) =>
        new(id, null, account, security, currency, TradeDate, settlementDate ?? SettlementDate, type, quantity, netAmount, $"ledger:{id}")
        {
            Price = quantity == 0m ? null : Math.Abs(netAmount / quantity)
        };
}
