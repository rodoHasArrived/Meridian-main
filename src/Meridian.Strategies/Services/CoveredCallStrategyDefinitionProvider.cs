using Meridian.Contracts.StrategyEngine;

namespace Meridian.Strategies.Services;

/// <summary>Describes the CoveredCall strategy for discovery and run validation.</summary>
public sealed class CoveredCallStrategyDefinitionProvider : IStrategyEngineDefinitionProvider
{
    public IReadOnlyList<StrategyEngineDefinition> GetDefinitions()
        => [CreateCoveredCallDefinition()];

    private static StrategyEngineDefinition CreateCoveredCallDefinition()
        => new(
            StrategyId: "covered-call",
            Version: "1",
            Name: "Covered Call",
            Type: StrategyEngineStrategyType.CoveredCall,
            Description: "Options overwrite workflow using an underlying, option chain preview, backtest proof, and gated paper-validation handoff.",
            AssetUniverse: ["Equity", "ETF", "Option"],
            RequiredDataInputs:
            [
                new(
                    DependencyId: "underlying-bars",
                    Kind: StrategyEngineDataDependencyKind.PriceBars,
                    Description: "Historical bars for the covered underlying.",
                    AssetClass: "Equity",
                    Granularity: "Daily",
                    MissingDataPolicy: StrategyEngineMissingDataPolicy.Block,
                    RequiredFields: ["open", "high", "low", "close", "volume"]),
                new(
                    DependencyId: "options-chain",
                    Kind: StrategyEngineDataDependencyKind.OptionsChain,
                    Description: "Option chain, greeks, expiration, strike, bid/ask, and assignment context.",
                    AssetClass: "Option",
                    MissingDataPolicy: StrategyEngineMissingDataPolicy.Block,
                    RequiredFields: ["expiration", "strike", "delta", "bid", "ask"]),
                new(
                    DependencyId: "position-lots",
                    Kind: StrategyEngineDataDependencyKind.OpenLots,
                    Description: "Open-lot and position coverage for assignment, cost basis, and accounting evidence.",
                    MissingDataPolicy: StrategyEngineMissingDataPolicy.AllowDegradedWithEvidence)
            ],
            ParameterSchema:
            [
                new("underlying", StrategyEngineParameterType.Symbol, "SPY", "Covered underlying symbol.", "Underlying"),
                new("daysToExpiration", StrategyEngineParameterType.Integer, "30", "Target option expiration window.", "DTE", MinValue: "1", MaxValue: "90"),
                new("targetDelta", StrategyEngineParameterType.Decimal, "0.30", "Target short-call delta.", "Target delta", MinValue: "0.05", MaxValue: "0.80", SweepHint: "0.15,0.30,0.45"),
                new("contracts", StrategyEngineParameterType.Integer, "1", "Contract count to evaluate.", "Contracts", MinValue: "1", MaxValue: "100"),
                new("maxAssignmentRisk", StrategyEngineParameterType.Decimal, "0.25", "Maximum assignment-risk score allowed before promotion.", "Max assignment risk", MinValue: "0", MaxValue: "1")
            ],
            SupportedModes:
            [
                StrategyEngineRunMode.Backtest,
                StrategyEngineRunMode.Replay,
                StrategyEngineRunMode.PaperValidation,
                StrategyEngineRunMode.ReviewOnly
            ],
            Owner: "Meridian Strategy Engine",
            Source: "src/Meridian.Ui.Shared/Services/CoveredCall + src/Meridian.Backtesting.Sdk/Strategies/OptionsOverwrite",
            UiMetadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["route"] = "/workstation/strategy/covered-call",
                ["designerRoute"] = "/workstation/strategy/designer",
                ["readinessRoute"] = "/workstation/trading/readiness",
                ["evidenceRoute"] = "/workstation/reporting/evidence"
            });
}
