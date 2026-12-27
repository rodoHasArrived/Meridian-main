namespace Meridian.Execution.Sdk;

/// <summary>
/// Order-quantity rule shared by the OMS, the intervention preview and the portfolio read
/// models, so every component answers "how much of this order has not filled?" the same way.
/// </summary>
public static class OrderQuantities
{
    /// <summary>
    /// The ordered quantity that has not filled, never below zero. An order the broker reports as
    /// filled beyond its quantity has nothing left to work, so the excess is not counted as
    /// remaining.
    /// </summary>
    /// <remarks>
    /// Both arguments are unsigned order quantities, as <see cref="OrderState"/> carries them. This
    /// is not the kill switch's reducing-order sum, which counts an over-filled order's excess, and
    /// it does not decide whether a remainder is still working: read
    /// <see cref="OrderStatusFacts.IsWorking"/> for that. A fully filled order yields a plain
    /// <c>0</c> whatever scale its quantities carry (<c>100.00 - 100.00</c> is <c>0</c>, not
    /// <c>0.00</c>). The execution journal and the Interactive Brokers adapter keep the difference's
    /// own scale in the values they retain and report, so they do not call this.
    /// </remarks>
    public static decimal Unfilled(decimal quantity, decimal filledQuantity) =>
        Math.Max(0m, quantity - filledQuantity);
}
