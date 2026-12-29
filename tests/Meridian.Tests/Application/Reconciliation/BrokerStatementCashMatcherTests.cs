using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Application.Reconciliation;

/// <summary>Two external observations can corroborate a cash posting without proving period coverage.</summary>
public sealed class BrokerStatementCashMatcherTests
{
    private static readonly DateOnly May31 = new(2026, 5, 31);
    private static readonly DateTimeOffset Posted = new(2026, 5, 31, 16, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Compare_MixedStatement_IncludesOnlySignedCashMovements()
    {
        var statement = Statement(
            Row("div", "dividend", 12.345678901234567890m) with { Symbol = "SPY" },
            Row("deposit", "trade", 1200m, 3),
            Row("position", "position", 0m, 4),
            Row("balance", "cash", 19000m, 5),
            Row("fill", "trade", -200m, 6) with { Quantity = 2m, Price = 100m, Symbol = "SPY", FeesCommission = -1m });
        var activity = Activity(
            Cash("deposit", "CSD", 1200m),
            Cash("div", "DIV", 12.345678901234567890m) with { Symbol = "spy" });

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Select(row => row.Classification).Should().Equal("Matched", "UnverifiedType");
        rows.Should().OnlyContain(row => row.BrokerMinusStatement == 0m);
        rows[0].Statement!.Amount.Should().Be(12.345678901234567890m);
        rows[0].Broker!.PostedAt.Should().Be(Posted);
        rows[1].Statement!.ActivityType.Should().Be("trade");
        rows[1].Broker!.ActivityType.Should().Be("CSD");
    }

    [Fact]
    public void Compare_PendingPostingOrGenericStatementActivity_RemainsOpenDespiteEqualAmounts()
    {
        var statement = Statement(Row("a", "transaction", -5m), Row("b", "fee", -10m, 3));
        var broker = Activity(Cash("a", "FEE", -5m), Cash("b", "FEE", -10m) with { PostedAt = Posted.AddMinutes(1) })
            with
        { RetrievedAt = Posted };

        var rows = BrokerStatementCashMatcher.Compare(statement, broker);

        rows.Select(row => row.Classification).Should().Equal("UnverifiedType", "Unsupported");
        rows[0].BrokerMinusStatement.Should().Be(0m);
        rows[1].BrokerMinusStatement.Should().BeNull();
    }

    [Fact]
    public void Compare_FeesAndReversals_PreservesEachSignedDiscrepancyWithoutNetting()
    {
        var statement = Statement(Row("charge", "fee", -2m), Row("refund", "fee", -2m, 3), Row("tax", "fee", -10m, 4));
        var activity = Activity(Cash("charge", "FEE", -3.25m), Cash("refund", "FEE", 1.50m),
            Cash("tax", "FEE", -10.00000001m) with { PostedAt = Posted.AddDays(-1) });

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Should().HaveCount(3).And.OnlyContain(row => row.Classification == "FeeDiscrepancy");
        rows.Select(row => row.BrokerMinusStatement).Should().Equal(-1.25m, 3.50m, -0.00000001m);
        rows[2].NextAction.Should().Contain("posting");
    }

    [Fact]
    public void Compare_EmbeddedFee_CannotInferCommissionFromNetEvenWhenZeroIsExplicit()
    {
        var statement = Statement(Row("known", "deposit", 100m) with { FeesCommission = -2m },
            Row("zero", "deposit", 100m, 3) with { FeesCommission = 0m }, Row("absent", "deposit", 100m, 4));
        var activity = Activity(Cash("known", "DEPOSIT", 100m), Cash("zero", "DEPOSIT", 100m), Cash("absent", "DEPOSIT", 100m));

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Select(row => row.Classification).Should().Equal("UnverifiedFee", "UnverifiedFee", "Matched");
        rows[0].Statement!.FeesCommission.Should().Be(-2m);
        rows[0].NextAction.Should().Contain("commission");
        rows[1].Statement!.FeesCommission.Should().Be(0m);
        rows[2].Statement!.FeesCommission.Should().BeNull();
        rows.Should().OnlyContain(row => row.Broker!.FeesCommission == null && row.BrokerMinusStatement == 0m);
    }

    [Fact]
    public void Compare_StatementBoundary_UsesUtcAndOnlyAdmitsNearbyOutsidePostingsByReference()
    {
        var statement = Statement(Row("end", "deposit", 1m), Row("utc", "deposit", 2m, 3), Row("late", "deposit", 3m, 4),
            Row("start", "deposit", 4m, 5) with { TradeDate = new DateOnly(2026, 5, 1) },
            Row("outside", "deposit", 5m, 6) with { TradeDate = new DateOnly(2026, 4, 30) });
        var activity = Activity(
            Cash("end", "CSD", 1m) with { PostedAt = Posted.AddDays(3) },
            Cash("utc", "CSD", 2m) with { PostedAt = new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.FromHours(2)) },
            Cash("late", "CSD", 3m) with { PostedAt = Posted.AddDays(4) },
            Cash("start", "CSD", 4m) with { PostedAt = Posted.AddDays(-31) },
            Cash("unrelated", "CSD", 4m) with { PostedAt = Posted.AddDays(1) });

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Select(row => row.Classification).Should().Equal("OutsidePeriod", "TimingDifference", "TimingDifference", "Matched", "StatementOnly");
        rows[1].Broker!.Date.Should().Be(new DateOnly(2026, 4, 30));
        rows[2].Broker!.Date.Should().Be(new DateOnly(2026, 6, 3));
        rows[3].Broker!.Date.Should().Be(May31);
        rows[4].Broker.Should().BeNull();
        rows[4].BrokerMinusStatement.Should().BeNull();
    }

