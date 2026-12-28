using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>Cash retained across brokerage sync windows must never be netted across currencies.</summary>
public sealed partial class BrokeragePortfolioSyncServiceTests
{
    private static readonly DateTimeOffset CashClose = new(2026, 7, 31, 20, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset CashEnd = new(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task Scenario_OffsettingUsdAndCadFlows_PreserveNativeCurrencyAndBlockBothReturns()
        => WithCashHistoryAsync([
            new("dep", "DEPOSIT", 100m, " usd ", CashClose.AddDays(-1)),
            new("out", "WITHDRAWAL", -100m, "CAD", CashClose)
        ], async (service, id, _, ct) =>
        {
            var flow = await service.GetCashFlowAsync(id, null, null, ct);
            flow.CurrencyTotals.Should().Equal(
                new BrokerageCashFlowCurrencyTotalDto("CAD", 0m, 100m, -100m, 1, -100m, 0m, 0m),
                new BrokerageCashFlowCurrencyTotalDto("USD", 100m, 0m, 100m, 1, 100m, 0m, 0m));
            flow.TotalInflows.Should().BeNull();
            flow.TotalOutflows.Should().BeNull();
            flow.NetCashFlow.Should().BeNull();
            flow.Currency.Should().BeNull();
            flow.Entries.Single(row => row.TransactionId == "dep").Currency.Should().Be(" usd ");
            flow.Warnings.Should().Contain(message => message.Contains("multiple currencies"));

            // An account's reporting currency does not change the units of its transactions.
            var cad = await service.GetCashFlowAsync(id, new DateOnly(2026, 7, 31), new DateOnly(2026, 7, 31), ct);
            cad.Currency.Should().Be("CAD");
            cad.NetCashFlow.Should().Be(-100m);
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            AssertPerformanceUnavailable(performance);
            performance.Warnings.Should().Contain(message => message.Contains("currency"));
        });

    [Theory]
    [InlineData("")]
    [InlineData("XXX")]
    [InlineData("???")]
    public Task Scenario_UnrecognizedActivityCurrency_KeepEvidenceAndDistinguishZeroFromUnknown(string currency)
        => WithCashHistoryAsync([
            new("unknown", "DIV", 0.03m, currency, CashClose),
            new("paid", "DIV", 1.25m, "USD", CashClose.AddDays(-1)),
            new("fee", "FEE", -1.25m, "USD", CashClose.AddDays(-1))
        ], async (service, id, _, ct) =>
        {
            var flow = await service.GetCashFlowAsync(id, null, null, ct);
            flow.TransactionCount.Should().Be(3);
            flow.Entries.Should().ContainSingle(row => row.TransactionId == "unknown" && row.Amount == 0.03m);
            flow.CurrencyTotals.Should().ContainSingle().Which.NetCashFlow.Should().Be(0m);
            flow.NetCashFlow.Should().BeNull();
            flow.Warnings.Should().Contain(message => message.Contains("unrecognized currency"));
            var known = await service.GetCashFlowAsync(id, null, new DateOnly(2026, 7, 30), ct);
            known.Currency.Should().Be("USD");
            known.NetCashFlow.Should().Be(0m);
            var empty = await service.GetCashFlowAsync(id, null, new DateOnly(2026, 7, 29), ct);
            empty.Currency.Should().BeNull();
            empty.NetCashFlow.Should().BeNull();
            AssertPerformanceUnavailable(await service.GetPerformanceAsync(id, null, null, ct));
        });

    [Fact]
    public Task Scenario_PenceDividend_IsNeverAddedToPounds()
        => WithCashHistoryAsync([
            new("pence", "DIV", 250m, "GBp", CashClose),
            new("pounds", "DIV", 250m, "GBP", CashClose.AddDays(-1)),
            new("cents", "DIV", 250m, "ZAr", CashClose.AddDays(-1))
        ], async (service, id, _, ct) =>
        {
            var flow = await service.GetCashFlowAsync(id, null, null, ct);
            flow.CurrencyTotals.Select(total => (total.Currency, total.NetCashFlow)).Should().Equal(("GBP", 250m), ("GBX", 250m));
            flow.NetCashFlow.Should().BeNull();
            flow.Warnings.Should().Contain(message => message.Contains("unrecognized currency"), "South African cents have no accepted code");
        });

    [Fact]
    public Task Scenario_IncrementalSync_RecoversPriorPostingsOnceAndSeparatesIncomeFromCapital()
        => WithCashHistoryAsync([
            new("old", "DEPOSIT", 50_000m, "USD", CashClose.AddDays(-20)),
            new("funding", "ACH_IN", 100m, "USD", CashClose.AddDays(-1), Description: "Dividend account funding"),
            new("charge", "FEE", -0.25m, "USD", CashClose.AddDays(-1))
        ], async (service, id, activity, ct) =>
        {
            activity.Window = new(CashEnd.AddDays(-1), CashEnd);
            activity.Rows =
            [
                new("income", "DIV", 1.123456789012345678m, "USD", CashClose),
                new("other", "UNKNOWN", -0.50m, "USD", CashClose)
            ];
            await service.RunSyncAsync(id, ct: ct);
            var flow = await service.GetCashFlowAsync(id, new DateOnly(2026, 7, 29), null, ct);
            flow.TransactionCount.Should().Be(4);
            flow.Entries.Single(e => e.TransactionId == "other").CategoryInferredFromText.Should().BeTrue();
            flow.CurrencyTotals.Should().Equal(new BrokerageCashFlowCurrencyTotalDto(
                "USD", 101.123456789012345678m, 0.75m, 100.373456789012345678m, 4, 100m, 0.873456789012345678m, -0.5m));
            var json = JsonSerializer.SerializeToElement(flow, JsonSerializerOptions.Web);
            var row = json.GetProperty("currencyTotals")[0];
            row.GetProperty("transactionCount").GetInt32().Should().Be(4);
            row.GetProperty("netCashFlow").GetString().Should().Be("100.373456789012345678");
            json.GetProperty("netCashFlow").GetDecimal().Should().Be(100.373456789012345678m);

            // The old deposit predates the opening valuation. The legacy all-cash adjustment
            // subtracts 100.373456789012345678 USD from the 5,000 USD equity change.
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            performance.Currency.Should().Be("USD");
            performance.NetCashFlow.Should().Be(100.373456789012345678m);
            performance.CashAdjustedReturnExact.Should().Be("4899.626543210987654322");
            performance.ReturnFigures.Should().HaveCount(2).And.OnlyContain(
                figure => figure.Status == "ReviewRequired" && figure.Value == null);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Scenario_TypedDepositWithDividendInDescription_RequiresMatchingEvidence(bool conflict)
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            activity.Rows = [new("cash", "CSD", 5_000m, "USD", CashClose, Description: "Dividend account funding")];
            activity.Events =
            [
                new("cash", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                    CashClose, conflict ? "CAD" : "USD", 5_000m)
            ];
            await service.RunSyncAsync(id, ct: ct);
            activity.Rows = [];
            activity.Events = [];
            activity.Window = null;
            await service.RunSyncAsync(id, ct: ct);

            var flow = await service.GetCashFlowAsync(id, null, null, ct);
            flow.NetCashFlow.Should().Be(5_000m, "the typed activity enriches the original cash row exactly once");
            flow.Entries.Should().ContainSingle().Which.Category.Should().Be(conflict ? "Other" : "Deposit");
            flow.Entries.Single().CategoryInferredFromText.Should().BeFalse();
            flow.CurrencyTotals.Should().ContainSingle().Which.ExternalCapital.Should().Be(conflict ? 0m : 5_000m);
            var performance = await service.GetPerformanceAsync(id, null, null, ct);
            var twr = performance.ReturnFigures.Should().ContainSingle(row => row.Convention == "TimeWeighted").Which;
            if (conflict)
            {
                twr.Status.Should().Be("ReviewRequired");
                twr.Value.Should().BeNull();
            }
            else
            {
                twr.Value.Should().Be(0m, "the full change from USD 120,000 to USD 125,000 is external capital");
            }
        });

    [Fact]
    public Task Scenario_TruncatedActivity_ShowsObservedRowsWithoutPublishingCompleteTotals()
        => WithCashHistoryAsync([new("deposit", "DEPOSIT", 10m, "USD", CashClose)],
            async (service, id, activity, ct) =>
            {
                activity.Complete = false;
                await service.RunSyncAsync(id, ct: ct);
                var flow = await service.GetCashFlowAsync(id, null, null, ct);
                flow.CurrencyTotals.Should().ContainSingle().Which.NetCashFlow.Should().Be(10m);
                flow.NetCashFlow.Should().BeNull();
                flow.Warnings.Should().Contain(message => message.Contains("incomplete"));
                AssertPerformanceUnavailable(await service.GetPerformanceAsync(id, null, null, ct));

                activity.Complete = true;
                await service.RunSyncAsync(id, ct: ct);
                (await service.GetCashFlowAsync(id, null, null, ct)).NetCashFlow.Should().Be(10m);
                (await service.GetPerformanceAsync(id, null, null, ct)).CashAdjustedReturn.Should().Be(4990m);
            });

    [Fact]
    public Task Scenario_CancelledRead_DoesNotCalculateFromPartialHistory()
        => WithCashHistoryAsync([], async (service, id, _, _) =>
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await FluentActions.Invoking(() => service.GetCashFlowAsync(id, null, null, cancelled.Token))
                .Should().ThrowAsync<OperationCanceledException>();
            await FluentActions.Invoking(() => service.GetPerformanceAsync(id, null, null, cancelled.Token))
                .Should().ThrowAsync<OperationCanceledException>();
        });

    [Fact]
    public Task Coverage_GapSurvivesRestartAndOnlyTheMissingReadUnlocksPerformance()
        => WithCashHistoryAsync([new("opening", "DEPOSIT", 100m, "USD", CashEnd.AddDays(-3))],
            async (service, id, activity, ct) =>
            {
                activity.Window = new(CashEnd.AddDays(-1), CashEnd);
                activity.Rows = [new("interest", "INT", 0.25m, "USD", CashEnd.AddTicks(-1))];
                await service.RunSyncAsync(id, ct: ct);

                var restarted = new BrokeragePortfolioSyncService(
                    new BrokeragePortfolioSyncOptions(activity.Root, TimeSpan.FromHours(1), activity.ProviderId),
                    [], [new FixedPortfolioAdapter(activity.ProviderId, CashClose)], [activity], activity.Services,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance);
                var july29 = new DateOnly(2026, 7, 29);
                var july31 = new DateOnly(2026, 7, 31);
                var cash = await restarted.GetCashFlowAsync(id, july29, july31, ct);
                cash.Coverage!.Status.Should().Be("Gaps");
                cash.Coverage.CoveredIntervals.Should().Equal(
                    new BrokerageActivityIntervalDto(CashEnd.AddDays(-3), CashEnd.AddDays(-2)),
                    new BrokerageActivityIntervalDto(CashEnd.AddDays(-1), CashEnd));
                cash.Coverage.MissingIntervals.Should().Equal(
                    new BrokerageActivityIntervalDto(CashEnd.AddDays(-2), CashEnd.AddDays(-1)));
                cash.NetCashFlow.Should().BeNull();
                cash.CurrencyTotals.Should().ContainSingle().Which.NetCashFlow.Should().Be(100.25m);
                var blocked = await restarted.GetPerformanceAsync(id, null, null, ct);
                blocked.Coverage.Should().BeEquivalentTo(cash.Coverage);
                AssertPerformanceUnavailable(blocked);

                // A complete empty fetch proves an interval; a watermark or missing page does not.
                activity.Rows = [];
                activity.Window = new(CashEnd.AddDays(-2), CashEnd.AddDays(-1));
                await restarted.RunSyncAsync(id, ct: ct);
                await restarted.RunSyncAsync(id, ct: ct);
                var performance = await restarted.GetPerformanceAsync(id, july29, july31, ct);
                performance.Coverage!.Status.Should().Be("Covered");
                performance.Coverage.CoveredIntervals.Should().Equal(
                    new BrokerageActivityIntervalDto(CashEnd.AddDays(-3), CashEnd));
                performance.Coverage.MissingIntervals.Should().BeEmpty();
                performance.NetCashFlow.Should().Be(100.25m);
                performance.CashAdjustedReturn.Should().Be(4899.75m);
                performance.Warnings.Should().Contain(message => message.Contains("creation time"));
                var open = await restarted.GetCashFlowAsync(id, null, null, ct);
                open.TransactionCount.Should().Be(2);
                open.Coverage!.Status.Should().Be("NoWindow");
                var tooWide = await restarted.GetPerformanceAsync(id, july29.AddDays(-1), july31, ct);
                AssertPerformanceUnavailable(tooWide);
                tooWide.Warnings.Should().Contain(message => message.Contains("endpoints"));
            }, activity => activity.Window = new(CashEnd.AddDays(-3), CashEnd.AddDays(-2)));

    /// <summary>
    /// Withdrawals and transfers are external capital, not investment results. Each movement
    /// exactly explains the equity change from USD 120,000, so every return must be zero; a typed
    /// row whose amount disagrees with its cash row cannot be classified and blocks the figures.
    /// </summary>
    [Theory]
    [InlineData("CSW", BrokerageActivitySubtype.CashWithdrawal, -5_000, 115_000, "Withdrawal", false)]
    [InlineData("TRANS", BrokerageActivitySubtype.CashTransfer, 5_000, 125_000, "Transfer", false)]
    [InlineData("ACATC", BrokerageActivitySubtype.AcatsCash, -5_000, 115_000, "Transfer", false)]
    [InlineData("CSW", BrokerageActivitySubtype.CashWithdrawal, -5_000, 115_000, "Other", true)]
    [InlineData("TRANS", BrokerageActivitySubtype.CashTransfer, 5_000, 125_000, "Other", true)]
    [InlineData("ACATC", BrokerageActivitySubtype.AcatsCash, -5_000, 115_000, "Other", true)]
    public Task TypedExternalCashMovement_IsExcludedFromInvestmentPerformance_AfterReplay(
        string code, BrokerageActivitySubtype subtype, int amount, int closingEquity, string category, bool mismatched)
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            var typedCategory = subtype == BrokerageActivitySubtype.CashWithdrawal
                ? BrokerageActivityCategory.Cash : BrokerageActivityCategory.Transfer;
            activity.Rows = [new("move", code, amount, "USD", CashClose)];
            activity.Events = [new("move", code, typedCategory, subtype, CashClose, "USD", mismatched ? amount + 0.01m : amount)];
            await service.RunSyncAsync(id, ct: ct);
            // The provider replays the same identifiers; the retained history must not double them.
            await service.RunSyncAsync(id, ct: ct);
            var restarted = new BrokeragePortfolioSyncService(
                new BrokeragePortfolioSyncOptions(activity.Root, TimeSpan.FromHours(1), activity.ProviderId),
                [], [new FixedPortfolioAdapter(activity.ProviderId, CashClose, equity: closingEquity)], [activity], activity.Services,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokeragePortfolioSyncService>.Instance);

            var flow = await restarted.GetCashFlowAsync(id, null, null, ct);
            flow.Entries.Should().ContainSingle().Which.Category.Should().Be(category);
            var total = flow.CurrencyTotals.Should().ContainSingle().Which;
            total.NetCashFlow.Should().Be(amount);
            var performance = await restarted.GetPerformanceAsync(id, null, null, ct);
            performance.Coverage!.Status.Should().Be("Covered");
            var twr = performance.ReturnFigures.Should().ContainSingle(row => row.Convention == "TimeWeighted").Which;
            if (mismatched)
            {
                total.ExternalCapital.Should().Be(0m);
                total.Unclassified.Should().Be(amount);
                performance.ReturnFigures.Should().OnlyContain(figure => figure.Status == "ReviewRequired" && figure.Value == null);
            }
            else
            {
                total.ExternalCapital.Should().Be(amount);
                total.OtherActivity.Should().Be(0m);
                total.Unclassified.Should().Be(0m);
                performance.CashAdjustedReturn.Should().Be(0m);
                twr.Status.Should().Be("Reported");
                twr.Value.Should().Be(0m, $"the change from USD 120,000 to USD {closingEquity:N0} is external capital");
            }
        }, closingEquity: closingEquity);

    [Theory]
    [InlineData(null, "Unverified")]
    [InlineData(false, "Unsupported")]
    [InlineData(true, "Unverified")]
    public Task Coverage_CompleteEmptyPageWithoutAnAttestedWindow_CannotProveZeroCash(bool? capable, string expected)
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            var result = await service.GetPerformanceAsync(id, null, null, ct);
            result.Coverage!.Status.Should().Be(expected);
            result.Coverage.CoveredIntervals.Should().BeEmpty();
            result.Coverage.MissingIntervals.Should().Equal(new BrokerageActivityIntervalDto(CashEnd.AddDays(-3), CashEnd));
            AssertPerformanceUnavailable(result);
        }, activity =>
        {
            activity.Window = null;
            activity.CashSupported = capable;
        });

    [Fact]
    public Task Coverage_ClipsSubdayReadsAndDoesNotRoundUpTheClosingDay()
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            var result = await service.GetPerformanceAsync(id, null, null, ct);
            AssertPerformanceUnavailable(result);
            result.Coverage!.MissingIntervals.Should().Equal(
                new BrokerageActivityIntervalDto(CashEnd.AddDays(-3), CashEnd.AddDays(-3).AddTicks(1)),
                new BrokerageActivityIntervalDto(CashEnd.AddTicks(-1), CashEnd));
            var middle = await service.GetCashFlowAsync(id, new DateOnly(2026, 7, 30), new DateOnly(2026, 7, 30), ct);
            middle.Coverage!.Status.Should().Be("Covered");
            middle.Coverage.CoveredIntervals.Should().Equal(new BrokerageActivityIntervalDto(CashEnd.AddDays(-2), CashEnd.AddDays(-1)));
            middle.TransactionCount.Should().Be(0);
            middle.Currency.Should().BeNull("there is no evidence of a transaction currency");
        }, activity => activity.Window = new(CashEnd.AddDays(-3).AddTicks(1), CashEnd.AddTicks(-1)));

    [Theory]
    [InlineData("rows")]
    [InlineData("intervals")]
    [InlineData("malformed")]
    public Task Coverage_DamagedHistory_DoesNotCertifyOrDisplayUntrustedCash(string damage)
        => WithCashHistoryAsync([new("trusted", "DEPOSIT", 5m, "USD", CashClose)], async (service, id, activity, ct) =>
        {
            var path = Path.Combine(activity.Root, "activity-history", $"{id:N}.json");
            var original = await File.ReadAllTextAsync(path, ct);
            var history = System.Text.Json.Nodes.JsonNode.Parse(original)!;
            if (damage == "rows")
                history["cashTransactions"]![0]!["amount"] = 999m;
            else if (damage == "malformed")
                history["cashTransactions"]![0] = null;
            else
                history["coveredIntervals"]![0]!["fromInclusive"] = CashEnd.AddYears(-5);
            await File.WriteAllTextAsync(path, history.ToJsonString(), ct);
            var cash = await service.GetCashFlowAsync(id, null, null, ct);
            cash.Coverage!.Status.Should().Be("Incomplete");
            cash.NetCashFlow.Should().BeNull();
            cash.Entries.Should().ContainSingle().Which.Amount.Should().Be(5m);
            AssertPerformanceUnavailable(await service.GetPerformanceAsync(id, null, null, ct));
            await File.WriteAllTextAsync(path, original, ct);
            (await service.GetPerformanceAsync(id, null, null, ct)).CashAdjustedReturn.Should().Be(4995m);
        });

    [Fact]
    public Task Coverage_SeveralValuationsOnOneDay_RequireAnUnambiguousDailySeries()
        => WithCashHistoryAsync([], async (service, id, activity, ct) =>
        {
            var before = await service.GetPerformanceAsync(id, null, null, ct);
            before.NetCashFlow.Should().Be(0m);
            before.CashAdjustedReturn.Should().Be(5000m);
            var accounts = activity.Services.GetRequiredService<IFundAccountService>();
            await accounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                id, new DateOnly(2026, 7, 31), "USD", 130_000m, "manual-close"), ct);
            var repeated = await service.GetPerformanceAsync(id, null, null, ct);
            AssertPerformanceUnavailable(repeated);
            repeated.Warnings.Should().Contain(message => message.Contains("Multiple valuations"));
        });

    [Fact]
    public Task Performance_NegativeOpeningEquity_ReportsTheGainWithoutAPercentage()
        => WithCashHistoryAsync([], async (service, id, _, ct) =>
        {
            // 120,000 cash less 130,000 of short securities is -10,000; closing equity is 125,000.
            var result = await service.GetPerformanceAsync(id, null, null, ct);
            result.BeginningEquity.Should().Be(-10_000m);
            result.CashAdjustedReturn.Should().Be(135_000m);
            result.CashAdjustedReturnPercent.Should().BeNull("135,000 / -10,000 would show a gain as -1,350%");
        }, openingSecurities: -130_000m);

    private static void AssertPerformanceUnavailable(BrokeragePortfolioPerformanceDto performance)
    {
        performance.HasSufficientHistory.Should().BeFalse();
        performance.Points.Should().BeEmpty();
        performance.BeginningEquity.Should().BeNull();
        performance.EndingEquity.Should().BeNull();
        performance.NetCashFlow.Should().BeNull();
        performance.CashAdjustedReturn.Should().BeNull();
        performance.CashAdjustedReturnPercent.Should().BeNull();
        performance.ReturnFigures.Should().BeEmpty();
    }

    private static async Task WithCashHistoryAsync(
        IReadOnlyList<BrokerageCashTransactionDto> rows,
        Func<BrokeragePortfolioSyncService, Guid, CashWindowAdapter, CancellationToken, Task> verify,
        Action<CashWindowAdapter>? arrange = null,
        decimal closingEquity = 125_000m,
        decimal? openingSecurities = null)
    {
        var root = CreateTempRoot();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            var activity = new CashWindowAdapter { Rows = rows };
            arrange?.Invoke(activity);
            var time = new FixedTimeProvider(CashEnd.AddMinutes(-1));
            var (service, services) = CreateService(root, new FixedPortfolioAdapter("alpaca", CashClose, equity: closingEquity),
                activity, includeSecurityLookup: true, timeProvider: time);
            await using var provider = services;
            var accounts = provider.GetRequiredService<IFundAccountService>();
            var id = Guid.NewGuid();
            await accounts.CreateAccountAsync(new CreateAccountRequest(id, AccountTypeDto.Brokerage,
                "SYNTH-CASH", "Synthetic cash", "USD", CashClose.AddDays(-30), "tests"), ct);
            await service.LinkAccountAsync(id, new BrokerageAccountLinkRequestDto("alpaca", "SYNTH-CASH"), ct);
            await accounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                id, new DateOnly(2026, 7, 29), "USD", 120_000m, "manual-opening-balance",
                SecuritiesMarketValue: openingSecurities), ct);
            await service.RunSyncAsync(id, ct: ct);
            time.UtcNow = CashEnd.AddSeconds(-1);
            activity.Root = root;
            activity.Services = provider;
            await verify(service, id, activity, ct);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class CashWindowAdapter(string providerId = "alpaca") : IBrokerageActivitySync
    {
        public string ProviderId => providerId;
        public string Root { get; set; } = string.Empty;
        public IServiceProvider Services { get; set; } = null!;
        public BrokerageActivityCoverageDto? Window { get; set; } = new(CashEnd.AddDays(-30), CashEnd);
        public DateTimeOffset RetrievedAt { get; set; } = CashEnd;
        public bool? CashSupported { get; set; } = true;
        public IReadOnlyList<BrokerageCashTransactionDto> Rows { get; set; } = [];
        public IReadOnlyList<BrokerageFillSnapshotDto> Fills { get; set; } = [];
        public IReadOnlyList<BrokerageActivityEventDto>? Events { get; set; } = [];
        public bool Complete { get; set; } = true;

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BrokerageActivitySnapshotDto(
                ProviderId, externalAccountId, RetrievedAt, [], Fills, Rows, Activities: Events,
                Cursor: new BrokerageActivityCursorDto(null, null, 1, Rows.Count, Complete))
            { CashTransactionsSupported = CashSupported, Coverage = Window });
        }
    }
}
