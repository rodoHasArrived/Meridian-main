using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Margin;
using NSubstitute;

namespace Meridian.Ui.Tests.Services;

public sealed class MarginAnalysisWorkspacesTests
{
    [Fact]
    public void FinancingCostsRoute_SendsInclusiveIsoDates_OrNoQueryForTheServerDefault()
    {
        WorkstationMarginControlApiClient.FinancingCostsRoute(null, null)
            .Should().Be(UiApiRoutes.ReconciliationFinancingCosts);
        WorkstationMarginControlApiClient.FinancingCostsRoute(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30))
            .Should().Be(UiApiRoutes.ReconciliationFinancingCosts + "?from=2026-11-01&to=2026-11-30");
    }

    [Fact]
    public async Task FinancingCosts_KeepUnreportedChargesDistinctFromZero_AndNeverCombineCurrencies()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.GetFinancingCostsAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<FinancingCostCenterDto>.Ok(new FinancingCostCenterDto(
                GeneratedAtUtc: DateTimeOffset.UnixEpoch,
                FromDate: new DateOnly(2026, 11, 1),
                ToDate: new DateOnly(2026, 11, 30),
                Accounts:
                [
                    new FinancingCostAccountDto(
                        ProviderId: "ib-flex",
                        AccountId: "U1",
                        Currencies:
                        [
                            new FinancingCostCurrencyDto("USD", MarginInterest: -125.004m, BorrowFees: null, CreditInterest: 0m,
                                ChargedNet: -125.004m, ChargedEventCount: 3, FirstEventDate: new DateOnly(2026, 11, 3), LastEventDate: new DateOnly(2026, 11, 28)),
                            new FinancingCostCurrencyDto("EUR", MarginInterest: -10m, ChargedNet: -10m, ChargedEventCount: 1, AccruedEventCount: 2,
                                FirstEventDate: new DateOnly(2026, 11, 5), LastEventDate: new DateOnly(2026, 11, 5))
                        ],
                        BorrowPositions: [],
                        EvidencePaths: [],
                        Notes: ["Margin loan reported on the latest statement only."],
                        BorrowFeeChecks: [new FinancingBorrowFeeCheckDto("GME", "USD", "Matched", ReportedDailyCost: 2m, LatestDailyFee: 2.01m,
                            LatestFeeDate: new DateOnly(2026, 11, 28), Variance: 0.01m)])
                ],
                CurrencyTotals: [new FinancingCostCurrencyTotalDto("USD", 1, -125.004m, null, 0m, null, -125.004m), new FinancingCostCurrencyTotalDto("EUR", 1, -10m, ChargedNet: -10m)],
                AccountCount: 1,
                EvidenceFileCount: 2,
                DuplicateEventsSuppressed: 1,
                AuthorityNote: "Provider-reported charges only.",
                NextAction: "Import statements.")));
        var workspace = new MarginFinancingCostWorkspace(client);

        await workspace.LoadAsync("2026-11-01", "2026-11-30");

        workspace.State.Should().Be(MarginPanelState.Ready);
        var usd = workspace.Rows.Single(row => row.Currency == "USD");
        usd.MarginInterestText.Should().Be("USD -125.004");
        usd.BorrowFeesText.Should().Be(MarginControlWorkspace.NotReported, "an unreported fee is not a zero fee");
        usd.CreditInterestText.Should().Be("USD 0.00");
        usd.PeriodText.Should().Be("2026-11-03 to 2026-11-28");
        workspace.Rows.Single(row => row.Currency == "EUR").EventCountText.Should().Be("1 charged, 2 accrued");
        workspace.CurrencyTotals.Select(row => row.Currency).Should().Equal("USD", "EUR");
        workspace.BorrowFeeChecks.Single().LatestFeeText.Should().Be("USD 2.01 on 2026-11-28");
        workspace.Notes.Single().Should().Be("ib-flex · U1: Margin loan reported on the latest statement only.");
        workspace.StatusMessage.Should().Contain("2026-11-01 to 2026-11-30").And.Contain("1 duplicate event(s) counted once");
    }

    [Theory]
    [InlineData("2026-13-01", "")]
    [InlineData("11/01/2026", "")]
    [InlineData("2026-11-30", "2026-11-01")]
    public async Task FinancingCosts_InvalidRange_IsRejectedWithoutARequest(string from, string to)
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        var workspace = new MarginFinancingCostWorkspace(client);

        await workspace.LoadAsync(from, to);

        workspace.State.Should().Be(MarginPanelState.Invalid);
        await client.DidNotReceive().GetFinancingCostsAsync(Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void StressRequest_KeepsBlankRatesUnset_AndIsNeverRetained()
    {
        var (request, errors) = MarginStressWorkspace.BuildRequest("Equity -20%", "-20", "", " ", "30");

        errors.Should().BeEmpty();
        request!.Retain.Should().BeFalse("a desktop run writes no evidence");
        var scenario = request.Scenarios.Single();
        scenario.EquityPriceChangePercent.Should().Be(-20m);
        scenario.BaseFinancingRatePercent.Should().BeNull("a blank rate is not a zero rate");
        scenario.StressedFinancingRatePercent.Should().BeNull();
        scenario.HorizonDays.Should().Be(30);
    }

    [Theory]
    [InlineData("", "-20", "30", "needs a name")]
    [InlineData("Crash", "-100", "30", "cannot fall 100%")]
    [InlineData("Crash", "", "30", "price change is required")]
    [InlineData("Crash", "-20", "2.5", "whole number")]
    [InlineData("Crash", "minus twenty", "30", "must be a number")]
    public void StressRequest_InvalidScenario_ExplainsTheProblem(string name, string price, string horizon, string expected)
    {
        var (request, errors) = MarginStressWorkspace.BuildRequest(name, price, null, null, horizon);

        request.Should().BeNull();
        errors.Should().Contain(error => error.Contains(expected));
    }

    [Fact]
    public async Task StressRun_ShowsModelOutputWithUnknownsStated()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.RunStressAsync(Arg.Is<MarginStressRunRequestDto>(request => !request.Retain), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<MarginStressRunDto>.Ok(new MarginStressRunDto(
                RunId: "run-1",
                ModelVersion: "2",
                Retained: false,
                Baselines: [],
                Scenarios:
                [
                    new MarginStressScenarioResultDto(
                        new MarginStressScenarioDto("Equity -20%", -20m),
                        [
                            new MarginStressAccountResultDto("ib-flex", "U1", "USD", "Complete", 50_000m, 40_000m, -10_000m, -20m,
                                StressedModeledHeadroom: -500m, ModeledBreach: true, ReverseStressStatus: "BreachOnUniformFall",
                                UniformPriceChangeToZeroHeadroomPercent: -18.5m, NotModeledMarketValue: 0m, NotModeledPositionCount: 0,
                                Positions: [], Warnings: []),
                            new MarginStressAccountResultDto("alpaca", "A1", "USD", "Partial", 1_000m, 1_000m, 0m, 0m,
                                ModeledBreach: null, ReverseStressStatus: "NotModeled", NotModeledMarketValue: 250m, NotModeledPositionCount: 1,
                                Positions: [], Warnings: ["One option position is not revalued."])
                        ],
                        [])
                ],
                Methodology: [],
                Limitations: ["Model output, not a broker requirement."],
                AuthorityNote: "Hypothetical only.")));
        var workspace = new MarginStressWorkspace(client);

        await workspace.RunAsync("Equity -20%", "-20", null, null, "30");

        workspace.State.Should().Be(MarginPanelState.Ready);
        var breach = workspace.Results.Single(row => row.Account == "ib-flex · U1");
        breach.BreachText.Should().Be("Modeled breach");
        breach.StressedHeadroomText.Should().Be("USD -500.00");
        breach.EquityChangeText.Should().Be("USD -10,000.00 (-20%)");
        breach.MoveToZeroHeadroomText.Should().Be("-18.5%");
        var partial = workspace.Results.Single(row => row.Account == "alpaca · A1");
        partial.BreachText.Should().Be("Not modeled", "an unmodeled account is not reported as safe");
        partial.StressedHeadroomText.Should().Be(MarginControlWorkspace.NotComparable);
        partial.NotModeledText.Should().Be("1 position(s), USD 250.00");
        workspace.Limitations.Should().ContainSingle();
        workspace.StatusMessage.Should().Contain("1 modeled breach(es)").And.EndWith("Not retained.");
    }

    [Fact]
    public async Task StressRun_InvalidScenarioOrServerRejection_ClearsPreviousResults()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.RunStressAsync(Arg.Any<MarginStressRunRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<MarginStressRunDto>.Fail(
                """{"errors":{"scenarios":["A scenario stressed financing rate needs a base rate."]}}""", 400));
        var workspace = new MarginStressWorkspace(client);

        await workspace.RunAsync("Rates", "-5", null, "9", "30");

        workspace.State.Should().Be(MarginPanelState.Invalid);
        workspace.StatusMessage.Should().Be("The server rejected the request: A scenario stressed financing rate needs a base rate.");
        workspace.Results.Should().BeEmpty();
    }

    [Fact]
    public void BorrowSummary_NeverTotalsMixedCurrencies_OrShowsAnUnreportedCostAsZero()
    {
        var mixed = MarginControlWorkspace.ToBorrow(new MarginBorrowFinancingDto(
            Currency: MarginPositionCurrencies.Mixed, BorrowPositionCount: 2, ReportedDailyBorrowCost: 5m,
            ShortSymbolsWithoutBorrow: ["XYZ"], RecallsAndUnavailable:
            [
                new MarginBorrowRecallDto("GME", -50m, "Recalled", new DateOnly(2026, 12, 15), "Due"),
                new MarginBorrowRecallDto("AMC", -10m, "LocateRequired", null, "Unavailable")
            ],
            ProviderReportsBorrows: true));
        var partial = MarginControlWorkspace.ToBorrow(new MarginBorrowFinancingDto(
            Currency: "USD", BorrowPositionCount: 2, ReportedDailyBorrowCost: null, ReportedBorrowCollateral: 5_250m,
            UnpricedBorrowCount: 1, ShortSymbolsWithoutBorrow: [], RecallsAndUnavailable: [], ProviderReportsBorrows: true));
        var absent = MarginControlWorkspace.ToBorrow(new MarginBorrowFinancingDto(
            ShortSymbolsWithoutBorrow: ["GME"], RecallsAndUnavailable: [], ProviderReportsBorrows: false));

        mixed.DailyCostText.Should().Be("Mixed currencies (not totalled)");
        mixed.ShortsWithoutBorrowText.Should().Be("XYZ");
        mixed.Recalls.Select(recall => recall.Label).Should().Equal("Recall due", "Borrow unavailable");
        mixed.Recalls[1].RecallDateText.Should().Be(MarginControlWorkspace.NotReported);
        partial.DailyCostText.Should().Be("Not fully reported");
        partial.CollateralText.Should().Be("USD 5,250.00");
        partial.BorrowRowsText.Should().Be("2 (1 without a reported cost)");
        absent.DailyCostText.Should().Be("Not in evidence");
        absent.BorrowRowsText.Should().Be("Not in evidence");
    }
}