    [Fact]
    public void Compare_SettlementDiffersFromTrade_PreservesBothDatesAndDoesNotAutoClear()
    {
        var statement = Statement(Row("a", "interest", 31m) with { SettlementDate = new DateOnly(2026, 6, 2) });
        var activity = Activity(Cash("a", "INT", 31m) with { PostedAt = Posted.AddDays(2) });

        var row = BrokerStatementCashMatcher.Compare(statement, activity).Should().ContainSingle().Which;

        row.Classification.Should().Be("TimingDifference");
        row.Statement!.Date.Should().Be(May31);
        row.Statement.SettlementDate.Should().Be(new DateOnly(2026, 6, 2));
        row.BrokerMinusStatement.Should().Be(0m);
        row.NextAction.Should().Contain("settlement");
    }

    [Fact]
    public void Compare_RepeatedIdsOrFallbackTies_PreservesEachOccurrenceAndStableRowIdsOnReplay()
    {
        var source = new[] { Row("dup", "fee", -1m), Row(null, "interest", 10m, 3), Row(null, "interest", 10m, 4) };
        var broker = new[] { Cash("dup", "FEE", -1m), Cash("dup", "FEE", -1m), Cash("other", "INT", 10m) };

        var rows = BrokerStatementCashMatcher.Compare(Statement(source), Activity(broker));
        var replay = BrokerStatementCashMatcher.Compare(Statement(source.Reverse().ToArray()), Activity(broker.Reverse().ToArray()));

        rows.Should().HaveCount(6).And.OnlyContain(row => row.Classification == "Ambiguous"
            && row.BrokerMinusStatement == null && row.NextAction.Length > 0);
        rows.Select(row => row.RowId).Should().OnlyHaveUniqueItems().And.Equal(replay.Select(row => row.RowId));
        rows.Count(row => row.Statement != null).Should().Be(3);
        rows.Count(row => row.Broker != null).Should().Be(3);
    }

