using System.Text.Json.Serialization;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Where one recorded backtest stands with strategy history.</summary>
public enum StrategyBuilderPublicationStatus
{
    /// <summary>It is not in strategy history and can be added.</summary>
    Ready,

    /// <summary>It is in strategy history.</summary>
    Published,

    /// <summary>It cannot be added; the reason says why.</summary>
    Blocked,

    /// <summary>No such definition or evidence.</summary>
    NotFound
}

/// <summary>What the latest completed re-run of a recorded backtest showed.</summary>
public enum StrategyBuilderReproductionState
{
    /// <summary>It has not been run again to a result.</summary>
    NotRunAgain,

    /// <summary>The latest re-run gave the same result.</summary>
    Reproduced,

    /// <summary>The latest re-run gave a different result.</summary>
    Diverged
}

/// <summary>The facts shown with a recorded backtest before and after it is added to strategy history.</summary>
/// <param name="Dataset">What market data the run read, in words.</param>
/// <param name="DatasetIdentity">Content identity of the sealed dataset; null when the run read unsealed data or the record did not keep it.</param>
/// <param name="From">First day, inclusive.</param>
/// <param name="To">Last day, inclusive.</param>
/// <param name="Symbols">Instruments the definition names.</param>
/// <param name="InitialCapital">Starting cash.</param>
/// <param name="SlippageBasisPoints">Slippage charged on fills.</param>
/// <param name="CommissionPerShare">Commission per share; zero for none.</param>
/// <param name="CommissionMinimum">Minimum commission per order.</param>
/// <param name="CorporateActions">Where corporate actions came from.</param>
/// <param name="FillCount">Fills in the recorded run.</param>
/// <param name="TrialCount">Distinct variants counted for the definition; null when the count cannot be read.</param>
/// <param name="ProviderAgreement">What a recorded source comparison with the same settings showed, or that there is none.</param>
/// <param name="Reproduction">What the latest completed re-run showed.</param>
/// <param name="ReproductionCheckedAt">When that re-run was made.</param>
/// <param name="NotRetained">What the record does not hold, so the run cannot show it.</param>
/// <param name="PromotionNote">Why the run can never be promoted.</param>
public sealed record StrategyBuilderPublicationFacts(
    string Dataset,
    string? DatasetIdentity,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<string> Symbols,
    decimal InitialCapital,
    decimal SlippageBasisPoints,
    decimal CommissionPerShare,
    decimal CommissionMinimum,
    StrategyBuilderCorporateActionSource CorporateActions,
    int FillCount,
    int? TrialCount,
    string ProviderAgreement,
    StrategyBuilderReproductionState Reproduction,
    DateTimeOffset? ReproductionCheckedAt,
    IReadOnlyList<string> NotRetained,
    string PromotionNote);

/// <summary>Whether one recorded backtest is, or can be, in strategy history.</summary>
/// <param name="Status">Where it stands.</param>
/// <param name="EvidenceId">The recorded backtest.</param>
/// <param name="Facts">What the run rests on; null when nothing was found.</param>
/// <param name="RunId">The run in strategy history, when there is one.</param>
/// <param name="Error">Why it cannot be added.</param>
/// <param name="AlreadyPublished">True when a request to add it found it already there.</param>
public sealed record StrategyBuilderPublication(
    StrategyBuilderPublicationStatus Status,
    string EvidenceId,
    StrategyBuilderPublicationFacts? Facts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    bool AlreadyPublished = false);
