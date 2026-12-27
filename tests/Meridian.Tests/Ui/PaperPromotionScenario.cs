using Meridian.Backtesting.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

internal sealed class PaperPromotionScenario(string root, ExecutionAuditTrailService auditTrail)
{
    private const string Evidence = "evidence://evidence-vault/ev-0123456789abcdef01234567";

    public StrategyRunStore Runs { get; } = new();

    // A fresh service and store read the same append-only promotion history.
    public PromotionService OpenService() => new(
        Runs,
        new BacktestToLivePromoter(),
        new JsonlPromotionRecordStore(Path.Combine(root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance),
        NullLogger<PromotionService>.Instance,
        auditTrail: auditTrail);

    public async Task<StrategyRunEntry> RecordBacktestAsync(string strategyId)
    {
        var symbols = new[] { "AAPL" };
        var request = new BacktestRequest(
            From: new DateOnly(2026, 1, 1),
            To: new DateOnly(2026, 3, 1),
            Symbols: symbols,
            InitialCash: 100_000m);
        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m,
            FinalEquity: 110_000m,
            GrossPnl: 10_100m,
            NetPnl: 10_000m,
            TotalReturn: 0.10m,
            AnnualizedReturn: 0.25m,
            SharpeRatio: 1.5d,
            SortinoRatio: 2.0d,
            CalmarRatio: 3.0d,
            MaxDrawdown: 2_000m,
            MaxDrawdownPercent: 0.02m,
            MaxDrawdownRecoveryDays: 5,
            ProfitFactor: 2.0d,
            WinRate: 0.60d,
            TotalTrades: 10,
            WinningTrades: 6,
            LosingTrades: 4,
            TotalCommissions: 100m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: 0.22d,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase),
            Snapshots: [],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromSeconds(1),
            TotalEventsProcessed: 0);
        var run = StrategyRunEntry.StartWithEvidence(strategyId, strategyId, RunType.Backtest,
                Guid.NewGuid().ToString("N"), retainedEvidenceReferences: [Evidence])
            .Complete(result)
            .AsTestedRevision();
        await Runs.RecordRunAsync(run);
        return run;
    }

    public static PromotionApprovalRequest ApprovalRequest(string runId, string actor, string reason)
    {
        var checklist = PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper);
        return new PromotionApprovalRequest(
            runId,
            ApprovedBy: actor,
            ApprovalReason: reason,
            ApprovalChecklist: checklist,
            EvidenceReferences: checklist.Select(item => $"{item}:{Evidence}").ToArray());
    }
}
