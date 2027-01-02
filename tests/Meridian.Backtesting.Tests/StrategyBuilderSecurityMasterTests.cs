using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Tests for the Security Master's role in strategy definitions: what expressions can read from
/// recorded terms and dividend history, and what the builder reports about each instrument.
/// </summary>
public sealed class StrategyBuilderSecurityMasterTests
{
    private static readonly DateOnly Start = new(2016, 1, 4);

    // ------------------------------------------------------------------ //
    //  Reference data in the engine                                        //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Expressions_ReadRecordedConstantsDatesAndDividends()
    {
        var reference = Reference(new StrategyInstrumentReference(
            constants: new Dictionary<string, double> { ["dividend_rate"] = 6d },
            dates: new Dictionary<string, DateOnly> { ["call"] = Start.AddDays(30) },
            distributions:
            [
                new(Start.AddDays(-400), 0.375m),   // older than a year by the last day
                new(Start.AddDays(-100), 0.375m),
                new(Start.AddDays(1), 0.40m),
                new(Start.AddDays(60), 9.99m)       // not yet ex: must never be seen
            ]));

        var values = Evaluate(reference, closes: [20m, 20m, 20m],
            "X.dividend_rate", "X.days_to_call", "X.last_dividend", "X.days_since_ex_dividend", "X.trailing_dividend", "X.dividend_yield");

        values.Should().Equal(6d, 28d, 0.40d, 1d, 0.775d, 0.775d / 20d);
    }

    [Theory]
    [InlineData("-X.dividend_rate", -2d)]
    [InlineData("mean(X.close, X.dividend_rate)", 20d)]
    public void RecordedConstant_IsObservedOnlyWhenFoldedExpressionOrConfiguredIndicatorRuns(string expression, double expected)
    {
        var reference = Reference(new StrategyInstrumentReference(new Dictionary<string, double> { ["dividend_rate"] = 2d }));
        var strategy = new ComposedStrategy(Definition(expression), referenceData: reference);
        strategy.HasEvaluatedReferenceConstant("X", "dividend_rate").Should().BeFalse();
        Drive(strategy, [20m, 20m, 20m]);
        strategy.Journal[^1].Series["s0"].Should().Be(expected);
        strategy.HasEvaluatedReferenceConstant("x", "DIVIDEND_RATE").Should().BeTrue();
    }

    [Fact]
    public void DividendFields_AreMissingUntilADistributionHasGoneEx()
    {
        var reference = Reference(new StrategyInstrumentReference(distributions: [new(Start.AddDays(10), 0.5m)]));

        Evaluate(reference, [20m, 20m], "X.dividend_yield", "X.last_dividend").Should().OnlyContain(value => value == null);
        Evaluate(StrategyReferenceData.Empty, [20m], "X.trailing_dividend").Should().OnlyContain(value => value == null);
    }

    [Fact]
    public void DefinitionConstant_OverridesTheRecordedValue_WithAWarning()
    {
        var reference = Reference(new StrategyInstrumentReference(new Dictionary<string, double> { ["dividend_rate"] = 6d }));
        var definition = Definition("X.dividend_rate") with
        {
            Instruments = [new() { Alias = "X", Symbol = "XYZ", Constants = new Dictionary<string, double> { ["dividend_rate"] = 5.5 } }]
        };

        var strategy = new ComposedStrategy(definition, referenceData: reference);
        Drive(strategy, [20m]);

        strategy.Journal[^1].Series["s0"].Should().Be(5.5d);
        strategy.Diagnostics.Should().ContainSingle(d => d.Path == "instruments[0].constants.dividend_rate")
            .Which.Severity.Should().Be(StrategyDiagnosticSeverity.Warning);
    }

    [Fact]
    public void RecordedNameWithNothingOnRecord_ReadsAsMissingWithAWarning_WhileATypoIsAnError()
    {
        var diagnostics = StrategyDefinitionValidator.Validate(Definition("X.dividend_rate * 2", "X.days_to_call", "X.nonsense"));

        diagnostics.Where(d => d.Path.StartsWith("series")).Select(d => (d.Severity, d.Path, Explained: d.Message.Contains("comes from reference data")))
            .Should().Equal(
                (StrategyDiagnosticSeverity.Warning, "series[0].expression", true),
                (StrategyDiagnosticSeverity.Warning, "series[1].expression", true),
                (StrategyDiagnosticSeverity.Error, "series[2].expression", false));

        Evaluate(StrategyReferenceData.Empty, [20m], "coalesce(X.days_to_call, 100000)").Should().Equal(100000d);
    }

