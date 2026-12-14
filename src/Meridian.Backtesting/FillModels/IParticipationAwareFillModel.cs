using Meridian.Domain.Events;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// A bar fill model that can be limited to the traded volume still left on the bar after
/// other working orders have taken their share. The engine uses it so that several resting
/// orders in one symbol share a single participation cap instead of each taking the whole cap.
/// </summary>
internal interface IParticipationAwareFillModel : IFillModel
{
    /// <summary>
    /// Attempts to fill <paramref name="order"/> taking no more than
    /// <paramref name="availableVolume"/> shares, in addition to the model's own limits.
    /// </summary>
    OrderFillResult TryFill(Order order, MarketEvent evt, long availableVolume);
}
