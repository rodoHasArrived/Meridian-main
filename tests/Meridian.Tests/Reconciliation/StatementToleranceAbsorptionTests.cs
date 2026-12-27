using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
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

    [Theory]
    [InlineData("1.99", StatementVarianceOutcome.RequiresReview)]
    [InlineData("2.00", StatementVarianceOutcome.WithinLimit)]
    [InlineData("2.01", StatementVarianceOutcome.WithinLimit)]
    [InlineData(null, StatementVarianceOutcome.NoLimit)]
    public void ReviewLimitRecordsExactFacts_AndReplaysWithoutConsultingCurrentConfiguration(
        string? cap, StatementVarianceOutcome outcome)
    {
        var limit = cap is null ? (decimal?)null : decimal.Parse(cap, System.Globalization.CultureInfo.InvariantCulture);
        var result = Match(limit);
        var decision = result.Aggregate!;
        decision.Outcome.Should().Be(outcome);
        decision.PolicyId.Should().Be(StatementToleranceAbsorption.AggregateRuleId);
        decision.Version.Should().Be(1);
        decision.Inputs!.Count.Should().Be(50);
        decision.Inputs.ComparableAmount.Should().Be(2m);
        decision.Inputs.Currency.Should().Be("USD");
        decision.Inputs.Limit.Should().Be(limit);
        var scope = decision.Scope!;
        scope.FundAccountId.Should().Be("FUND-1");
        scope.PeriodEnd.Should().Be(new DateOnly(2026, 5, 31));
        var receipt = new ExecutedStatementTolerancePolicy(Profile(limit).ProfileId, Profile(limit).Version,
            scope.PeriodEnd, "retained-policy")
        { Aggregate = decision };

        var summary = StatementToleranceAbsorption.Summarize(result.MatchGroups, result.GroupAllocations);
        var scenario = StatementVariancePolicy.Evaluate(scope, Profile(0m) with { Version = 99 }, summary, "USD");
        scenario.Outcome.Should().Be(StatementVarianceOutcome.RequiresReview);
        StatementVariancePolicy.Replay(receipt, scope).Should().Be(decision);
        result.Breaks.Should().HaveCount(outcome == StatementVarianceOutcome.RequiresReview ? 1 : 0);
        StatementVariancePolicy.Replay(receipt, scope with { FundAccountId = "foreign" }).Reason.Should().Be("VarianceScopeMismatch");
        StatementVariancePolicy.Replay(receipt, scope with { LedgerBookId = Guid.NewGuid() }).Outcome.Should().Be(StatementVarianceOutcome.Blocked);
        StatementVariancePolicy.Replay(receipt with { Version = 99 }, scope).Reason.Should().Be("VarianceScopeMismatch");
        StatementVariancePolicy.Replay(receipt with { Aggregate = decision with { Version = 99 } }, scope)
            .Reason.Should().Be("UnsupportedVariancePolicy");
        StatementVariancePolicy.Replay(receipt with { Aggregate = decision with { Reason = "approved" } }, scope)
            .Reason.Should().Be("VarianceDecisionMismatch");
        StatementVariancePolicy.Replay(receipt with { Aggregate = null }, scope).Reason.Should().Be("MissingVarianceEvidence");
    }

    [Fact]
    public void UnstatedInputsDoNotWaiveAggregateReview()
    {
        var summary = new StatementToleranceAbsorptionSummary([new("USD", 1, 0.05m, 0.05m)]);
        var scope = StatementVariancePolicy.ScopeOf(Import());
        StatementVariancePolicy.Evaluate(null, Profile(1m), summary, "USD").Outcome.Should().Be(StatementVarianceOutcome.Blocked);
        StatementVariancePolicy.Evaluate(scope, null, summary, "USD").Reason.Should().Be("MissingVarianceInput");
        StatementVariancePolicy.Evaluate(scope, Profile(1m), null, "USD").Reason.Should().Be("MissingVarianceInput");
        StatementVariancePolicy.Evaluate(scope, Profile(-1m), summary, "USD").Reason.Should().Be("InvalidVarianceInput");
        var linked = scope with
        {
            FundProfileId = "fund-a",
            LedgerBookId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            AccountingPeriodId = Guid.Parse("22222222-3333-4444-5555-666666666666"),
            AccountingAsOf = scope.PeriodEnd
        };
        StatementVariancePolicy.Evaluate(linked, Profile(100m), summary, "USD").Outcome
            .Should().Be(StatementVarianceOutcome.WithinLimit);
        foreach (var partial in new[]
        {
            linked with { LedgerBookId = null },
            linked with { LedgerBookId = Guid.Empty },
            linked with { AccountingPeriodId = null },
            linked with { AccountingPeriodId = Guid.Empty },
            linked with { FundProfileId = " " },
            linked with { AccountingAsOf = null },
            linked with { AccountingAsOf = default(DateOnly) }
        })
        {
            var blocked = StatementVariancePolicy.Evaluate(partial, Profile(100m), summary, "USD");
            blocked.Outcome.Should().Be(StatementVarianceOutcome.Blocked);
            blocked.Reason.Should().Be("IncompleteAccountingScope");
        }
        StatementVariancePolicy.Evaluate(linked with { AccountingAsOf = linked.PeriodEnd.AddDays(1) },
            Profile(100m), summary, "USD").Reason.Should().Be("VarianceScopeMismatch");
        foreach (var missing in new[] { new StatementToleranceAbsorptionSummary(null!), new StatementToleranceAbsorptionSummary([null!]) })
            StatementVariancePolicy.Evaluate(scope, Profile(100m), missing, "USD").Reason.Should().Be("MissingVarianceInput");
        foreach (var invalid in new StatementToleranceAbsorptionSummary[]
        {
            new([new("USD", 0, 50m, 50m)]),
            new([new("USD", 1, 10m, 50m)]),
            new([new("USD", 2, 10m, 5m), new("EUR", -1, 1m, 1m)]),
            new([new("USD", int.MaxValue, 10m, 1m), new("EUR", 1, 1m, 1m)])
        })
            StatementVariancePolicy.Evaluate(scope, Profile(100m), invalid, "USD").Reason.Should().Be("InvalidVarianceInput");

        var noFx = StatementVariancePolicy.Evaluate(scope, Profile(100m), summary, "EUR");
        noFx.BreakCode.Should().Be(StatementToleranceAbsorption.AggregateNotComparableBreakCode);
        noFx.Outcome.Should().Be(StatementVarianceOutcome.RequiresReview);
        noFx.Inputs!.ComparableAmount.Should().Be(0m);
        noFx.Inputs.NonComparableCount.Should().Be(1);
        StatementVariancePolicy.Evaluate(scope, Profile(100m), summary, null).Outcome.Should().Be(StatementVarianceOutcome.RequiresReview);
    }

    [Fact]
    public void Summary_ReportsCountTotalAndLargestOfAbsorbedDifferences()
    {
        var result = Match(cap: null);

        result.MatchCount.Should().Be(50);
        result.Breaks.Should().BeEmpty("without a limit every difference stays matched");
        var summary = StatementToleranceAbsorption.Summarize(result.MatchGroups, result.GroupAllocations);
        summary.ByCurrency.Should().Equal(new StatementToleranceAbsorbedAmountDto("USD", 50, 2.00m, 0.04m));
        (summary.Count, summary.Total, summary.Largest, summary.Currency).Should().Be((50, 2.00m, 0.04m, "USD"));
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
        StatementRunMatchGroupRecord Group(string id, string kind, string tier, decimal? quantity, decimal? value, decimal? amount) =>
            new(id, kind, tier, [], [], [], 0.9m) { QuantityVariance = quantity, MarketValueVariance = value, AmountVariance = amount };
        StatementRunMatchGroupRecord[] groups =
        [
            Group("position", "Position", "Tolerance", 0.0001m, -3m, null),
            Group("cash", "Cash", "Tolerance", null, null, 0.02m),
            Group("exact", "Transaction", "Exact", 0m, null, 0m),
            Group("no-value", "Position", "Tolerance", 0.0001m, null, null)
        ];
        var evidence = groups.ToDictionary(static group => group.MatchGroupId, static _ => new RetainedStatementMatchEvidence(
            "Tolerance", "", null, null, [], [new("s", "s", null, TradeDate, null, null, "1", "USD", null, null, null)], [], []));

        StatementToleranceAbsorption.Summarize(groups, evidence).ByCurrency
            .Should().Equal(new StatementToleranceAbsorbedAmountDto("USD", 2, 3.02m, 3m));

        var unstated = StatementToleranceAbsorption.Summarize(groups, null);
        unstated.Count.Should().Be(2);
        unstated.Total.Should().BeNull("a run that kept no currency cannot state one total");
        StatementToleranceAbsorption.BreakCodeFor(unstated, 100m, "USD")
            .Should().Be(StatementToleranceAbsorption.AggregateNotComparableBreakCode);
    }

    /// <summary>One USD trade and one JPY trade, each 0.04 from its booking; the provider has no JPY rate.</summary>
    private static StatementRunMatchResult MatchTwoCurrencies(decimal? cap, IReconciliationFxRateProvider rates)
    {
        CanonicalStatementRow Row(int number, string symbol, string currency) =>
            new("IMP-ABS", number, "EXT-1", symbol, 1m, 0m, -100.04m, "trade", TradeDate, $"raw-{number}") { Currency = currency };
        InternalLedgerTransaction Booking(string symbol, string currency) => new($"internal-txn:{symbol}", null, "EXT-1", symbol, currency,
            TradeDate, TradeDate, "trade", 1m, -100m, $"internal:journal:{symbol}");
        return StatementRunMatcher.Match(Import(), [Row(1, "USSEC", "USD"), Row(2, "JPSEC", "JPY")],
            new InternalReconciliationPopulations([], [], [Booking("USSEC", "USD"), Booking("JPSEC", "JPY")]),
            Profile(cap), rates, "USD", CreatedAt);
    }

    [Fact]
    public void MissingFxRate_KeepsEachCurrencySeparate()
    {
        var result = MatchTwoCurrencies(cap: null, IdentityReconciliationFxRateProvider.Instance);

        result.MatchCount.Should().Be(2);
        result.Breaks.Should().BeEmpty("no limit was set, so there is nothing to check");
        var summary = StatementToleranceAbsorption.Summarize(result.MatchGroups, result.GroupAllocations);
        summary.ByCurrency.Should().Equal(
            new StatementToleranceAbsorbedAmountDto("JPY", 1, 0.04m, 0.04m),
            new StatementToleranceAbsorbedAmountDto("USD", 1, 0.04m, 0.04m));
        (summary.Count, summary.Total, summary.Largest, summary.Currency).Should().Be((2, (decimal?)null, (decimal?)null, (string?)null));
    }

    [Theory]
    [InlineData("0.05", StatementToleranceAbsorption.AggregateNotComparableBreakCode)] // the two currencies added together would be 0.08
    [InlineData("0.01", StatementToleranceAbsorption.AggregateExceededBreakCode)]
    public void MissingFxRate_SendsALimitThatCannotBeCheckedToReview(string cap, string expectedCode)
    {
        var result = MatchTwoCurrencies(decimal.Parse(cap, CultureInfo.InvariantCulture), IdentityReconciliationFxRateProvider.Instance);

        var aggregate = result.Breaks.Should().ContainSingle().Subject;
        aggregate.Record.BreakCode.Should().Be(expectedCode);
        aggregate.Record.Delta.Should().Be(0.04m, "only the USD difference is in the limit's currency");
        aggregate.Record.ToleranceBreached.Should().BeTrue();
        aggregate.EngineResult.AllBrokerEvidenceReferences.Should().HaveCount(2);
        aggregate.EngineResult.Explanation.Should().Contain("0.04 JPY across 1 match");
        result.MatchCount.Should().Be(2, "the matches themselves are unchanged");
    }

    [Fact]
    public void AvailableFxRate_ConvertsBeforeTheLimitIsChecked()
    {
        var result = MatchTwoCurrencies(cap: 0.05m, new HalfRate());

        result.Breaks.Should().ContainSingle().Which.Record.BreakCode
            .Should().Be(StatementToleranceAbsorption.AggregateExceededBreakCode);
        StatementToleranceAbsorption.Summarize(result.MatchGroups, result.GroupAllocations).ByCurrency
            .Should().Equal(new StatementToleranceAbsorbedAmountDto("USD", 2, 0.06m, 0.04m));
    }

    /// <summary>A bank account whose closing balance is 100 away from the ledger, in the account's own currency.</summary>
    private static StatementRunMatchResult MatchBankCash(string accountCurrency, string? bookBaseCurrency, decimal cap,
        params ReconciliationFxQuote[] quotes)
    {
        var periodEnd = new DateOnly(2026, 5, 31);
        CanonicalStatementRow[] rows =
        [
            new("IMP-ABS", 1, "EXT-1", "", 0m, 0m, 10_100m, "cash", periodEnd, "raw-1") { Currency = accountCurrency }
        ];
        var accountId = Guid.NewGuid();
        var import = Import() with { FundAccountId = accountId.ToString("D"), SourceFileHash = new string('d', 64) };
        var bank = new StatementBankActivity(accountId, accountCurrency, import.SourceFileHash, Guid.NewGuid(), Guid.NewGuid(),
            1, import.StatementDate, true, false, [], []);
        var profile = Profile(cap) with { CashRules = [new CashToleranceRule("cash", 100m, null, TimeSpan.Zero)] };
        return StatementRunMatcher.Match(import, rows,
            new([], [new("internal-cash:1", "EXT-1", accountCurrency, 10_000m, "internal:balance:1", periodEnd)], [])
            { BankActivity = bank, BookBaseCurrency = bookBaseCurrency },
            profile, new TableReconciliationFxRateProvider(quotes), "USD", CreatedAt);
    }

    [Theory]
    [InlineData("JPY", "USD")] // 100 yen is not 100 US dollars
    [InlineData("USD", "EUR")] // the run's default currency is not the book's
    [InlineData("JPY", null)] // no book was resolved, so the limit's currency is unknown
    public void BankAccountInAnotherCurrencyWithoutARate_SendsTheLimitToReview(string accountCurrency, string? bookBaseCurrency)
    {
        var result = MatchBankCash(accountCurrency, bookBaseCurrency, cap: 100m);

        result.MatchCount.Should().Be(1, "the match itself is unchanged");
        var aggregate = result.Breaks.Should().ContainSingle().Subject;
        aggregate.Record.BreakCode.Should().Be(StatementToleranceAbsorption.AggregateNotComparableBreakCode);
        aggregate.Record.Delta.Should().Be(0m, "nothing was stated in the limit's currency");
        aggregate.EngineResult.Explanation.Should().Contain($"100 {accountCurrency} across 1 match");
        StatementToleranceAbsorption.Summarize(result.MatchGroups, result.GroupAllocations).ByCurrency
            .Should().Equal(new StatementToleranceAbsorbedAmountDto(accountCurrency, 1, 100m, 100m));
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("JPY")]
    public void BankAccountInTheBooksOwnCurrency_IsJudgedDirectly(string currency)
    {
        MatchBankCash(currency, currency, cap: 100m).Breaks.Should().BeEmpty();
        MatchBankCash(currency, currency, cap: 99m).Breaks.Should().ContainSingle().Which.Record.BreakCode
            .Should().Be(StatementToleranceAbsorption.AggregateExceededBreakCode);
    }

    [Fact]
    public void BankAccountInAnotherCurrencyWithADatedRate_IsConvertedBeforeTheLimitIsChecked()
    {
        var quote = new ReconciliationFxQuote("JPY", "USD", 0.0065m, new DateOnly(2026, 5, 29));

        MatchBankCash("JPY", "USD", cap: 0.65m, quote).Breaks.Should().BeEmpty();
        var aggregate = MatchBankCash("JPY", "USD", cap: 0.5m, quote).Breaks.Should().ContainSingle().Subject;
        aggregate.Record.BreakCode.Should().Be(StatementToleranceAbsorption.AggregateExceededBreakCode);
        aggregate.Record.Delta.Should().Be(0.65m);
        aggregate.EngineResult.Explanation.Should().Contain("100 JPY was converted at 0.0065 USD per JPY (direct rate of 2026-05-29)");
    }

    private sealed class HalfRate : IReconciliationFxRateProvider
    {
        public bool TryGetRate(string fromCurrency, string toCurrency, DateOnly asOf, out decimal rate)
        {
            rate = fromCurrency == toCurrency ? 1m : 0.5m;
            return true;
        }
    }
}
