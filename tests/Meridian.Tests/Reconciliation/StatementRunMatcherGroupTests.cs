using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Reconciliation;

/// <summary>
/// Live-path evidence that the statement-run matcher retains group-aware match records and that
/// its outcome — matched groups and break identities alike — is invariant under permutation of the
/// internal populations a provider happens to enumerate in a different order.
/// </summary>
public sealed class StatementRunMatcherGroupTests
{
    private static readonly DateOnly TradeDate = new(2026, 5, 27);
    private static readonly DateTimeOffset CreatedAt = new(2026, 5, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Match_RetainsGroupRecordsForPairAndSplitMatches()
    {
        var result = StatementRunMatcher.Match(
            Import(),
            Rows(),
            Populations(),
            StatementToleranceProfile.Default,
            IdentityReconciliationFxRateProvider.Instance,
            "USD",
            CreatedAt);

        result.MatchCount.Should().Be(2);
        result.MatchGroups.Should().HaveCount(result.MatchCount);
        var split = result.MatchGroups.Should()
            .ContainSingle(group => group.RuleIds.Contains("statement-transaction-split-v1"))
            .Subject;
        split.Kind.Should().Be("Transaction");
        split.StatementEvidenceReferences.Should().Equal("IMP-1:1");
        split.InternalEvidenceReferences.Should().Equal("internal:journal:leg-a", "internal:journal:leg-b");
        var allocations = result.GroupAllocations[split.MatchGroupId];
        allocations.LedgerAllocations.Select(item => item.Amount).Should().Equal("-3000", "-2000");
        allocations.Residuals.Should().ContainSingle(item => item.Measure == "Net amount" && item.Unit == "USD"
            && item.SourceTotal == "-5000" && item.LedgerTotal == "-5000" && item.Residual == "0");
        var pair = result.MatchGroups.Should()
            .ContainSingle(group => group.RuleIds.Contains("statement-transaction-exact-v1"))
            .Subject;
        pair.StatementEvidenceReferences.Should().Equal("IMP-1:2");
        pair.InternalEvidenceReferences.Should().Equal("internal:journal:pair");
        result.Breaks.Should().ContainSingle("only the row with no internal counterpart breaks")
            .Which.Record.SourceReference.Should().Be("IMP-1:3");
    }

    [Theory]
    [InlineData(5, -1000, -1002)]
    [InlineData(5, -1002, -1002)]
    [InlineData(-5, 1000, 998)]
    [InlineData(-5, 998, 998)]
    public void Match_ComparesSignedCashAfterChargingTheCommissionExactlyOnce(decimal quantity, decimal cash, decimal net)
    {
        var row = Rows()[1] with { Quantity = quantity, Price = 200m, CashAmount = cash, FeesCommission = 2m };
        var ledger = Populations().LedgerTransactions[^1] with { Quantity = quantity, NetAmount = net, Price = 200m };
        StatementRunMatchResult Compare(decimal amount) => StatementRunMatcher.Match(Import(), [row],
            new([], [], [ledger with { NetAmount = amount }]), StatementToleranceProfile.Default,
            IdentityReconciliationFxRateProvider.Instance, "USD", CreatedAt);
        var matched = Compare(net);
        matched.Breaks.Should().BeEmpty();
        var evidence = matched.GroupAllocations[matched.MatchGroups.Single().MatchGroupId];
        var balance = evidence.Residuals.Single(item => item.Measure == "Net amount");
        balance.SourceTotal.Should().Be(net.ToString(CultureInfo.InvariantCulture));
        balance.LedgerTotal.Should().Be(balance.SourceTotal);
        Compare(net - 2m).Breaks.Should().NotBeEmpty();
    }

    [Fact]
    public void Match_PreservesExactSignedGroupContributionsBeyondBinaryFloatPrecision()
    {
        var rows = Rows().Take(1).Select(item => item with { CashAmount = -9_007_199_254_740_992.123456m }).ToArray();
        var ledger = Populations().LedgerTransactions.Take(2).ToArray();
        ledger[0] = ledger[0] with { NetAmount = -9_007_199_254_740_991.123455m, EvidenceReference = "shared-journal" };
        ledger[1] = ledger[1] with { NetAmount = -1.000001m, EvidenceReference = "shared-journal" };
        var result = StatementRunMatcher.Match(Import(), rows, new([], [], ledger), StatementToleranceProfile.Default,
            IdentityReconciliationFxRateProvider.Instance, "USD", CreatedAt);

        var group = result.MatchGroups.Should().ContainSingle().Subject;
        var evidence = result.GroupAllocations[group.MatchGroupId];
        evidence.LedgerAllocations.Select(item => item.RecordId).Should().Equal(ledger.Select(item => item.TransactionId));
        evidence.LedgerAllocations.Select(item => item.Amount).Should().Equal("-9007199254740991.123455", "-1.000001");
        var amount = evidence.Residuals.Single(item => item.Measure == "Net amount");
        amount.SourceTotal.Should().Be("-9007199254740992.123456");
        amount.LedgerTotal.Should().Be(amount.SourceTotal);
        decimal.Parse(amount.Residual, System.Globalization.CultureInfo.InvariantCulture).Should().Be(0m);
        result.Breaks.Should().BeEmpty();
    }

    [Fact]
    public void Match_ProducesIdenticalGroupsAndBreakIds_UnderInternalPopulationPermutation()
    {
        var populations = Populations();
        var permuted = new InternalReconciliationPopulations(
            populations.Positions,
            populations.CashBalances,
            populations.LedgerTransactions.Reverse().ToArray());

        var forward = StatementRunMatcher.Match(
            Import(), Rows(), populations, StatementToleranceProfile.Default,
            IdentityReconciliationFxRateProvider.Instance, "USD", CreatedAt);
        var reversed = StatementRunMatcher.Match(
            Import(), Rows(), permuted, StatementToleranceProfile.Default,
            IdentityReconciliationFxRateProvider.Instance, "USD", CreatedAt);

        ProjectGroups(forward).Should().Equal(ProjectGroups(reversed));
        forward.Breaks.Select(static item => item.Record.BreakId)
            .Should().Equal(reversed.Breaks.Select(static item => item.Record.BreakId));
    }

    [Theory]
    [InlineData("EUR", "Market value not compared: no EUR\u2192USD rate for 2026-05-27.")]
    [InlineData("", "Market value not compared: the statement row states no currency to convert to USD.")]
    public void Match_ForeignPositionWithoutRate_IsACandidateForReviewNotAMatch(string currency, string expected)
    {
        var result = MatchPosition(currency, IdentityReconciliationFxRateProvider.Instance);

        result.MatchCount.Should().Be(0, "agreement on quantity alone must not be accepted automatically");
        result.MatchGroups.Should().BeEmpty();
        var item = result.Breaks.Should().ContainSingle().Subject;
        item.Record.BreakCode.Should().Be("POSITION_MARKET_VALUE_UNAVAILABLE");
        item.Record.ToleranceBreached.Should().BeTrue("an unavailable comparison is not within tolerance");
        item.EngineResult.MatchTier.Should().Be(StatementMatchTier.Candidate);
        item.MatchEvidence.Tier.Should().Be("Candidate");
        item.MatchEvidence.MarketValueNotCompared.Should().Be(expected);
        item.MatchEvidence.Explanation.Should().EndWith(expected);
        item.MatchEvidence.LedgerAllocations.Should().ContainSingle();
        item.MatchEvidence.SourceAllocations.Should().ContainSingle().Which.FxConversion.Should().BeNull();
        item.MatchEvidence.Residuals.Should().NotContain(row => row.Measure == "Market value");
    }

    [Fact]
    public void Match_BookStatesNoMarketValue_MatchesOnQuantityWithOrWithoutARate()
    {
        // The production population provider never states a market value, so a rate could not make the
        // comparison possible and must not be what clears a break.
        var withoutRate = MatchPosition("EUR", IdentityReconciliationFxRateProvider.Instance, bookValue: null);
        var withRate = MatchPosition("EUR", new RateOnlyProvider(), bookValue: null);

        withoutRate.Breaks.Should().BeEmpty();
        withRate.Breaks.Should().BeEmpty();
        withoutRate.MatchGroups.Should().ContainSingle();
        withRate.MatchGroups.Should().ContainSingle();
        withoutRate.GroupAllocations.Values.Should().ContainSingle().Which.MarketValueNotCompared
            .Should().Be("Market value not compared: no EUR\u2192USD rate for 2026-05-27.");
    }

    [Fact]
    public void Match_BookStatesNoMarketValueAndQuantityDiffers_StaysAnOrdinaryCandidate()
        => MatchPosition("EUR", IdentityReconciliationFxRateProvider.Instance, bookQuantity: 90m, bookValue: null)
            .Breaks.Should().ContainSingle().Which.Record.BreakCode.Should().Be("POSITION_CANDIDATE");

    [Fact]
    public void Match_ForeignPositionWithoutRate_StillChecksAccruedInterest()
    {
        var valued = MatchPosition("EUR", IdentityReconciliationFxRateProvider.Instance, accrued: 12m);
        var unvalued = MatchPosition("EUR", IdentityReconciliationFxRateProvider.Instance, bookValue: null, accrued: 12m);

        valued.Breaks.Select(item => item.Record.BreakCode).Should().Equal(
            "POSITION_MARKET_VALUE_UNAVAILABLE", "POSITION_ACCRUED_INTEREST_UNAVAILABLE");
        valued.Breaks.Select(item => item.Record.BreakId).Should().OnlyHaveUniqueItems();
        unvalued.MatchCount.Should().Be(1);
        unvalued.Breaks.Should().ContainSingle().Which.Record.BreakCode.Should().Be("POSITION_ACCRUED_INTEREST_UNAVAILABLE");
    }

    [Fact]
    public void Match_ForeignPositionWithoutRateAndDifferentQuantity_StaysAnOrdinaryCandidate()
    {
        var result = MatchPosition("EUR", IdentityReconciliationFxRateProvider.Instance, bookQuantity: 90m);

        var item = result.Breaks.Should().ContainSingle().Subject;
        item.Record.BreakCode.Should().Be("POSITION_CANDIDATE", "the quantity difference is the first thing to resolve");
        item.Record.Delta.Should().Be(80m);
        item.MatchEvidence.MarketValueNotCompared.Should().NotBeNull();
    }

    [Fact]
    public void Match_ForeignPositionWithRate_RetainsTheRateBehindTheComparedValue()
    {
        var result = MatchPosition("EUR", new TableReconciliationFxRateProvider(
            [new("EUR", "USD", 1.10m, TradeDate.AddDays(-2))], source: "rates r1"));

        result.Breaks.Should().BeEmpty();
        var evidence = result.GroupAllocations.Should().ContainSingle().Subject.Value;
        evidence.Tier.Should().Be("Exact");
        evidence.MarketValueNotCompared.Should().BeNull();
        var source = evidence.SourceAllocations.Should().ContainSingle().Subject;
        source.FxConversion.Should().Be(new StatementFxConversion(
            "EUR", "USD", "1000", "1.10", TradeDate.AddDays(-2), "direct", "rates r1"));
        decimal.Parse(source.Amount!, CultureInfo.InvariantCulture).Should().Be(
            decimal.Parse(source.FxConversion!.SourceAmount, CultureInfo.InvariantCulture)
            * decimal.Parse(source.FxConversion.Rate, CultureInfo.InvariantCulture));
        evidence.LedgerAllocations.Should().ContainSingle().Which.FxConversion.Should().BeNull("the book was already in USD");
    }

    [Fact]
    public void Match_ForeignCashAndTransactions_RetainTheRateOnBothSides()
    {
        var rates = new TableReconciliationFxRateProvider([new("USD", "EUR", 0.5m, TradeDate)]);
        CanonicalStatementRow[] rows =
        [
            new("IMP-1", 1, "EXT-1", "", 0m, 0m, 100m, "cash", new DateOnly(2026, 5, 31), "raw-1") { Currency = "EUR" },
            new("IMP-1", 2, "EXT-1", "SAP", 5m, 0m, -50m, "trade", TradeDate, "raw-2") { Currency = "EUR" }
        ];
        var result = StatementRunMatcher.Match(Import(), rows, new([],
            [new InternalCashBalance("cash", "EXT-1", "EUR", 100m, "internal:cash", new DateOnly(2026, 5, 31))],
            [new InternalLedgerTransaction("txn", null, "EXT-1", "SAP", "EUR", TradeDate, TradeDate, "trade", 5m, -50m, "internal:txn")]),
            StatementToleranceProfile.Default, rates, "USD", CreatedAt);

        result.Breaks.Should().BeEmpty();
        result.GroupAllocations.Should().HaveCount(2);
        result.GroupAllocations.Values.SelectMany(match => match.SourceAllocations.Concat(match.LedgerAllocations))
            .Should().HaveCount(4).And.OnlyContain(row => row.FxConversion != null
                && row.FxConversion.FromCurrency == "EUR" && row.FxConversion.Rate == "2" && row.FxConversion.Method == "inverse");
    }

    [Theory]
    [InlineData("GBp", "GBP")]
    [InlineData("ZAr", "ZAR")]
    public void Match_MinorUnitBook_IsNeitherMatchedNorConvertedAsTheMajorCurrency(string booked, string major)
    {
        // The book holds 250 minor units. The statement holds 250 of the major currency.
        var close = new DateOnly(2026, 5, 31);
        CanonicalStatementRow[] rows =
        [
            new("IMP-1", 1, "EXT-1", "", 0m, 0m, 250m, "cash", close, "raw-1") { Currency = major },
            new("IMP-1", 2, "EXT-1", "LSEG", 1m, 0m, -250m, "trade", TradeDate, "raw-2") { Currency = major }
        ];
        var book = new InternalReconciliationPopulations([],
            [new InternalCashBalance("cash", "EXT-1", booked, 250m, "internal:cash", close)],
            [new InternalLedgerTransaction("txn", null, "EXT-1", "LSEG", booked, TradeDate, TradeDate, "trade", 1m, -250m, "internal:txn")]);
        var rates = new TableReconciliationFxRateProvider([new(major, "USD", 1.25m, TradeDate)]);

        var earlier = StatementRunMatcher.Match(Import(), rows, book, StatementToleranceProfile.Default, rates, "USD", CreatedAt,
            StatementMatcherRevision.V6);
        var current = StatementRunMatcher.Match(Import(), rows, book, StatementToleranceProfile.Default, rates, "USD", CreatedAt);

        earlier.MatchCount.Should().Be(2, "v6 upper-cased the code and matched amounts a hundred times apart");
        current.MatchCount.Should().Be(0);
        current.Breaks.Should().NotBeEmpty();
        current.Breaks.SelectMany(item => item.MatchEvidence.LedgerAllocations).Should().OnlyContain(row => row.FxConversion == null);
    }

    [Fact]
    public void Match_PenceStatementRow_KeepsItsUnit()
    {
        var row = PositionRow("GBp") with { Quantity = 1m, Price = 250m };
        var rates = new TableReconciliationFxRateProvider([new("GBP", "USD", 1.25m, TradeDate)]);

        var result = StatementRunMatcher.Match(Import(), [row],
            new([new InternalPortfolioPosition("i-sap", "EXT-1", "SAP", TradeDate, 1m, 312.50m, "internal:pos:sap")], [], []),
            StatementToleranceProfile.Default, rates, "USD", CreatedAt);

        result.MatchCount.Should().Be(0, "250 pence has no value of USD 312.50");
        result.Breaks.Should().ContainSingle().Which.MatchEvidence.MarketValueNotCompared.Should().Contain("GBX");
    }

    [Fact]
    public void Match_ProviderWithoutRateEvidence_RetainsTheRateAndLeavesItsOriginUnstated()
    {
        var evidence = MatchPosition("EUR", new RateOnlyProvider()).GroupAllocations.Values.Should().ContainSingle().Subject;

        evidence.SourceAllocations.Should().ContainSingle().Which.FxConversion
            .Should().Be(new StatementFxConversion("EUR", "USD", "1000", "1.1", null, null, null));
    }

    [Fact]
    public void Match_UnpairedForeignPositionWithoutRate_DoesNotClaimASkippedComparison()
    {
        var result = StatementRunMatcher.Match(Import(), [PositionRow("EUR")], new([], [], []),
            StatementToleranceProfile.Default, IdentityReconciliationFxRateProvider.Instance, "USD", CreatedAt);

        result.Breaks.Should().ContainSingle().Which.MatchEvidence.MarketValueNotCompared.Should().BeNull();
    }

    private static StatementRunMatchResult MatchPosition(
        string currency, IReconciliationFxRateProvider rates, decimal bookQuantity = 10m,
        decimal? bookValue = 1_100m, decimal? accrued = null)
        => StatementRunMatcher.Match(Import(), [PositionRow(currency) with { AccruedInterest = accrued }],
            new([new InternalPortfolioPosition("i-sap", "EXT-1", "SAP", TradeDate, bookQuantity, bookValue, "internal:pos:sap")
                { AccruedInterest = accrued }], [], []),
            StatementToleranceProfile.Default, rates, "USD", CreatedAt);

    private sealed class RateOnlyProvider : IReconciliationFxRateProvider
    {
        public bool TryGetRate(string fromCurrency, string toCurrency, DateOnly asOf, out decimal rate)
        {
            rate = 1.1m;
            return true;
        }
    }

    private static CanonicalStatementRow PositionRow(string currency)
        => new("IMP-1", 1, "EXT-1", "SAP", 10m, 100m, 0m, "position", TradeDate, "raw-1") { Currency = currency };

    private static IEnumerable<string> ProjectGroups(StatementRunMatchResult result)
        => result.MatchGroups.Select(static group => string.Join(
            '|',
            group.MatchGroupId,
            group.Kind,
            group.MatchTier,
            string.Join(',', group.RuleIds),
            string.Join(',', group.StatementEvidenceReferences),
            string.Join(',', group.InternalEvidenceReferences)));

    private static CanonicalStatementImport Import() => new(
        "IMP-1",
        "custodian",
        TradeDate,
        CreatedAt,
        "statements/sample.xml",
        "checksum",
        3,
        3)
    {
        FundAccountId = "FUND-1",
        ExternalAccountId = "EXT-1",
        StatementPeriodStart = new DateOnly(2026, 5, 1),
        StatementPeriodEnd = new DateOnly(2026, 5, 31)
    };

    private static IReadOnlyList<CanonicalStatementRow> Rows() =>
    [
        // Settles internally as two ledger legs (6 + 4 shares, -3000 + -2000).
        new("IMP-1", 1, "EXT-1", "SPY", 10m, 0m, -5_000m, "trade", TradeDate, "raw-1"),
        // Pairs one-to-one with a single internal transaction.
        new("IMP-1", 2, "EXT-1", "MSFT", 5m, 0m, -1_000m, "trade", TradeDate, "raw-2"),
        // No internal counterpart: must stay an honest break.
        new("IMP-1", 3, "EXT-1", "XYZ", 1m, 0m, -42m, "trade", TradeDate, "raw-3")
    ];

    private static InternalReconciliationPopulations Populations() => new(
        [],
        [],
        [
            new InternalLedgerTransaction(
                "internal-txn:EXT-1:leg-a", null, "EXT-1", "SPY", "USD",
                TradeDate, TradeDate, "trade", 6m, -3_000m, "internal:journal:leg-a"),
            new InternalLedgerTransaction(
                "internal-txn:EXT-1:leg-b", null, "EXT-1", "SPY", "USD",
                TradeDate, TradeDate, "trade", 4m, -2_000m, "internal:journal:leg-b"),
            new InternalLedgerTransaction(
                "internal-txn:EXT-1:pair", null, "EXT-1", "MSFT", "USD",
                TradeDate, TradeDate, "trade", 5m, -1_000m, "internal:journal:pair")
        ]);
}
