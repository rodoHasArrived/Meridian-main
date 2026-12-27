using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Monitoring;
using Meridian.Application.ProviderRouting;
using Meridian.Application.SecurityMaster;
using Meridian.Application.Services;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Meridian.DataIntegration.Monitoring;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Identity.Auth;
using Meridian.ProviderSdk;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using IReconciliationApiService = Meridian.Contracts.Reconciliation.IReconciliationApiService;
using ISecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;
using ReconciliationCaseSummaryDto = Meridian.Contracts.Reconciliation.ReconciliationCaseSummaryDto;
using ReconciliationQueueAccountStatusDto = Meridian.Contracts.Reconciliation.ReconciliationQueueAccountStatusDto;
using StatementImportSummaryDto = Meridian.Contracts.Reconciliation.StatementImportSummaryDto;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task MapWorkstationEndpoints_CompareRuns_ShouldReturnBadRequestForSingleRunId()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync("/api/workstation/runs/compare", new { runIds = new[] { "only-one" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CompareRuns_ShouldReturnBadRequestWhenTooManyRunIdsProvided()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var runIds = Enumerable.Range(1, 11).Select(index => $"cmp-{index}").ToArray();
        var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync("/api/workstation/runs/compare", new { runIds });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MapStrategyRunsCompare_ShouldReturnBadRequestWhenTooManyRunIdsProvided()
    {
        await using var app = await CreateAppAsync(
            RegisterRunReadServices,
            currentUserPermissions: UserPermission.ViewStrategies);

        var ids = string.Join(',', Enumerable.Range(1, 11).Select(index => $"cmp-{index}"));
        var client = app.GetTestClient();

        var response = await client.GetAsync($"/api/strategies/runs/compare?ids={ids}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CompareRuns_ShouldFilterByModeWhenRequested()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(BuildRun(
            runId: "cmp-filter-paper",
            strategyId: "s1",
            strategyName: "Alpha Strategy",
            runType: RunType.Paper,
            startedAt: new DateTimeOffset(2026, 3, 21, 10, 0, 0, TimeSpan.Zero)));
        await store.RecordRunAsync(BuildRun(
            runId: "cmp-filter-backtest",
            strategyId: "s1",
            strategyName: "Alpha Strategy",
            runType: RunType.Backtest,
            startedAt: new DateTimeOffset(2026, 3, 21, 9, 0, 0, TimeSpan.Zero)));

        var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync("/api/workstation/runs/compare", new
        {
            runIds = new[] { "cmp-filter-paper", "cmp-filter-backtest" },
            modes = new[] { "paper" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var rows = doc.RootElement.EnumerateArray().ToArray();
        rows.Should().HaveCount(1);
        rows[0].GetProperty("runId").GetString().Should().Be("cmp-filter-paper");
        rows[0].GetProperty("mode").GetString().Should().Be("Paper");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_RunHistoryAndTimeline_ShouldRespectCrossModeFilteringAndSorting()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(BuildRun(
            runId: "hist-backtest",
            strategyId: "s-history",
            strategyName: "History Strategy",
            runType: RunType.Backtest,
            startedAt: new DateTimeOffset(2026, 3, 20, 10, 0, 0, TimeSpan.Zero)));
        await store.RecordRunAsync(BuildRun(
            runId: "hist-paper",
            strategyId: "s-history",
            strategyName: "History Strategy",
            runType: RunType.Paper,
            startedAt: new DateTimeOffset(2026, 3, 21, 10, 0, 0, TimeSpan.Zero)));
        await store.RecordRunAsync(BuildRun(
            runId: "hist-live",
            strategyId: "s-history",
            strategyName: "History Strategy",
            runType: RunType.Live,
            startedAt: new DateTimeOffset(2026, 3, 22, 10, 0, 0, TimeSpan.Zero)));

        var client = app.GetTestClient();
        using var history = await ReadJsonAsync(client, "/api/workstation/runs/history?mode=paper,live&limit=10");
        history.RootElement.GetArrayLength().Should().Be(2);
        history.RootElement[0].GetProperty("runId").GetString().Should().Be("hist-live");
        history.RootElement[1].GetProperty("runId").GetString().Should().Be("hist-paper");

        using var timeline = await ReadJsonAsync(client, "/api/workstation/runs/timeline?mode=paper,live&limit=10");
        timeline.RootElement.GetArrayLength().Should().Be(2);
        timeline.RootElement[0].GetProperty("mode").GetString().Should().Be("Live");
        timeline.RootElement[1].GetProperty("mode").GetString().Should().Be("Paper");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_RunLineageTimeline_ShouldExposeDedicatedLineageContract()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(BuildRun(
            runId: "lineage-endpoint-backtest",
            strategyId: "s-lineage-endpoint",
            strategyName: "Lineage Endpoint Strategy",
            runType: RunType.Backtest,
            startedAt: new DateTimeOffset(2026, 3, 20, 10, 0, 0, TimeSpan.Zero)));
        await store.RecordRunAsync(BuildRun(
            runId: "lineage-endpoint-paper",
            strategyId: "s-lineage-endpoint",
            strategyName: "Lineage Endpoint Strategy",
            runType: RunType.Paper,
            startedAt: new DateTimeOffset(2026, 3, 21, 10, 0, 0, TimeSpan.Zero)) with
        {
            ParentRunId = "lineage-endpoint-backtest"
        });

        var client = app.GetTestClient();
        using var timeline = await ReadJsonAsync(client, "/api/workstation/runs/lineage-timeline?mode=paper,backtest&limit=10");
        var rows = timeline.RootElement.EnumerateArray().ToArray();

        rows.Should().HaveCount(4);
        rows[0].GetProperty("runId").GetString().Should().Be("lineage-endpoint-backtest");
        rows[0].GetProperty("eventType").GetString().Should().Be("RunStarted");
        rows[1].GetProperty("eventType").GetString().Should().Be("RunCompleted");
        rows[2].GetProperty("runId").GetString().Should().Be("lineage-endpoint-paper");
        rows[2].GetProperty("parentCanonicalRunKey").GetString().Should().Be("lineage-endpoint-backtest");
        foreach (var row in rows)
        {
            row.TryGetProperty("canonicalRunKey", out var _).Should().BeTrue();
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_DiffRuns_ShouldReturnPositionAndMetricDeltas()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(WithUsdSnapshots(BuildReconciliationReadyRun("diff-base")) with
        {
            StrategyId = "diff-strategy",
            StrategyName = "Diff Base",
            ParameterSet = new Dictionary<string, string>
            {
                ["strategyVersion"] = "v1.0.0"
            }
        });
        await store.RecordRunAsync(WithUsdSnapshots(BuildActivePaperRun("diff-target", withBreaks: false)) with
        {
            StrategyId = "diff-strategy",
            StrategyName = "Diff Target",
            ParentRunId = "diff-base",
            ParameterSet = new Dictionary<string, string>
            {
                ["strategyVersion"] = "v1.1.0"
            }
        });

        var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync("/api/workstation/runs/diff",
            new { baseRunId = "diff-base", targetRunId = "diff-target" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        doc.RootElement.GetProperty("baseRunId").GetString().Should().Be("diff-base");
        doc.RootElement.GetProperty("targetRunId").GetString().Should().Be("diff-target");
        doc.RootElement.GetProperty("baseStrategyName").GetString().Should().Be("Diff Base");
        doc.RootElement.GetProperty("targetStrategyName").GetString().Should().Be("Diff Target");
        doc.RootElement.GetProperty("metrics").GetProperty("netPnlDelta").GetDecimal().Should().Be(0m);
        doc.RootElement.GetProperty("metrics").GetProperty("finalEquityDelta").GetDecimal().Should().Be(0m);
        doc.RootElement.GetProperty("metrics").GetProperty("maxDrawdownDelta").GetDecimal().Should().Be(0m);
        // Each run has only one snapshot. Neither zero encodes a measured ratio.
        var metrics = doc.RootElement.GetProperty("metrics");
        metrics.GetProperty("baseSharpeRatio").ValueKind.Should().Be(JsonValueKind.Null);
        metrics.GetProperty("targetSharpeRatio").ValueKind.Should().Be(JsonValueKind.Null);
        metrics.GetProperty("sharpeRatioDelta").ValueKind.Should().Be(JsonValueKind.Null);
        doc.RootElement.GetProperty("baseMode").GetString().Should().Be("Backtest");
        doc.RootElement.GetProperty("targetMode").GetString().Should().Be("Paper");
        doc.RootElement.GetProperty("baseEngine").GetString().Should().Be("MeridianNative");
        doc.RootElement.GetProperty("targetEngine").GetString().Should().Be("BrokerPaper");
        doc.RootElement.GetProperty("baseStrategyId").GetString().Should().Be("diff-strategy");
        doc.RootElement.GetProperty("targetStrategyId").GetString().Should().Be("diff-strategy");
        doc.RootElement.GetProperty("baseStrategyVersion").GetString().Should().Be("v1.0.0");
        doc.RootElement.GetProperty("targetStrategyVersion").GetString().Should().Be("v1.1.0");
        doc.RootElement.GetProperty("lineageRelation").GetString().Should().Be("DirectChild");
        doc.RootElement.GetProperty("compatibilityLevel").GetString().Should().Be("CrossEngine");
        doc.RootElement.TryGetProperty("baseArtifactCompleteness", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("targetArtifactCompleteness", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("compatibilityWarnings", out _).Should().BeTrue();
        doc.RootElement.GetProperty("compatibilityWarnings").EnumerateArray()
            .Select(static warning => warning.GetString())
            .Should()
            .Contain(warning => warning!.Contains("Strategy version comparison active", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiffRuns_InterruptedPaperSession_PreservesMissingFinancialEvidence(bool missingBaseline)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var backtest = BuildReconciliationReadyRun("observed");
        var paper = BuildRun("interrupted", backtest.StrategyId, "Interrupted session", RunType.Paper, backtest.StartedAt);
        await store.RecordRunAsync(backtest, timeout.Token);
        await store.RecordRunAsync(paper, timeout.Token);

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new
        {
            baseRunId = missingBaseline ? paper.RunId : backtest.RunId,
            targetRunId = missingBaseline ? backtest.RunId : paper.RunId
        }, timeout.Token);
        response.EnsureSuccessStatusCode();
        var diff = await response.Content.ReadFromJsonAsync<StrategyRunDiff>(timeout.Token);
        diff.Should().NotBeNull();
        diff!.BaseStrategyArtifactId.Should().BeNull();
        diff.TargetStrategyArtifactId.Should().BeNull();
        diff.Metrics.NetPnlDelta.Should().BeNull();
        diff.Metrics.TotalReturnDelta.Should().BeNull();
        diff.Metrics.FillCountDelta.Should().BeNull();
        diff.AddedPositions.Should().BeEmpty();
        diff.RemovedPositions.Should().BeEmpty();
        diff.ModifiedPositions.Should().BeEmpty();
        diff.BaseArtifactCompleteness!.HasPortfolio.Should().Be(!missingBaseline);
        diff.TargetArtifactCompleteness!.HasPortfolio.Should().Be(missingBaseline);
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("invalid", false, null)]
    [InlineData("12", false, 12)]
    [InlineData("0", false, 0)]
    [InlineData("0", true, null)]
    public async Task DiffRuns_SummaryRetention_UsesOnlyObservedFillCounts(string? count, bool imported, int? expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var baseline = BuildReconciliationReadyRun("full-run");
        var result = baseline.Metrics!;
        var metadata = new Dictionary<string, string> { ["retainedDetail"] = "summary" };
        if (count is not null)
            metadata[StrategyRunEntry.RetainedFillCountMetadataKey] = count;
        var bounded = baseline with
        {
            RunId = "bounded-run",
            OutputMetadata = metadata,
            Metrics = result with
            {
                Snapshots = [],
                EngineMetadata = imported ? new BacktestEngineMetadata("Lean", ResultKind: BacktestResultKinds.SummaryOnly) : null
            }
        };
        await store.RecordRunAsync(baseline, timeout.Token);
        await store.RecordRunAsync(bounded, timeout.Token);

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new
        {
            baseRunId = baseline.RunId,
            targetRunId = bounded.RunId
        }, timeout.Token);
        response.EnsureSuccessStatusCode();
        var diff = await response.Content.ReadFromJsonAsync<StrategyRunDiff>(timeout.Token);
        diff!.Metrics.FillCountDelta.Should().Be(expected);
        if (imported)
        {
            diff.Metrics.NetPnlDelta.Should().BeNull();
            diff.Metrics.FinalEquityDelta.Should().BeNull();
            diff.Metrics.TotalReturnDelta.Should().BeNull();
            diff.Metrics.MaxDrawdownDelta.Should().BeNull();
            diff.Metrics.SharpeRatioDelta.Should().BeNull();
            diff.Metrics.TargetNetPnl.Should().BeNull();
            diff.Metrics.BaseNetPnl.Should().Be(0m);
        }
    }

    [Fact]
    public async Task DiffRuns_SameHoldingsRepriced_ReportsPositionPnlAndMeasuredReturns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var baseline = WithUsdSnapshots(BuildReconciliationReadyRun("initial-marks")) with
        {
            ParameterSet = new Dictionary<string, string> { ["strategyVersion"] = "v1" }
        };
        baseline = baseline.WithStrategyArtifact("sa1-" + new string('a', 64));
        var result = baseline.Metrics!;
        var snapshot = result.Snapshots.Single();
        // Ten shares marked from 40 to 42.50 gain 25 on starting capital of 1,000.
        var positions = snapshot.Positions.ToDictionary(pair => pair.Key, pair => pair.Value);
        positions["AAPL"] = positions["AAPL"] with { UnrealizedPnl = 25m };
        var target = baseline with
        {
            RunId = "closing-marks",
            Metrics = result with
            {
                Snapshots = [snapshot with { Positions = positions, TotalEquity = 1025m, LongMarketValue = 425m }],
                Metrics = result.Metrics with { GrossPnl = 25m, NetPnl = 25m, FinalEquity = 1025m, TotalReturn = 0.025m }
            }
        };
        await store.RecordRunAsync(baseline, timeout.Token);
        target = target.WithStrategyArtifact("sa1-" + new string('b', 64));
        await store.RecordRunAsync(target, timeout.Token);

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new
        {
            baseRunId = baseline.RunId,
            targetRunId = target.RunId
        }, timeout.Token);
        response.EnsureSuccessStatusCode();
        var diff = await response.Content.ReadFromJsonAsync<StrategyRunDiff>(timeout.Token);
        diff.Should().NotBeNull();
        diff!.BaseStrategyVersion.Should().Be("v1");
        diff.TargetStrategyVersion.Should().Be("v1");
        diff.BaseStrategyArtifactId.Should().Be("sa1-" + new string('a', 64));
        diff.TargetStrategyArtifactId.Should().Be("sa1-" + new string('b', 64));
        diff.Metrics.FillCountDelta.Should().Be(0);
        diff.Metrics.NetPnlDelta.Should().Be(25m);
        diff.Metrics.TotalReturnDelta.Should().Be(0.025m);
        var position = diff.ModifiedPositions.Should().ContainSingle().Which;
        position.Should().BeEquivalentTo(new { Symbol = "AAPL", BaseQuantity = 10L, TargetQuantity = 10L, BasePnl = 0m, TargetPnl = 25m, ChangeType = "Modified" });
        position.ChangedFields.Should().Equal("unrealizedPnl");
    }

    [Fact]
    public async Task DiffRuns_RetainedSnapshot_ExplainsCompositionBasisAndAmbiguousSymbolChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var source = BuildReconciliationReadyRun("base-observations");
        var result = source.Metrics!;
        var snapshot = result.Snapshots.Single();

        var before = new Dictionary<string, Position>
        {
            ["AAPL"] = new("AAPL", 10, 40m, 30m, 10m),
            ["TSLA"] = new("TSLA", 1, 20m, 0m, 0m),
            ["AMB-1"] = new("AMB", 2, 8m, 0m, 0m),
            ["AMB-2"] = new("amb", 3, 12m, 0m, 0m),
            ["FRACTION"] = new("FRACTION", 0, 1m, 0m, 0m) { ExactQuantity = 0.40000000000000000001m }
        };
        var after = new Dictionary<string, Position>
        {
            ["AAPL"] = before["AAPL"] with { RealizedPnl = 25m, UnrealizedPnl = 15m },
            ["TSLA"] = before["TSLA"] with { AverageCostBasis = 21m },
            ["AMB"] = new("AMB", 1, 11m, 0m, 0m),
            ["FRACTION"] = before["FRACTION"] with { ExactQuantity = 0.40000000000000000002m },
            ["ZERO"] = new("ZERO", 0, 0m, 0m, 0m)
        };
        await store.RecordRunAsync(source with { Metrics = result with { Snapshots = [snapshot with { Positions = before }] } }, timeout.Token);
        await store.RecordRunAsync(source with { RunId = "target-observations", Metrics = result with { Snapshots = [snapshot with { Positions = after }] } }, timeout.Token);

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new RunDiffRequest(source.RunId, "target-observations"), timeout.Token);
        response.EnsureSuccessStatusCode();
        using var wire = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        var fractionalRow = wire.RootElement.GetProperty("modifiedPositions").EnumerateArray().Single(row => row.GetProperty("symbol").GetString() == "FRACTION");
        fractionalRow.GetProperty("baseObservation").GetProperty("quantity").GetString().Should().Be("0.40000000000000000001");
        fractionalRow.GetProperty("targetObservation").GetProperty("quantity").GetString().Should().Be("0.40000000000000000002");
        fractionalRow.GetProperty("targetQuantity").ValueKind.Should().Be(JsonValueKind.Number);
        var diff = (await response.Content.ReadFromJsonAsync<StrategyRunDiff>(timeout.Token))!;
        var aapl = diff.ModifiedPositions.Single(p => p.Symbol == "AAPL");
        aapl.ChangedFields.Should().Equal("realizedPnl", "unrealizedPnl");
        aapl.BaseObservation.Should().BeEquivalentTo(new { RealizedPnl = 10m, UnrealizedPnl = 30m, QuantityUnit = "Shares" });
        aapl.TargetObservation.Should().BeEquivalentTo(new { RealizedPnl = 25m, UnrealizedPnl = 15m, AsOf = snapshot.Timestamp });
        aapl.BasePnl.Should().Be(40m);
        aapl.TargetPnl.Should().Be(40m);
        diff.ModifiedPositions.Single(p => p.Symbol == "TSLA").ChangedFields.Should().Equal("averageCostBasis");
        var fractional = diff.ModifiedPositions.Single(p => p.Symbol == "FRACTION");
        fractional.ChangedFields.Should().Equal("quantity");
        fractional.TargetObservation!.Quantity.Should().Be(0.40000000000000000002m);
        var zero = diff.AddedPositions.Should().ContainSingle().Which;
        zero.BaseObservation.Should().BeNull();
        zero.TargetObservation!.Quantity.Should().Be(0m);
        var ambiguous = diff.UnresolvedPositions.Should().ContainSingle().Which;
        ambiguous.BaseObservations.Select(o => o.Quantity).Should().BeEquivalentTo(new[] { 2m, 3m });
        ambiguous.TargetObservations.Should().ContainSingle();
        diff.ModifiedPositions.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("security", "different securities")]
    [InlineData("multiplier", "quantity units or multipliers")]
    [InlineData("unit", "quantity units or multipliers")]
    [InlineData("currency", "monetary basis currencies")]
    public async Task DiffRuns_IncompatibleAccountingEvidence_KeepsSymbolUnresolved(string changed, string explanation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var source = BuildReconciliationReadyRun("original-basis");
        var result = source.Metrics!;
        var snapshot = result.Snapshots.Single();
        var receipt = snapshot.AccountingPositions!.Single(p => p.Symbol == "AAPL");
        var replacement = changed switch
        {
            "security" => receipt with { SecurityId = Guid.Parse("ee000000-0000-0000-0000-000000000001") },
            "multiplier" => receipt with { Multiplier = 100m },
            "unit" => receipt with { QuantityUnit = "Contracts" },
            "currency" => receipt with { Currency = "EUR" },
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };
        await store.RecordRunAsync(source, timeout.Token);
        await store.RecordRunAsync(source with
        {
            RunId = "other-basis",
            Metrics = result with
            {
                Snapshots = [snapshot with { AccountingPositions = [replacement, snapshot.AccountingPositions!.Single(p => p.Symbol == "TSLA")] }]
            }
        }, timeout.Token);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new RunDiffRequest(source.RunId, "other-basis"), timeout.Token);
        response.EnsureSuccessStatusCode();
        var diff = (await response.Content.ReadFromJsonAsync<StrategyRunDiff>(timeout.Token))!;
        diff.ModifiedPositions.Should().BeEmpty();
        var unresolved = diff.UnresolvedPositions.Should().ContainSingle().Which;
        unresolved.Reason.Should().Contain(explanation);
        unresolved.Symbol.Should().Be("AAPL");
        unresolved.BaseObservations.Single().Quantity.Should().Be(10m);
        unresolved.TargetObservations.Single().Quantity.Should().Be(10m);
        diff.CompatibilityWarnings.Should().Contain(warning => warning.Contains("could not be compared"));
    }

    [Fact]
    public async Task DiffRuns_DifferentLedgerCurrencies_PreservesValuesWithoutPairing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var source = BuildReconciliationReadyRun("usd-snapshot");
        var result = source.Metrics!;
        var snapshot = result.Snapshots.Single();
        await store.RecordRunAsync(source with { Metrics = result with { Snapshots = [snapshot with { FunctionalCurrency = "USD" }] } }, timeout.Token);
        var eurPositions = snapshot.Positions.ToDictionary(pair => pair.Key, pair => pair.Value);
        eurPositions.Remove("TSLA");
        await store.RecordRunAsync(source with
        {
            RunId = "eur-snapshot",
            Metrics = result with
            {
                Snapshots = [snapshot with { FunctionalCurrency = "EUR", Positions = eurPositions, AccountingPositions = [] }]
            }
        }, timeout.Token);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/workstation/runs/diff", new RunDiffRequest(source.RunId, "eur-snapshot"), timeout.Token);
        response.EnsureSuccessStatusCode();
        var diff = (await response.Content.ReadFromJsonAsync<StrategyRunDiff>(timeout.Token))!;
        diff.ModifiedPositions.Should().BeEmpty();
        diff.RemovedPositions.Should().ContainSingle().Which.Symbol.Should().Be("TSLA");
        diff.Metrics.NetPnlDelta.Should().BeNull();
        diff.Metrics.MaxDrawdownDelta.Should().BeNull();
        diff.Metrics.FinalEquityDelta.Should().BeNull();
        diff.Metrics.NetPnlDeltaValue!.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
        diff.Metrics.BaseNetPnlValue!.Currency.Should().Be("USD");
        diff.Metrics.TargetNetPnlValue!.Currency.Should().Be("EUR");
        diff.Metrics.TotalReturnDelta.Should().Be(0m);
        diff.CompatibilityWarnings.Should().Contain(warning => warning.Contains("Run currencies"));
        var unresolved = diff.UnresolvedPositions.Should().ContainSingle().Which;
        unresolved.Symbol.Should().Be("AAPL");
        unresolved.Reason.Should().Contain("ledger currencies");
        unresolved.BaseObservations.Single().LedgerCurrency.Should().Be("USD");
        unresolved.TargetObservations.Single().LedgerCurrency.Should().Be("EUR");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_DiffRuns_ShouldReturnNotFoundWhenRunMissing()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewStrategies);

        var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync("/api/workstation/runs/diff",
            new { baseRunId = "no-such-run", targetRunId = "also-missing" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_PortfolioWorkspace_ShouldReturnTypedPayloadWithRunsAndPositions()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
        }, currentUserPermissions: UserPermission.ViewTrades);

        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(BuildRun(
            runId: "portfolio-run-backtest",
            strategyId: "strat-portfolio",
            strategyName: "Portfolio Test Strategy",
            runType: RunType.Backtest,
            startedAt: new DateTimeOffset(2026, 4, 1, 9, 0, 0, TimeSpan.Zero),
            datasetReference: "dataset/us/equities",
            feedReference: "synthetic:equities"));
        await store.RecordRunAsync(BuildRun(
            runId: "portfolio-run-paper",
            strategyId: "strat-portfolio",
            strategyName: "Portfolio Test Strategy",
            runType: RunType.Paper,
            startedAt: new DateTimeOffset(2026, 4, 2, 9, 0, 0, TimeSpan.Zero),
            datasetReference: "dataset/us/equities",
            feedReference: "synthetic:equities"));

        var client = app.GetTestClient();

        using var portfolio = await ReadJsonAsync(client, "/api/workstation/portfolio");

        // Metrics are present and non-empty
        var metrics = portfolio.RootElement.GetProperty("metrics");
        metrics.GetArrayLength().Should().Be(9);
        metrics.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "portfolio-net-pnl")
            .GetProperty("financialValue").GetProperty("availability").GetString()
            .Should().Be("Unavailable", "linked strategy results cannot substitute for a missing portfolio");
        metrics.EnumerateArray().Should().Contain(m =>
            m.GetProperty("id").GetString() == "portfolio-runs" &&
            m.GetProperty("value").GetString() == "2");

        // Positions array exists (empty when no live portfolio)
        portfolio.RootElement.GetProperty("positions").GetArrayLength().Should().Be(0);

        // Risk state is present
        var risk = portfolio.RootElement.GetProperty("risk");
        risk.GetProperty("state").GetString().Should().NotBeNullOrEmpty();
        risk.GetProperty("summary").GetString().Should().NotBeNullOrEmpty();

        // Brokerage state is present
        var brokerage = portfolio.RootElement.GetProperty("brokerage");
        brokerage.GetProperty("provider").GetString().Should().NotBeNullOrEmpty();
        brokerage.GetProperty("connection").GetString().Should().NotBeNullOrEmpty();

        // Run-linked equity panel has both runs
        var runs = portfolio.RootElement.GetProperty("runs");
        runs.GetArrayLength().Should().Be(2);
        runs.EnumerateArray()
            .Select(r => r.GetProperty("runId").GetString())
            .Should().BeEquivalentTo("portfolio-run-paper", "portfolio-run-backtest");
        runs.EnumerateArray().Should().AllSatisfy(r =>
        {
            r.GetProperty("strategyName").GetString().Should().Be("Portfolio Test Strategy");
            r.GetProperty("mode").GetString().Should().BeOneOf("paper", "backtest");
            r.GetProperty("notes").GetString().Should().NotBeNull();
        });

        // Cash-flow summary is populated so the Portfolio workspace can surface
        // cash posture and ledger variance without falling back to Governance fixtures.
        var cashFlow = portfolio.RootElement.GetProperty("cashFlow");
        cashFlow.ValueKind.Should().NotBe(JsonValueKind.Null);
        cashFlow.GetProperty("tone").GetString().Should().NotBeNullOrEmpty();
        cashFlow.GetProperty("summary").GetString().Should().NotBeNullOrEmpty();
        cashFlow.TryGetProperty("totalCash", out _).Should().BeTrue();
        cashFlow.TryGetProperty("totalLedgerCash", out _).Should().BeTrue();
        cashFlow.TryGetProperty("netVariance", out _).Should().BeTrue();
        cashFlow.TryGetProperty("runsWithCashSignals", out _).Should().BeTrue();
        cashFlow.TryGetProperty("runsWithCashVariance", out _).Should().BeTrue();
    }
}