    [Fact]
    public void Catalog_ListsReferenceFields()
    {
        var catalog = StrategyBuilderCatalog.Describe();

        catalog.ReferenceFields.Select(f => f.Name).Should().Contain(["dividend_rate", "days_to_call", "tick_size", "is_investment_grade"]);
        catalog.Fields.Select(f => f.Name).Should().Contain(["dividend_yield", "trailing_dividend", "last_dividend", "days_since_ex_dividend"]);
    }

    // ------------------------------------------------------------------ //
    //  Reading the Security Master                                         //
    // ------------------------------------------------------------------ //

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolve_PreferredAccumulationOnlySuppliesAKnownBacktestOperand(bool? cumulative)
    {
        var master = new FakeSecurityMaster();
        master.WithPreferredTerms(master.Add("PCG-PA", classification: "Preferred"), 6m, cumulative: cumulative);
        var result = await new StrategyBuilderReferenceService(master).ResolveAsync(Definition(), new DateOnly(2017, 1, 1));
        var card = result.Instruments.Single();
        card.DividendCalculation.Should().Be("Fixed");
        card.DividendAccumulation.Should().Be(cumulative switch { true => "Cumulative", false => "NonCumulative", null => null });
        if (cumulative.HasValue)
            card.ReferenceConstants["is_cumulative"].Should().Be(cumulative.Value ? 1d : 0d);
        else
            card.ReferenceConstants.Should().NotContainKey("is_cumulative");
    }

    [Fact]
    public async Task Resolve_BuildsACardWithIdentityTermsAndConfirmedDistributions()
    {
        var master = new FakeSecurityMaster();
        var id = master.Add("PCG-PA", classification: "Preferred", issuer: "Pacific Gas and Electric", cusip: "694308206");
        master.WithPreferredTerms(id, dividendRate: 6m, callable: new DateOnly(2030, 1, 1))
            .WithTrading(id, tickSize: 0.01m, lotSize: 100m)
            .WithEconomicTerms(id, annualDividend: 1.50m, frequency: "Quarterly", rating: "BBB-", investmentGrade: true)
            .WithAction(id, CorporateActionEventTypes.Dividend, new DateOnly(2016, 2, 15), cashPerShare: 0.375m)
            .WithAction(id, CorporateActionEventTypes.Dividend, new DateOnly(2016, 5, 15), cashPerShare: 0.375m)
            .WithAction(id, CorporateActionEventTypes.Dividend, new DateOnly(2016, 8, 15), cashPerShare: 0.375m, state: CorporateActionLifecycleStates.Announced)
            .WithAction(id, CorporateActionEventTypes.Dividend, new DateOnly(2016, 11, 15), cashPerShare: 0.375m, state: CorporateActionLifecycleStates.Cancelled)
            .WithAction(id, CorporateActionEventTypes.StockSplit, new DateOnly(2016, 6, 1), splitRatio: 2m);

        var result = await new StrategyBuilderReferenceService(master).ResolveAsync(Definition(), new DateOnly(2017, 1, 1));

        result.SecurityMasterAvailable.Should().BeTrue();
        var card = result.Instruments.Should().ContainSingle().Subject;
        card.Should().BeEquivalentTo(new
        {
            Alias = "X",
            Symbol = "PCG-PA",
            Status = StrategyBuilderInstrumentStatus.Resolved,
            SecurityId = (Guid?)id,
            AssetClass = "Equity",
            Classification = "Preferred",
            Currency = "USD",
            Issuer = "Pacific Gas and Electric",
            Exchange = "NYSE",
            DividendType = "Cumulative",
            DividendFrequency = "Quarterly",
            CreditRating = "BBB-"
        });
        card.Identifiers.Should().Equal(new StrategyBuilderIdentifier("Ticker", "PCG-PA"), new StrategyBuilderIdentifier("Cusip", "694308206"));
        card.ReferenceConstants.Should().BeEquivalentTo(new Dictionary<string, double>
        {
            ["dividend_rate"] = 6,
            ["redemption_price"] = 25,
            ["liquidation_multiple"] = 1,
            ["is_cumulative"] = 1,
            ["tick_size"] = 0.01,
            ["lot_size"] = 100,
            ["annual_dividend"] = 1.5,
            ["is_investment_grade"] = 1
        });
        card.ReferenceDates.Should().Equal(new Dictionary<string, DateOnly> { ["call"] = new(2030, 1, 1) });
        card.Distributions.Select(d => d.ExDate).Should().Equal([new(2016, 2, 15), new(2016, 5, 15)],
            "announced and cancelled actions are not what the backtest engine applies");
        card.UnsupportedActions.Should().BeEmpty("a split is something the engine applies");
        result.Data.For("x").Constants["dividend_rate"].Should().Be(6d);
        result.Diagnostics.Should().ContainSingle(d => d.Path == "instruments" && d.Message.Contains("as they stand today"));
    }

