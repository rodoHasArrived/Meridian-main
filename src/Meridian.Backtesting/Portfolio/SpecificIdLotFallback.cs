namespace Meridian.Backtesting.Portfolio;

/// <summary>Why a specific-identification close was relieved first-in-first-out.</summary>
internal enum SpecificIdFallbackReason
{
    /// <summary>The closing fill carried no <see cref="FillEvent.TargetLotId"/>.</summary>
    NoTargetLotId,

    /// <summary>The nominated lot is not open on the side being closed.</summary>
    TargetLotNotOpen,
}

/// <summary>
/// One closing fill under <see cref="LotSelectionMethod.SpecificId"/> that the simulated
/// portfolio relieved FIFO because it named no open lot. Disclosed on the backtest result as
/// <c>lot-specific-id-fallback-fifo</c>.
/// </summary>
internal sealed record SpecificIdLotFallback(
    string AccountId,
    string Symbol,
    Guid CloseFillId,
    DateTimeOffset ClosedAt,
    SpecificIdFallbackReason Reason);
