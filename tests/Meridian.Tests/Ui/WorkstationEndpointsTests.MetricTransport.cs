using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage.Operations;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData("/api/workstation/strategy")]
    [InlineData("/api/workstation/research")]
    public async Task StrategyWorkspace_EmptyHistoryHasNoObservationsOrComparisonDeltas(string route)
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        using var client = app.GetTestClient();
        using var payload = await ReadJsonAsync(client, route);

        payload.RootElement.GetProperty("runs").GetArrayLength().Should().Be(0);
        payload.RootElement.GetProperty("plotTool").ValueKind.Should().Be(JsonValueKind.Null);
        foreach (var metric in payload.RootElement.GetProperty("metrics").EnumerateArray())
        {
            metric.GetProperty("value").GetString().Should().Be("0");
            metric.GetProperty("delta").GetString().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Portfolio_TradesOnlyAccessShowsLinksWithoutStrategyResults()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
        await app.Services.GetRequiredService<IStrategyRepository>().RecordRunAsync(BuildWinningMetricTransportRun("visible-link"));
        using var client = app.GetTestClient();
        using var payload = await ReadJsonAsync(client, "/api/workstation/portfolio");
        var run = payload.RootElement.GetProperty("runs")[0];
        run.GetProperty("runId").GetString().Should().Be("visible-link");
        run.GetProperty("pnl").GetString().Should().Be("Unavailable");
        run.GetProperty("sharpe").GetString().Should().Be("Unavailable");
        run.TryGetProperty("netPnlValue", out _).Should().BeFalse();
        run.TryGetProperty("totalReturnValue", out _).Should().BeFalse();
        run.TryGetProperty("sharpeMethodology", out _).Should().BeFalse();
    }

    [Fact]
    public async Task NativeEmptyResult_DistinguishesNoObservationsFromBoundedHistory()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var source = BuildWinningMetricTransportRun("source");
        var retained = source.Metrics! with { Snapshots = [], Fills = [], TotalEventsProcessed = 0 };
        await store.RecordRunAsync(source with
        {
            RunId = "empty",
            Metrics = retained with
            {
                Universe = new HashSet<string>(),
                Metrics = retained.Metrics with { NetPnl = 0m, TotalReturn = 0m, SharpeRatio = 0d, FinalEquity = 1000m }
            },
            OutputMetadata = new Dictionary<string, string> { ["retainedDetail"] = "summary", ["snapshotCount"] = "0" }
        });
        await store.RecordRunAsync(source with
        {
            RunId = "bounded",
            Metrics = retained,
            OutputMetadata = new Dictionary<string, string> { ["retainedDetail"] = "summary", ["snapshotCount"] = "3" }
        });
        using var client = app.GetTestClient();
        using var payload = await ReadJsonAsync(client, "/api/workstation/strategy");
        var rows = payload.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString()!);
        rows["empty"].GetProperty("pnl").GetString().Should().Be("Unavailable");
        rows["empty"].GetProperty("totalReturn").ValueKind.Should().Be(JsonValueKind.Null);
        rows["empty"].GetProperty("finalEquity").ValueKind.Should().Be(JsonValueKind.Null);
        rows["bounded"].GetProperty("netPnl").GetDecimal().Should().Be(20m);
        rows["bounded"].GetProperty("totalReturn").GetDecimal().Should().Be(0.02m);
        rows["bounded"].GetProperty("sharpe").GetString().Should().Be("1.20");
    }

    [Fact]
    public async Task RetainedRun_SeparatesAmountRatioAndSharpeAcrossWorkspaceBriefingPortfolioAndExport()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices,
            currentUserPermissions: UserPermission.ViewStrategies | UserPermission.ViewTrades);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var run = BuildWinningMetricTransportRun("independent-metrics");
        await store.RecordRunAsync(run with
        {
            Metrics = run.Metrics! with
            {
                Metrics = run.Metrics.Metrics with
                {
                    InitialCapital = 200_000m,
                    FinalEquity = 210_000m,
                    GrossPnl = 10_000m,
                    NetPnl = 10_000m,
                    TotalReturn = 0.05m
                }
            }
        });

        using var client = app.GetTestClient();
        foreach (var route in new[] { "/api/workstation/strategy", "/api/workstation/research", "/api/workstation/portfolio" })
        {
            using var payload = await ReadJsonAsync(client, route);
            var card = payload.RootElement.GetProperty("runs")[0];
            card.GetProperty("pnl").GetString().Should().Be("10000 · Currency unavailable");
            card.GetProperty("netPnlValue").GetProperty("exactValue").GetString().Should().Be("10000");
            card.GetProperty("totalReturnValue").GetProperty("exactValue").GetString().Should().Be("0.05");
            card.GetProperty("sharpe").GetString().Should().Be("1.20");
            card.GetProperty("sharpeMethodology").GetString().Should().Contain("daily excess return");
            if (route.EndsWith("portfolio", StringComparison.Ordinal))
                continue;
            payload.RootElement.GetProperty("plotTool").ValueKind.Should().Be(JsonValueKind.Null);
            card.GetProperty("netPnl").GetDecimal().Should().Be(10_000m);
            card.GetProperty("totalReturn").GetDecimal().Should().Be(0.05m);
            var mode = payload.RootElement.GetProperty("comparisons")[0].GetProperty("modes")[0];
            mode.GetProperty("netPnlValue").GetProperty("exactValue").GetString().Should().Be("10000");
            mode.GetProperty("totalReturnValue").GetProperty("basis").GetString().Should().Be("TotalReturn");
            foreach (var metric in payload.RootElement.GetProperty("metrics").EnumerateArray())
                metric.GetProperty("delta").GetString().Should().BeEmpty();
        }

        foreach (var route in new[] { "/api/workstation/strategy/briefing", "/api/workstation/research/briefing" })
        {
            using var payload = await ReadJsonAsync(client, route);
            var card = payload.RootElement.GetProperty("recentRuns")[0];
            card.GetProperty("returnLabel").GetString().Should().Be("+5.00%");
            card.GetProperty("sharpeLabel").GetString().Should().Be("1.20");
            card.GetProperty("sharpeMethodology").GetString().Should().Contain("365 days");
            card.GetProperty("netPnlValue").GetProperty("exactValue").GetString().Should().Be("10000");
        }

        using var response = await client.PostAsJsonAsync("/api/workstation/tables/strategy-runs/export",
            new WorkstationTableExportRequest(["pnl", "return", "sharpe"]));
        response.EnsureSuccessStatusCode();
        var export = await response.Content.ReadFromJsonAsync<WorkstationTableExportDto>(ServerJsonOptions);
        export!.Csv.Should().Contain("Total return (fraction)").And.Contain("10000,0.05,1.2,");
    }

    [Fact]
    public async Task StrategyWorkspace_PreservesZeroNegativeAndPreciseResultsWithoutInventingUnavailableStatistics()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var source = BuildWinningMetricTransportRun("retained");
        var result = source.Metrics!;
        await store.RecordRunAsync(source with
        {
            RunId = "flat",
            Metrics = result with
            {
                // The observed returns have a zero mean and nonzero sample volatility.
                Snapshots =
                [
                    result.Snapshots[0] with { DailyReturn = 0.01m },
                    result.Snapshots[1] with { DailyReturn = -0.01m }
                ],
                Metrics = result.Metrics with { NetPnl = 0m, TotalReturn = 0m, SharpeRatio = 0d }
            }
        });
        await store.RecordRunAsync(source with
        {
            RunId = "loss",
            Metrics = result with { Metrics = result.Metrics with { NetPnl = -500m, TotalReturn = -0.02m, SharpeRatio = -0.123456d } }
        });
        await store.RecordRunAsync(source with
        {
            RunId = "unsupported",
            Metrics = result with
            {
                Snapshots = [result.Snapshots[0]],
                Metrics = result.Metrics with { InitialCapital = 0m, NetPnl = 9_007_199_254_740_993.25m, TotalReturn = 0m, SharpeRatio = 0d }
            }
        });
        await store.RecordRunAsync(source with
        {
            RunId = "import",
            Metrics = result with
            {
                EngineMetadata = new BacktestEngineMetadata("Lean", ResultKind: BacktestResultKinds.SummaryOnly),
                Metrics = result.Metrics with { TotalReturn = 0m, SharpeRatio = 0d }
            }
        });
        await store.RecordRunAsync(BuildRun("missing", "missing", "Missing", RunType.Backtest, source.StartedAt));

        using var client = app.GetTestClient();
        using var payload = await ReadJsonAsync(client, "/api/workstation/strategy");
        var rows = payload.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString()!);
        rows["flat"].GetProperty("netPnlValue").GetProperty("exactValue").GetString().Should().Be("0");
        rows["flat"].GetProperty("totalReturnValue").GetProperty("exactValue").GetString().Should().Be("0");
        rows["flat"].GetProperty("sharpe").GetString().Should().Be("0.00");
        rows["loss"].GetProperty("pnl").GetString().Should().Be("-500 · Currency unavailable");
        rows["loss"].GetProperty("totalReturnValue").GetProperty("exactValue").GetString().Should().Be("-0.02");
        rows["loss"].GetProperty("sharpe").GetString().Should().Be("-0.123456");
        rows["unsupported"].GetProperty("netPnlValue").GetProperty("exactValue").GetString().Should().Be("9007199254740993.25");
        foreach (var id in new[] { "missing", "import", "unsupported" })
        {
            rows[id].GetProperty("sharpe").GetString().Should().Be("Unavailable");
            rows[id].TryGetProperty("sharpeMethodology", out _).Should().BeFalse();
            rows[id].GetProperty("totalReturnValue").GetProperty("availability").GetString().Should().Be("Unavailable");
        }
        rows["import"].GetProperty("pnl").GetString().Should().Be("Unavailable");
        rows["missing"].GetProperty("pnl").GetString().Should().Be("Unavailable");
        using var briefing = await ReadJsonAsync(client, "/api/workstation/strategy/briefing");
        var recent = briefing.RootElement.GetProperty("recentRuns").EnumerateArray()
            .Single(item => item.GetProperty("runId").GetString() == "unsupported");
        recent.GetProperty("returnLabel").GetString().Should().Be("Unavailable");
        recent.GetProperty("sharpeLabel").GetString().Should().Be("Unavailable");
    }

    [Fact]
    public async Task ImportedSummary_PreservesReportedRatiosWithoutSubstitutingStartingCapitalOrDrawdown()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        using var incomplete = JsonDocument.Parse("""{"Statistics":{"Total Return":"5%","Sharpe Ratio":"1.20"}}""");
        using var flat = JsonDocument.Parse("""{"Portfolio":{"StartingCapital":"100000"},"Statistics":{"Total Return":"0%","Sharpe Ratio":"0.00"}}""");
        var partialResult = CanonicalBacktestResultNormalizer.FromLeanResult(incomplete.RootElement, "partial", "Synthetic");
        var measuredZero = CanonicalBacktestResultNormalizer.FromLeanResult(flat.RootElement, "flat", "Synthetic");
        await store.RecordRunAsync(StrategyRunEntry.Start("lean", "Synthetic", RunType.Backtest, "partial", engine: "Lean").Complete(partialResult));
        await store.RecordRunAsync(StrategyRunEntry.Start("lean", "Synthetic", RunType.Backtest, "legacy", engine: "Lean").Complete(
            partialResult with { EngineMetadata = partialResult.EngineMetadata! with { ImportedMetrics = null } }));
        await store.RecordRunAsync(StrategyRunEntry.Start("lean", "Synthetic", RunType.Backtest, "flat", engine: "Lean").Complete(measuredZero));

        using var client = app.GetTestClient();
        using var payload = await ReadJsonAsync(client, "/api/workstation/strategy");
        var rows = payload.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString()!);
        foreach (var id in new[] { "partial", "legacy" })
        {
            rows[id].GetProperty("pnl").GetString().Should().Be("Unavailable");
            rows[id].GetProperty("totalReturnValue").GetProperty("exactValue").GetString().Should().Be("0.05");
            rows[id].GetProperty("sharpe").GetString().Should().Be("1.20");
            rows[id].GetProperty("sharpeMethodology").GetString().Should().Contain("Lean");
            rows[id].GetProperty("finalEquity").ValueKind.Should().Be(JsonValueKind.Null);
            rows[id].GetProperty("maxDrawdown").ValueKind.Should().Be(JsonValueKind.Null);
        }
        rows["flat"].GetProperty("netPnl").GetDecimal().Should().Be(0m);
        rows["flat"].GetProperty("sharpe").GetString().Should().Be("0.00");
        rows["flat"].GetProperty("finalEquity").GetDecimal().Should().Be(100_000m);

        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new RunDiffRequest("flat", "partial"));
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var metrics = body.RootElement.GetProperty("metrics");
        metrics.GetProperty("netPnlDeltaValue").GetProperty("availability").GetString().Should().Be("Unavailable");
        metrics.GetProperty("totalReturnDeltaValue").GetProperty("exactValue").GetString().Should().Be("0.05");
        metrics.GetProperty("sharpeRatioDelta").GetDouble().Should().Be(1.2d);

        using var csv = await client.PostAsJsonAsync("/api/workstation/tables/strategy-runs/export",
            new WorkstationTableExportRequest(["run-id", "pnl", "return", "sharpe", "drawdown", "reproducibility"]));
        csv.EnsureSuccessStatusCode();
        var export = await csv.Content.ReadFromJsonAsync<WorkstationTableExportDto>(ServerJsonOptions);
        export!.Csv.Should().Contain("partial,,0.05,1.2,,mutable,");
    }

    private static StrategyRunEntry WithUsdSnapshots(StrategyRunEntry run)
    {
        var result = run.Metrics!;
        return run with
        {
            Metrics = result with
            {
                Snapshots = result.Snapshots.Select(snapshot => snapshot with { FunctionalCurrency = "USD" }).ToArray()
            }
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PaperAccount_WithNoAllocationEvidence_WithholdsWholeAccountPnl(bool includeSnapshot)
    {
        var run = BuildWinningMetricTransportRun("account-paper");
        var result = run.Metrics!;
        var paper = run with
        {
            RunType = RunType.Paper,
            FundAccountId = Guid.NewGuid(),
            Metrics = result with
            {
                Request = result.Request with { DataRoot = "live-feed" },
                EngineMetadata = new BacktestEngineMetadata("MeridianNative", ResultKind: BacktestResultKinds.SummaryOnly),
                Snapshots = includeSnapshot ? [result.Snapshots.First() with { AccountingPositions = null }] : []
            }
        };
        StrategyRunReadService.GetRetainedNetPnl(paper).Should().BeNull();
        StrategyRunReadService.GetRetainedNetPnl(paper with { FundAccountId = null }).Should().Be(20m);
    }

    [Fact]
    public async Task ImportedSummaries_UnknownCurrenciesDoNotEstablishComparableMoney()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        using var report = JsonDocument.Parse("""{"Portfolio":{"StartingCapital":"100000"},"Statistics":{"Total Return":"5%"}}""");
        foreach (var id in new[] { "first", "second" })
        {
            var result = CanonicalBacktestResultNormalizer.FromLeanResult(report.RootElement, id, "Synthetic");
            await store.RecordRunAsync(StrategyRunEntry.Start("lean", "Synthetic", RunType.Backtest, id, engine: "Lean").Complete(result));
        }

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new RunDiffRequest("first", "second"));
        response.EnsureSuccessStatusCode();
        var diff = await response.Content.ReadFromJsonAsync<StrategyRunDiff>(ServerJsonOptions);
        diff!.Metrics.BaseNetPnl.Should().Be(5000m);
        diff.Metrics.TargetNetPnl.Should().Be(5000m);
        diff.Metrics.NetPnlDelta.Should().BeNull();
        diff.Metrics.NetPnlDeltaValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
        diff.Metrics.FinalEquityDelta.Should().BeNull();
        diff.Metrics.TotalReturnDelta.Should().Be(0m);
    }

    [Fact]
    public async Task CoveredCall_RetainsOverlayMetricsWithoutComparingDifferentSharpeMethods()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var native = WithUsdSnapshots(BuildWinningMetricTransportRun("native"));
        var result = native.Metrics!;
        var overlay = result with
        {
            EngineMetadata = new BacktestEngineMetadata("MeridianNative", ResultKind: BacktestResultKinds.SummaryOnly),
            CoveredCallPerformance = new CoveredCallPerformance(
                result.Snapshots.Select(s => new CoveredCallEquityObservation(s.Date, s.TotalEquity)).ToArray(), 1, true)
        };
        await store.RecordRunAsync(native);
        await store.RecordRunAsync(native with { RunId = "overlay", Metrics = overlay });
        await store.RecordRunAsync(native with
        {
            RunId = "short-curve",
            Metrics = overlay with { CoveredCallPerformance = overlay.CoveredCallPerformance! with { HasAnnualizedRisk = false } }
        });

        using var client = app.GetTestClient();
        using var payload = await ReadJsonAsync(client, "/api/workstation/strategy");
        var rows = payload.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString()!);
        rows["overlay"].GetProperty("netPnl").GetDecimal().Should().Be(20m);
        rows["overlay"].GetProperty("totalReturn").GetDecimal().Should().Be(0.02m);
        rows["overlay"].GetProperty("sharpe").GetString().Should().Be("1.20");
        rows["overlay"].GetProperty("sharpeMethodology").GetString().Should().Contain("Covered call");
        rows["short-curve"].GetProperty("sharpe").GetString().Should().Be("Unavailable");

        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new RunDiffRequest("native", "overlay"));
        response.EnsureSuccessStatusCode();
        var diff = await response.Content.ReadFromJsonAsync<StrategyRunDiff>(ServerJsonOptions);
        diff!.Metrics.NetPnlDelta.Should().Be(0m);
        diff.Metrics.SharpeRatioDelta.Should().BeNull();
    }

    [Fact]
    public async Task MapWorkstationEndpoints_MetricTransport_WinningMetricsShouldSurviveDurableReloadAndComparisonAndEquityResponses()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-metric-transport-{Guid.NewGuid():N}");
        try
        {
            var history = new FileOperationalCaseHistoryStore(dataRoot);
            var writer = new StrategyRunStore(history);
            var winning = BuildWinningMetricTransportRun("transport-winning");
            var baseline = BuildWinningMetricTransportRun("transport-baseline");
            baseline = baseline with
            {
                Metrics = baseline.Metrics! with
                {
                    Metrics = baseline.Metrics.Metrics with { Xirr = 0.2d }
                }
            };
            await writer.RecordRunAsync(winning);
            await writer.RecordRunAsync(baseline);
            var records = await history.ReadAsync(new OperationalCaseHistoryQuery
            {
                CaseId = $"strategy-run:{winning.RunId}"
            });
            using var retained = JsonDocument.Parse(records.Last().Data["strategyRunSnapshotJson"]);
            retained.RootElement.GetProperty("metrics").GetProperty("metrics").GetProperty("xirr")
                .ValueKind.Should().Be(JsonValueKind.Null, "the durable-only converter retains unavailable XIRR as null");
            await using var app = await CreateAppAsync(services =>
            {
                RegisterRunReadServices(services);
                // Exercise a fresh repository replay rather than the writer's in-memory projection.
                services.AddSingleton<IStrategyRepository>(new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot)));
            }, currentUserPermissions: UserPermission.ViewStrategies);
            var client = app.GetTestClient();

            var compare = await client.GetAsync("/api/strategies/runs/compare?ids=transport-winning,transport-baseline");

            compare.StatusCode.Should().Be(HttpStatusCode.OK);
            var comparisonBody = await compare.Content.ReadAsStringAsync();
            using var comparisonJson = JsonDocument.Parse(comparisonBody);
            var row = comparisonJson.RootElement.EnumerateArray()
                .Single(item => item.GetProperty("runId").GetString() == winning.RunId);
            row.GetProperty("profitFactor").GetString().Should().Be("Infinity");
            row.GetProperty("sortinoRatio").GetString().Should().Be("Infinity");
            row.GetProperty("xirr").GetString().Should().Be("NaN");
            row.GetProperty("equityCurve").GetProperty("sortinoRatio").GetString().Should().Be("Infinity");
            row.GetProperty("totalTrades").GetInt32().Should().Be(1);
            row.GetProperty("winningTrades").GetInt32().Should().Be(1);
            row.GetProperty("losingTrades").GetInt32().Should().Be(0);
            row.GetProperty("sharpeRatio").GetDouble().Should().Be(1.2d);
            row.GetProperty("sharpeMethodology").GetString().Should().Contain("365 days");
            row.GetProperty("netPnlValue").GetProperty("exactValue").GetString().Should().Be("20");
            row.GetProperty("totalReturnValue").GetProperty("exactValue").GetString().Should().Be("0.02");
            var typedRows = JsonSerializer.Deserialize<List<RunComparisonDto>>(comparisonBody, ServerJsonOptions);
            var typedWinning = typedRows!.Single(item => item.RunId == winning.RunId);
            typedWinning.ProfitFactor.Should().Be(double.PositiveInfinity);
            typedWinning.SortinoRatio.Should().Be(double.PositiveInfinity);
            double.IsNaN(typedWinning.Xirr!.Value).Should().BeTrue();
            typedRows.Single(item => item.RunId == baseline.RunId).Xirr.Should().Be(0.2d);

            var equity = await client.GetAsync($"/api/workstation/runs/{winning.RunId}/equity-curve");

            equity.StatusCode.Should().Be(HttpStatusCode.OK);
            var curve = await equity.Content.ReadFromJsonAsync<EquityCurveSummary>(ServerJsonOptions);
            curve!.InitialEquityValue!.ExactValue.Should().Be("1000");
            curve.FinalEquityValue!.ExactValue.Should().Be("1020");
            curve.FinalEquityValue.Currency.Should().BeNull();
            curve.SortinoRatio.Should().Be(double.PositiveInfinity);
            curve.Points.Select(point => point.TotalEquity).Should().Equal(1_000m, 1_010m, 1_020m);
            curve.Points.Should().OnlyContain(point => point.DailyReturn >= 0m);

            // The same equity summary is nested in the shared portfolio drill-in projection.
            var portfolio = await app.Services.GetRequiredService<StrategyRunReadService>()
                .GetPortfolioDrillInAsync(winning.RunId, new StrategyRunReadScope("tenant-test", "tenant-test"));
            using var portfolioJson = JsonDocument.Parse(JsonSerializer.Serialize(portfolio, ServerJsonOptions));
            portfolioJson.RootElement.GetProperty("drawdownProfile").GetProperty("sortinoRatio")
                .GetString().Should().Be("Infinity");
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("comparison")]
    [InlineData("equity")]
    public async Task MapWorkstationEndpoints_MetricTransport_ShouldKeepUndefinedNonfiniteMetricsStrict(string surface)
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices,
            currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var invalid = BuildWinningMetricTransportRun("transport-invalid");
        invalid = invalid with
        {
            Metrics = invalid.Metrics! with { Metrics = invalid.Metrics.Metrics with { SharpeRatio = double.NaN } }
        };
        // The explicit in-memory seam admits malformed legacy evidence; transport must still
        // reject an undefined Sharpe value instead of broadly allowing every named float.
        await store.RecordRunAsync(invalid);
        await store.RecordRunAsync(BuildWinningMetricTransportRun("transport-valid"));
        var client = app.GetTestClient();
        var route = surface == "comparison"
            ? "/api/strategies/runs/compare?ids=transport-invalid,transport-valid"
            : "/api/workstation/runs/transport-invalid/equity-curve";

        var response = await client.GetAsync(route);

        // Minimal hosting's development exception middleware converts the serialization
        // exception into an HTTP failure instead of propagating it through TestServer.
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var error = await response.Content.ReadAsStringAsync();
        error.Should().Contain("System.ArgumentException")
            .And.Contain("cannot be written as valid JSON",
                "an undefined Sharpe value must fail serialization rather than become a successful named-float payload");
    }

    [Fact]
    public async Task StrategyParity_RequiresRetainedCapitalForImportedPnl()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var account = Guid.NewGuid();
        var baseline = BuildWinningMetricTransportRun("parent") with { FundAccountId = account };
        using var incomplete = JsonDocument.Parse("""{"Statistics":{"Total Return":"5%"}}""");
        var result = CanonicalBacktestResultNormalizer.FromLeanResult(incomplete.RootElement, "partial", "Synthetic");
        var observed = StrategyRunEntry.Start("lean", "Synthetic", RunType.Backtest, "partial", engine: "Lean")
            .Complete(result) with
        { FundAccountId = account, ParentRunId = baseline.RunId };
        await store.RecordRunAsync(baseline);
        await store.RecordRunAsync(observed);

        var service = new Meridian.Ui.Shared.Services.StrategyRunParityService(store);
        var report = await service.GetAsync(account, observed.RunId);
        report!.BaselineNetPnlValue.ExactValue.Should().Be("20");
        report.ObservedNetPnl.Should().BeNull();
        report.ObservedNetPnlValue.ExactValue.Should().BeNull();
        report.Status.Should().Be("not-comparable");
        (await service.GetAsync(Guid.NewGuid(), observed.RunId)).Should().BeNull();
    }

    private static StrategyRunEntry BuildWinningMetricTransportRun(string runId)
    {
        var startedAt = new DateTimeOffset(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var equities = new[] { 1_000m, 1_010m, 1_020m };
        var snapshots = equities.Select((equity, index) => new PortfolioSnapshot(
            Timestamp: startedAt.AddDays(index),
            Date: DateOnly.FromDateTime(startedAt.AddDays(index).UtcDateTime),
            Cash: index == 1 ? 900m : equity,
            MarginBalance: 0m,
            LongMarketValue: index == 1 ? 110m : 0m,
            ShortMarketValue: 0m,
            TotalEquity: equity,
            DailyReturn: index == 0 ? 0m : (equity - equities[index - 1]) / equities[index - 1],
            Positions: index == 1
                ? new Dictionary<string, Position> { ["SPY"] = new("SPY", 1, 100m, 10m, 0m) }
                : new Dictionary<string, Position>(),
            Accounts: new Dictionary<string, FinancialAccountSnapshot>(),
            DayCashFlows: [])).ToArray();
        var metrics = new BacktestMetrics(1_000m, 1_020m, 20m, 20m, 0.02m, 0.2m,
            1.2d, double.PositiveInfinity, 0d, 0m, 0m, 0, double.PositiveInfinity,
            1d, 1, 1, 0, 0m, 0m, 0m, double.NaN,
            new Dictionary<string, SymbolAttribution> { ["SPY"] = new("SPY", 20m, 0m, 2, 0m, 0m) });
        var fills = new[]
        {
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 1, 100m, 0m, startedAt.AddHours(1)),
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -1, 120m, 0m, startedAt.AddDays(2))
        };
        var result = new BacktestResult(new BacktestRequest(snapshots[0].Date, snapshots[^1].Date,
                Symbols: ["SPY"], InitialCash: 1_000m, RiskFreeRate: 0d),
            new HashSet<string> { "SPY" }, snapshots, [], fills, metrics, new Meridian.Ledger.Ledger(),
            TimeSpan.FromSeconds(1), 3);
        return StrategyRunEntry.Start("metric-transport-strategy", "Metric transport strategy", RunType.Backtest, runId)
            .Complete(result);
    }
}
