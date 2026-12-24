using System.Globalization;
using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Reconciliation;

/// <summary>
/// reconciliation-008: each within-tolerance difference is small enough to match, but a run must show
/// their total, and a profile's limit on that total turns cumulative leakage into one review break.
/// </summary>
public sealed class StatementToleranceAbsorptionTests
{
    private static readonly DateOnly TradeDate = new(2026, 5, 27);
    private static readonly DateTimeOffset CreatedAt = new(2026, 5, 31, 12, 0, 0, TimeSpan.Zero);

    private static CanonicalStatementImport Import() => new(
        "IMP-ABS", "custodian", TradeDate, CreatedAt, "statements/absorbed.csv", "checksum", 50, 50)
    {
        FundAccountId = "FUND-1",
        ExternalAccountId = "EXT-1",
        StatementPeriodStart = new DateOnly(2026, 5, 1),
        StatementPeriodEnd = new DateOnly(2026, 5, 31)
    };

    /// <summary>50 trades, each 0.04 USD away from its booking, inside a 0.05 USD rule.</summary>
    private static (IReadOnlyList<CanonicalStatementRow> Rows, InternalReconciliationPopulations Book) FiftySmallDifferences()
    {
        var rows = new List<CanonicalStatementRow>();
        var ledger = new List<InternalLedgerTransaction>();
        for (var index = 1; index <= 50; index++)
        {
            var symbol = "SEC" + index.ToString("00", CultureInfo.InvariantCulture);
            rows.Add(new("IMP-ABS", index, "EXT-1", symbol, 1m, 0m, -100.04m, "trade", TradeDate, $"raw-{index}"));
            ledger.Add(new InternalLedgerTransaction($"internal-txn:{symbol}", null, "EXT-1", symbol, "USD",
                TradeDate, TradeDate, "trade", 1m, -100m, $"internal:journal:{symbol}"));
        }

        return (rows, new InternalReconciliationPopulations([], [], ledger));
    }

    private static StatementToleranceProfile Profile(decimal? cap) => new(
        "absorbed-test",
        1,
        [new CashToleranceRule("cash", 0.05m, null, TimeSpan.Zero)],
        [new PositionToleranceRule("position", 0.0001m, 0m, 0m)],
        [new TransactionToleranceRule("transaction-5c", 0.05m, TimeSpan.Zero, 0m)])
    {
        AbsorbedVarianceCap = cap
    };

    private static StatementRunMatchResult Match(decimal? cap, StatementMatcherRevision revision = StatementMatcherRevision.Current)
    {
        var (rows, book) = FiftySmallDifferences();
        return StatementRunMatcher.Match(Import(), rows, book, Profile(cap), IdentityReconciliationFxRateProvider.Instance,
            "USD", CreatedAt, revision);
    }

    [Fact]
    public void Summary_ReportsCountTotalAndLargestOfAbsorbedDifferences()
    {
        var result = Match(cap: null);

        result.MatchCount.Should().Be(50);
        result.Breaks.Should().BeEmpty("without a limit every difference stays matched");
        var summary = StatementToleranceAbsorption.Summarize(result.MatchGroups);
        summary.Should().Be(new StatementToleranceAbsorptionSummary(50, 2.00m, 0.04m));
    }

    [Fact]
    public void TotalAboveTheLimit_RaisesOneReviewBreakCitingEveryAbsorbedMatch()
    {
        var result = Match(cap: 1.00m);

        result.MatchCount.Should().Be(50, "the matches themselves are unchanged");
        var aggregate = result.Breaks.Should().ContainSingle().Subject;
        aggregate.Record.BreakCode.Should().Be(StatementToleranceAbsorption.AggregateExceededBreakCode);
        aggregate.Record.Category.Should().Be(StatementToleranceAbsorption.AggregateCategory);
        aggregate.Record.Delta.Should().Be(2.00m);
        aggregate.Record.Tolerance.Should().Be(1.00m);
        aggregate.Record.ToleranceBreached.Should().BeTrue();
        aggregate.EngineResult.AllBrokerEvidenceReferences.Should().HaveCount(50);
        aggregate.EngineResult.AllInternalEvidenceReferences.Should().HaveCount(50);
        aggregate.EngineResult.Explanation.Should().Contain("50 matches").And.Contain("2 USD").And.Contain("limit of 1 USD");
    }

    [Fact]
    public void TotalWithinTheLimit_RaisesNothing()
    {
        Match(cap: 5.00m).Breaks.Should().BeEmpty();
    }

    [Fact]
    public void EarlierMatcherRevision_IgnoresTheLimitSoRetainedRunsReplayUnchanged()
    {
        Match(cap: 1.00m, StatementMatcherRevision.V6).Breaks.Should().BeEmpty();
    }

    [Fact]
    public void Summary_AddsPositionValueButNotQuantity()
    {
        StatementRunMatchGroupRecord Group(string kind, string tier, decimal? quantity, decimal? value, decimal? amount) =>
            new("g", kind, tier, [], [], [], 0.9m) { QuantityVariance = quantity, MarketValueVariance = value, AmountVariance = amount };

        var summary = StatementToleranceAbsorption.Summarize(
        [
            Group("Position", "Tolerance", 0.0001m, -3m, null),
            Group("Cash", "Tolerance", null, null, 0.02m),
            Group("Transaction", "Exact", 0m, null, 0m),
            Group("Position", "Tolerance", 0.0001m, null, null)
        ]);

        summary.Should().Be(new StatementToleranceAbsorptionSummary(2, 3.02m, 3m));
    }
}