    [Fact]
    public async Task Resolve_ReportsWhatWouldStopOrDistortARun()
    {
        var master = new FakeSecurityMaster();
        master.Add("OLD", status: SecurityStatusDto.Inactive);
        master.Add("EURO", currency: "EUR");
        master.Add("OPT", assetClass: "Option");
        master.WithAction(master.Add("SPIN"), CorporateActionEventTypes.SpinOff, new DateOnly(2016, 3, 1));
        var definition = new StrategyDefinition
        {
            Name = "Mixed",
            Instruments =
            [
                new() { Alias = "A", Symbol = "OLD" }, new() { Alias = "B", Symbol = "EURO" }, new() { Alias = "C", Symbol = "OPT" },
                new() { Alias = "D", Symbol = "SPIN" }, new() { Alias = "E", Symbol = "GHOST" }
            ]
        };

        var result = await new StrategyBuilderReferenceService(master).ResolveAsync(definition, new DateOnly(2017, 1, 1));

        result.Instruments.Select(card => card.Status).Should().Equal(
            StrategyBuilderInstrumentStatus.Inactive, StrategyBuilderInstrumentStatus.Resolved, StrategyBuilderInstrumentStatus.Resolved,
            StrategyBuilderInstrumentStatus.Resolved, StrategyBuilderInstrumentStatus.NotFound);
        result.Diagnostics.Select(d => (d.Severity, d.Path, Topic: Topic(d.Message))).Should().Equal(
            (StrategyDiagnosticSeverity.Warning, "instruments[0].symbol", "inactive"),
            (StrategyDiagnosticSeverity.Warning, "instruments[1].symbol", "currency"),
            (StrategyDiagnosticSeverity.Error, "instruments[2].symbol", "asset class"),
            (StrategyDiagnosticSeverity.Warning, "instruments[3].symbol", "action"),
            (StrategyDiagnosticSeverity.Warning, "instruments[4].symbol", "unknown"));

        var validation = StrategyBuilderValidation.Of(definition, result);
        validation.IsRunnable.Should().BeFalse("an option cannot be held by the engine");
        validation.Instruments.Should().HaveCount(5);
    }

    [Theory]
    [InlineData("Bond", "A coded strategy on the native engine can replay it.")]
    [InlineData("Option", "No other backtest can price it either.")]
    public async Task Resolve_AnInstrumentADefinitionCannotSize_SaysWhetherAnotherBacktestCan(string assetClass, string expected)
    {
        var master = new FakeSecurityMaster();
        master.Add("XYZ", assetClass: assetClass);

        var result = await new StrategyBuilderReferenceService(master).ResolveAsync(Definition("close"), new DateOnly(2017, 1, 1));

        result.Diagnostics.Should().ContainSingle(finding => finding.Severity == StrategyDiagnosticSeverity.Error)
            .Which.Message.Should().Contain($"recorded as {assetClass}").And.EndWith(expected);
    }

    [Fact]
    public async Task Resolve_WithoutASecurityMaster_DegradesToOneWarning()
    {
        foreach (var master in new ISecurityMasterQueryService?[] { null, new FakeSecurityMaster { IsAvailable = false } })
        {
            var service = new StrategyBuilderReferenceService(master);

            var result = await service.ResolveAsync(Definition(), new DateOnly(2017, 1, 1));

            service.IsAvailable.Should().BeFalse();
            result.SecurityMasterAvailable.Should().BeFalse();
            result.Instruments.Should().ContainSingle().Which.Status.Should().Be(StrategyBuilderInstrumentStatus.Unavailable);
            result.Diagnostics.Should().ContainSingle().Which.Severity.Should().Be(StrategyDiagnosticSeverity.Warning);
            StrategyBuilderValidation.Of(Definition(), result).IsRunnable.Should().BeTrue("a missing Security Master does not make a definition wrong");
        }
    }

