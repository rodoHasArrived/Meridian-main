using Meridian.Contracts.StrategyEngine;

namespace Meridian.Strategies.Services;

/// <summary>
/// Provides explicit, versioned descriptions. Registration conveys no authority
/// to execute a strategy, promote it or place an order.
/// </summary>
public interface IStrategyEngineDefinitionProvider
{
    IReadOnlyList<StrategyEngineDefinition> GetDefinitions();
}