    [Fact]
    public void Compare_MissingReference_RequiresUniqueExactTypedEvidenceAndNeverOverridesDifferentIds()
    {
        var statement = Statement(Row(null, "fee", -5m), Row("lower", "interest", 5m, 3),
            Row(null, "trade", 4m, 4), Row(null, "fee", -10m, 5));
        var activity = Activity(Cash("a", "FEE", -5m), Cash("LOWER", "INT", 5m),
            Cash("b", "DEPOSIT", 4m), Cash("c", "FEE", -10m) with { Currency = "EUR" });

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Should().HaveCount(7);
        var matched = rows.Should().ContainSingle(row => row.Classification == "Matched").Which;
        matched.Broker!.TransactionId.Should().Be("a");
        matched.MatchBasis.Should().Contain("Unique");
        rows.Count(row => row.Classification == "StatementOnly").Should().Be(3);
        rows.Count(row => row.Classification == "BrokerOnly").Should().Be(3);
    }

    [Theory]
    [InlineData("fee", "HTB")]
    [InlineData("fee", "CFEE")]
    [InlineData("fee", "PTC")]
    [InlineData("dividend", "DIVFT")]
    public void Compare_UnidentifiedBroadType_DoesNotClearSpecificActivity(string type, string code)
    {
        var statement = Statement(Row(null, type, 10m));
        var broker = Activity(Cash("specific", code, 10m));

        var rows = BrokerStatementCashMatcher.Compare(statement, broker);

        rows.Should().HaveCount(2).And.OnlyContain(row => row.Classification != "Matched" && row.BrokerMinusStatement == null);
    }

    [Fact]
    public void Compare_RichBrokerActivity_MustCorroborateTheCashRowWhenPresent()
    {
        var statement = Statement(Row("ok", "dividend", 10m), Row("stock", "dividend", 10m, 3), Row("changed", "dividend", 10m, 4));
        var income = new BrokerageActivityEventDto("ok", "DIV", BrokerageActivityCategory.Dividend,
            BrokerageActivitySubtype.CashDividend, Posted, "USD", 10m);
        var broker = Activity(Cash("ok", "DIV", 10m), Cash("stock", "DIV", 10m), Cash("changed", "DIV", 10m)) with
        {
            Activities = [income, income with { EventId = "stock", Subtype = BrokerageActivitySubtype.StockDividend },
                income with { EventId = "changed", NetAmount = 20m }]
        };

        var rows = BrokerStatementCashMatcher.Compare(statement, broker);

        rows.Select(row => row.Classification).Should().Equal("Matched", "Unsupported", "Unsupported");
        rows.Skip(1).Should().OnlyContain(row => row.BrokerMinusStatement == null && row.NextAction.Contains("activity"));
    }

    [Fact]
    public void Compare_ConflictingEconomics_NoCurrencyConversionOrArithmeticOnUnknownEvidence()
    {
        var statement = Statement(Row("currency", "deposit", 10m), Row("unknown", "deposit", 10m, 3),
            Row("type", "interest", 10m, 4), Row("code", "transaction", 0m, 5),
            Row("symbol", "dividend", 10m, 6) with { Symbol = "ABCD" }, Row("amount", "interest", 10m, 7));
        var activity = Activity(Cash("currency", "CSD", 11m) with { Currency = "EUR" },
            Cash("unknown", "CSD", 10m) with { Currency = "" }, Cash("type", "FEE", 10m), Cash("code", "DIVSTOCK", 0m),
            Cash("symbol", "DIV", 10m) with { Symbol = "OTHER" }, Cash("amount", "INT", 9.50m));

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Select(row => row.Classification).Should().Equal(
            "CurrencyMismatch", "Unsupported", "IdentityConflict", "Unsupported", "IdentityConflict", "AmountDifference");
        rows.Take(5).Should().OnlyContain(row => row.BrokerMinusStatement == null);
        rows[5].BrokerMinusStatement.Should().Be(-0.50m);
        rows.Should().OnlyContain(row => row.NextAction.Length > 0);
    }

    [Fact]
    public void Compare_ReportedZero_PreservesBothObservationsButRequiresPresenceEvidence()
    {
        var row = BrokerStatementCashMatcher.Compare(Statement(Row("a", "fee", 0m)),
            Activity(Cash("a", "FEE", 0m))).Should().ContainSingle().Which;

        row.Classification.Should().Be("UnverifiedAmount");
        row.Broker!.Amount.Should().Be(0m);
        row.Statement!.Amount.Should().Be(0m);
        row.BrokerMinusStatement.Should().BeNull();
    }