    [Fact]
    public async Task RecordedDividendExample_BecomesTradableOnlyWhenBothLegsHaveHistory()
    {
        var definition = StrategyDefinitionExamples.PreferredPairRotationFromReferenceData();
        StrategyDefinitionValidator.IsRunnable(StrategyDefinitionValidator.Validate(definition)).Should().BeTrue();

        var master = new FakeSecurityMaster();
        var a = master.Add("PCG-PA", classification: "Preferred");
        var b = master.Add("PCG-PB", classification: "Preferred");
        master.WithPreferredTerms(a, 6m, callable: Start.AddDays(20)).WithPreferredTerms(b, 5.5m);
        foreach (var quarter in Enumerable.Range(0, 4))
        {
            master.WithAction(a, CorporateActionEventTypes.Dividend, Start.AddDays(-30 - 91 * quarter), cashPerShare: 0.375m)
                .WithAction(b, CorporateActionEventTypes.Dividend, Start.AddDays(-30 - 91 * quarter), cashPerShare: 0.34375m);
        }

        var reference = await new StrategyBuilderReferenceService(master).ResolveAsync(definition, Start.AddDays(120));
        var strategy = new ComposedStrategy(definition, referenceData: reference.Data);
        var context = new ScriptedBacktestContext(25_000m, "PCG-PA", "PCG-PB");
        var date = Start;
        for (var i = 0; i < 60; i++, date = date.AddDays(1))
        {
            context.CurrentDate = date;
            // Leg A falls on day 45, so its yield spikes and the rule wants to rotate into A.
            foreach (var (symbol, price) in new[] { ("PCG-PA", i == 45 ? 21m : 25m + 1.2m * (decimal)Math.Sin(i * 1.3)), ("PCG-PB", 23m) })
            {
                var close = Math.Round(price, 2);
                context.SetPrice(symbol, close);
                foreach (var fill in context.FillPending(symbol, close))
                    strategy.OnOrderFill(fill, context);
                strategy.OnBar(new HistoricalBar(symbol, date, close, close, close, close, 5_000, "test"), context);
            }

            strategy.OnDayEnd(date, context);
        }

        strategy.Journal[10].Series["spread"].Should().NotBeNull("yields come from the recorded dividends");
        strategy.Journal[45].Events.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ComposedStrategyEvent("into_a", ComposedStrategyAction.Blocked, "near_call"),
            "leg A's recorded call date has passed by then, so the rotation into it is held back");
    }

    // ------------------------------------------------------------------ //
    //  Plumbing                                                            //
    // ------------------------------------------------------------------ //

    private static string Topic(string message) =>
        message.Contains("inactive") ? "inactive"
        : message.Contains("trades in") ? "currency"
        : message.Contains("sizes orders as whole shares") ? "asset class"
        : message.Contains("cannot apply") ? "action"
        : message.Contains("not in the Security Master") ? "unknown"
        : message;

    private static StrategyReferenceData Reference(StrategyInstrumentReference reference) =>
        new(new Dictionary<string, StrategyInstrumentReference> { ["X"] = reference });

    private static StrategyDefinition Definition(params string[] expressions) => new()
    {
        Name = "Reference",
        Instruments = [new() { Alias = "X", Symbol = expressions.Length == 0 ? "PCG-PA" : "XYZ" }],
        Series = [.. expressions.Select((expression, i) => new SeriesDefinition { Name = $"s{i}", Expression = expression })]
    };

    private static double?[] Evaluate(StrategyReferenceData reference, decimal[] closes, params string[] expressions)
    {
        var strategy = new ComposedStrategy(Definition(expressions), referenceData: reference);
        Drive(strategy, closes);
        return [.. expressions.Select((_, i) => strategy.Journal[^1].Series[$"s{i}"])];
    }

    private static void Drive(ComposedStrategy strategy, decimal[] closes)
    {
        var context = new ScriptedBacktestContext(25_000m, "XYZ");
        var date = Start;
        foreach (var close in closes)
        {
            context.CurrentDate = date;
            context.SetPrice("XYZ", close);
            strategy.OnBar(new HistoricalBar("XYZ", date, close, close, close, close, 1_000, "test"), context);
            strategy.OnDayEnd(date, context);
            date = date.AddDays(1);
        }
    }
}
