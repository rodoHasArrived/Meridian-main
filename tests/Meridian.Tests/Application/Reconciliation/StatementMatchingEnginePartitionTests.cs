using System.Text.Json;
using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Application.Reconciliation;

/// <summary>
/// The matching stages bucket each side by the identity parts every rule requires (account and
/// security or currency for positions and cash; account, trade date and type for transaction
/// splits) instead of comparing every row with every other row. Identity comparison stays
/// trimmed, ordinal and case-insensitive, so the buckets must not separate rows that differ only
/// in case or surrounding whitespace, and they must not change which pairs or splits are chosen.
/// </summary>
public sealed class StatementMatchingEnginePartitionTests
{
    private static readonly DateOnly TradeDate = new(2026, 11, 2);
    private static readonly DateOnly AsOf = new(2026, 11, 30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_SplitLegsDifferingOnlyInCaseAndWhitespace_StillFormOneSplit(bool configuredRules)
    {
        var request = new StatementMatchingRequest(
            [], [],
            [new NormalizedStatementTransaction("s-1", null, " acc-1 ", "SPY", "USD", TradeDate, TradeDate.AddDays(1), "buy", 10m, -5_000m, "broker:s-1")],
            [], [],
            [
                new InternalLedgerTransaction("i-a", null, "ACC-1", "spy", "usd", TradeDate, TradeDate.AddDays(1), " BUY", 6m, -3_000m, "journal:i-a"),
                new InternalLedgerTransaction("i-b", null, "Acc-1 ", "SPY", "USD", TradeDate, TradeDate.AddDays(1), "Buy", 4m, -2_000m, "journal:i-b")
            ],
            Profile(configuredRules));

        var match = new StatementMatchingEngine().Run(request).Results.Should().ContainSingle().Subject;

        match.MatchTier.Should().Be(StatementMatchTier.Exact);
        match.RuleIds.Should().Contain("statement-transaction-split-v1");
        match.InternalEvidenceReferences.Should().Equal("journal:i-a", "journal:i-b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_StatementRowsDifferingOnlyInCaseAndWhitespace_StillFormOneManyToOneSplit(bool configuredRules)
    {
        var request = new StatementMatchingRequest(
            [], [],
            [
                new NormalizedStatementTransaction("s-a", null, "acc-1", "SPY", "USD", TradeDate, TradeDate.AddDays(1), " SELL ", 6m, 3_000m, "broker:s-a"),
                new NormalizedStatementTransaction("s-b", null, " ACC-1", "SPY", "USD", TradeDate, TradeDate.AddDays(1), "sell", 4m, 2_000m, "broker:s-b")
            ],
            [], [],
            [new InternalLedgerTransaction("i-1", null, "Acc-1", "SPY", "USD", TradeDate, TradeDate.AddDays(1), "Sell", 10m, 5_000m, "journal:i-1")],
            Profile(configuredRules));

        var match = new StatementMatchingEngine().Run(request).Results.Should().ContainSingle().Subject;

        match.RuleIds.Should().Contain("statement-transaction-split-v1");
        match.BrokerEvidenceReferences.Should().Equal("broker:s-a", "broker:s-b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_PositionsAndCashDifferingOnlyInCaseAndWhitespace_StillPair(bool configuredRules)
    {
        var request = new StatementMatchingRequest(
            [new NormalizedStatementPosition("sp-1", " acc-1", "aapl ", AsOf, 100m, 19_000m, "broker:sp-1")],
            [new NormalizedStatementCashBalance("sc-1", "ACC-1 ", " usd", 1_250.50m, "broker:sc-1", AsOf)],
            [],
            [new InternalPortfolioPosition("ip-1", "ACC-1", "AAPL", AsOf, 100m, 19_000m, "journal:ip-1")],
            [new InternalCashBalance("ic-1", "acc-1", "USD", 1_250.50m, "journal:ic-1", AsOf)],
            [],
            Profile(configuredRules));

        var results = new StatementMatchingEngine().Run(request).Results;

        results.Should().HaveCount(2);
        results.Should().OnlyContain(result => result.MatchTier == StatementMatchTier.Exact);
        results.Select(result => (result.BrokerEvidenceReference, result.InternalEvidenceReference)).Should().Equal(
            ("broker:sp-1", "journal:ip-1"),
            ("broker:sc-1", "journal:ic-1"));
    }

    /// <summary>
    /// Randomized populations with exact pairs, tolerance pairs, both split directions, ambiguous
    /// ties, candidates and one-sided breaks across several accounts. Adding case and whitespace
    /// noise to every identity field and shuffling the internal side must leave the serialized results
    /// identical to the canonical population's, so no bucket boundary changes a decision.
    /// </summary>
    [Theory]
    [InlineData(11, false)]
    [InlineData(12, true)]
    [InlineData(13, false)]
    [InlineData(14, true)]
    public void Run_IdentityNoiseAndPermutation_DoNotChangeTheResult(int seed, bool configuredRules)
    {
        var canonical = Population(seed, noisy: false, shuffleSeed: null, configuredRules);
        var noisy = Population(seed, noisy: true, shuffleSeed: seed * 31, configuredRules);

        var expected = new StatementMatchingEngine().Run(canonical);
        var actual = new StatementMatchingEngine().Run(noisy);

        expected.Results.Should().Contain(result => result.RuleIds.Contains("statement-transaction-split-v1"));
        expected.Results.Should().Contain(result => result.MatchTier == StatementMatchTier.Unmatched);
        JsonSerializer.Serialize(actual.Results).Should().Be(JsonSerializer.Serialize(expected.Results));
    }

    private static StatementMatchingRequest Population(int seed, bool noisy, int? shuffleSeed, bool configuredRules)
    {
        var rng = new Random(seed);
        var noise = new Random(seed + 1_000);
        string Noisy(string value)
        {
            if (!noisy)
                return value;

            var cased = noise.Next(3) switch
            {
                0 => value.ToLowerInvariant(),
                1 => value.ToUpperInvariant(),
                _ => value
            };
            return noise.Next(2) == 0 ? $" {cased} " : cased;
        }

        var statements = new List<NormalizedStatementTransaction>();
        var internals = new List<InternalLedgerTransaction>();
        var statementPositions = new List<NormalizedStatementPosition>();
        var internalPositions = new List<InternalPortfolioPosition>();
        var statementCash = new List<NormalizedStatementCashBalance>();
        var internalCash = new List<InternalCashBalance>();
        var s = 0;
        var i = 0;
        for (var k = 0; k < 400; k++)
        {
            var account = $"ACC-{rng.Next(3)}";
            var security = $"SEC{rng.Next(25):D2}";
            var trade = TradeDate.AddDays(rng.Next(5));
            var type = rng.Next(2) == 0 ? "BUY" : "SELL";
            var quantity = (decimal)rng.Next(2, 50);
            var net = quantity * rng.Next(10, 60) * (type == "BUY" ? -1 : 1);

            NormalizedStatementTransaction Statement(decimal q, decimal amount) => new(
                $"S-{s:D4}", null, Noisy(account), Noisy(security), Noisy("USD"), trade, trade.AddDays(1), Noisy(type), q, amount, $"broker:S-{s++:D4}");
            InternalLedgerTransaction Internal(decimal q, decimal amount) => new(
                $"I-{i:D4}", null, Noisy(account), Noisy(security), Noisy("USD"), trade, trade.AddDays(1), Noisy(type), q, amount, $"journal:I-{i++:D4}");

            switch (rng.Next(8))
            {
                case 0 or 1:
                    statements.Add(Statement(quantity, net));
                    internals.Add(Internal(quantity, net));
                    break;
                case 2:
                    statements.Add(Statement(quantity, net));
                    internals.Add(Internal(quantity, net + 0.25m));
                    break;
                case 3:
                    statements.Add(Statement(quantity, net));
                    internals.Add(Internal(1m, net / quantity));
                    internals.Add(Internal(quantity - 1m, net - (net / quantity)));
                    break;
                case 4:
                    statements.Add(Statement(1m, net / quantity));
                    statements.Add(Statement(quantity - 1m, net - (net / quantity)));
                    internals.Add(Internal(quantity, net));
                    break;
                case 5:
                    statements.Add(Statement(quantity, net));
                    internals.Add(Internal(quantity + 5m, net * 2));
                    break;
                case 6:
                    statements.Add(Statement(quantity, net));
                    break;
                default:
                    internals.Add(Internal(quantity, net));
                    break;
            }

            if (k % 4 == 0)
            {
                var marketValue = quantity * 100m;
                var drift = rng.Next(4) switch { 0 => 0m, 1 => 0.5m, 2 => 50m, _ => 0m };
                statementPositions.Add(new($"SP-{k:D4}", Noisy(account), Noisy(security), AsOf, quantity, marketValue, $"broker:SP-{k:D4}"));
                if (rng.Next(6) != 0)
                    internalPositions.Add(new($"IP-{k:D4}", Noisy(account), Noisy(security), AsOf, quantity, marketValue + drift, $"journal:IP-{k:D4}"));
            }

            if (k % 40 == 0)
            {
                var currency = rng.Next(2) == 0 ? "USD" : "EUR";
                var balance = rng.Next(1_000, 9_000);
                statementCash.Add(new($"SC-{k:D4}", Noisy(account), Noisy(currency), balance, $"broker:SC-{k:D4}", AsOf));
                internalCash.Add(new($"IC-{k:D4}", Noisy(account), Noisy(currency), balance + rng.Next(2) * 0.05m, $"journal:IC-{k:D4}", AsOf));
            }
        }

        return new StatementMatchingRequest(
            // Statement rows keep retained-import order (unmatched statement rows surface in that
            // order); internal rows arrive in provider order, which is not retained, so shuffle them.
            [.. statementPositions],
            [.. statementCash],
            [.. statements],
            Shuffle(internalPositions, shuffleSeed),
            Shuffle(internalCash, shuffleSeed),
            Shuffle(internals, shuffleSeed),
            Profile(configuredRules))
        {
            StatementPeriodStart = TradeDate,
            StatementPeriodEnd = TradeDate.AddDays(30)
        };
    }

    private static T[] Shuffle<T>(List<T> items, int? seed)
    {
        if (seed is null)
            return [.. items];

        var rng = new Random(seed.Value);
        return items.OrderBy(_ => rng.Next()).ToArray();
    }

    private static StatementMatchingToleranceProfile Profile(bool configuredRules) => configuredRules
        ? StatementMatchingToleranceProfile.FromProfile(StatementToleranceProfile.Default)
        : new StatementMatchingToleranceProfile(
            PositionQuantity: 0.05m,
            PositionMarketValue: 1.00m,
            CashBalance: 0.10m,
            TransactionQuantity: 0.05m,
            TransactionNetAmount: 1.00m,
            CandidateDateWindowDays: 2);
}