    [Fact]
    public void Compare_UnrepresentableDifference_DoesNotRoundAwayOrDropOriginalLegs()
    {
        var statement = Statement(Row("a", "deposit", -1m), Row("b", "deposit", 0.0000000000000000000000000001m, 3));
        var activity = Activity(Cash("a", "CSD", decimal.MaxValue), Cash("b", "CSD", 1000m));

        var rows = BrokerStatementCashMatcher.Compare(statement, activity);

        rows.Should().HaveCount(2).And.OnlyContain(row => row.Classification == "Unsupported" && row.BrokerMinusStatement == null);
        rows[0].Broker!.Amount.Should().Be(decimal.MaxValue);
        rows[1].Statement!.Amount.Should().Be(0.0000000000000000000000000001m);
    }

    [Fact]
    public void Compare_AccountOrPeriodConflict_RefusesTheEntireComparison()
    {
        var row = Row("a", "fee", -1m);
        var statement = Statement(row);
        var activity = Activity(Cash("a", "FEE", -1m));

        Action account = () => BrokerStatementCashMatcher.Compare(statement, activity with { AccountId = "ext-1" });
        Action mixed = () => BrokerStatementCashMatcher.Compare(Statement(row, row with { Account = "OTHER" }), activity);
        Action reversed = () => BrokerStatementCashMatcher.Compare(statement with
        {
            Import = statement.Import with { StatementPeriodStart = new DateOnly(2026, 6, 1) }
        }, activity);

        account.Should().Throw<InvalidOperationException>();
        mixed.Should().Throw<InvalidOperationException>();
        reversed.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Compare_BrokerPenceAgainstStatementPounds_IsNeverAMatch()
    {
        // The broker posted 250 pence. The statement row says 250 pounds.
        var statement = Statement(Row("div", "dividend", 250m) with { Currency = "GBP" });

        var pence = BrokerStatementCashMatcher.Compare(statement, Activity(Cash("div", "DIV", 250m) with { Currency = "GBp" }))
            .Should().ContainSingle().Subject;
        pence.Classification.Should().Be("Unsupported");
        pence.Broker!.Currency.Should().Be("GBX");
        pence.BrokerMinusStatement.Should().BeNull();

        var cents = BrokerStatementCashMatcher.Compare(Statement(Row("div", "dividend", 250m) with { Currency = "ZAR" }),
            Activity(Cash("div", "DIV", 250m) with { Currency = "ZAr" })).Should().ContainSingle().Subject;
        cents.Classification.Should().Be("CurrencyMismatch");
        cents.BrokerMinusStatement.Should().BeNull();
    }

    [Fact]
    public void Compare_Cancelled_DoesNotReturnAnEmptySuccessfulComparison()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Action compare = () => BrokerStatementCashMatcher.Compare(Statement(), Activity(), cancel.Token);
        compare.Should().Throw<OperationCanceledException>();
    }

    private static BrokerStatementImportResult Statement(params CanonicalStatementRow[] rows) =>
        new(new CanonicalStatementImport("import", "alpaca", May31, Posted.AddDays(7), "statement.csv", "fixture", rows.Length, rows.Length)
        {
            FundAccountId = "fund-account",
            ExternalAccountId = "EXT-1",
            StatementPeriodStart = new DateOnly(2026, 5, 1)
        }, rows);

    private static CanonicalStatementRow Row(string? id, string type, decimal signedAmount, int sourceRow = 2) =>
        new("import", sourceRow, "EXT-1", "", 0, 0, signedAmount, type, May31, "row") { ExternalTransactionId = id };

    private static BrokerageActivitySnapshotDto Activity(params BrokerageCashTransactionDto[] rows) =>
        new("alpaca", "EXT-1", Posted.AddDays(7), [], [], rows);

    private static BrokerageCashTransactionDto Cash(string id, string type, decimal signedAmount) =>
        new(id, type, signedAmount, "USD", Posted);
}
