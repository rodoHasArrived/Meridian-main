/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
 * MODIFICATION NOTICE (Meridian, 2026-12-08): ported from QuantConnect/Lean
 * Common/Orders/Fills/EquityFillModel.cs, StopMarketFill(Security, StopMarketOrder) and
 * StopLimitFill(Security, StopLimitOrder), at commit 0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9.
 * Only the trade-bar price rules are kept. LEAN's Security, OrderEvent, exchange-hours check,
 * stale-data lookup and slippage model are replaced by explicit inputs: the caller passes one trade
 * bar that closes after the order was submitted, and slippage is zero. LEAN's mutable
 * StopTriggered/StopTriggeredTime order state becomes the caller's: once this rule reports a
 * trigger, the caller evaluates later bars with LeanEquityLimitFillRule, which is what LEAN's
 * IsEntirelyAfterStopTriggered branch does. Quantity is always filled in full, as in LEAN.
 */

namespace Meridian.Backtesting.Interop;

/// <summary>
/// LEAN's equity stop rules for one trade bar, ported from <c>EquityFillModel</c> (Apache-2.0).
/// </summary>
internal static class LeanEquityStopFillRule
{
    /// <summary>LEAN source the rules were ported from.</summary>
    public const string UpstreamPath = "Common/Orders/Fills/EquityFillModel.cs";

    /// <summary>
    /// Stop-market: a buy triggers when the high reaches the stop and fills at the stop, or at the
    /// open when the bar opened at or above it (an unfavourable gap). Sells mirror.
    /// </summary>
    public static bool TryFillStopMarket(ScenarioOrderSide side, decimal stopPrice, ScenarioBar tradeBar, out decimal fillPrice)
    {
        fillPrice = 0m;
        switch (side)
        {
            case ScenarioOrderSide.Sell:
                if (tradeBar.Low <= stopPrice)
                {
                    // Unfavorable gap case: if the bar opens below the stop price, fill at open price
                    fillPrice = tradeBar.Open <= stopPrice ? tradeBar.Open : stopPrice;
                    return true;
                }

                break;

            case ScenarioOrderSide.Buy:
                if (tradeBar.High >= stopPrice)
                {
                    // Unfavorable gap case: if the bar opens above the stop price, fill at open price
                    fillPrice = tradeBar.Open >= stopPrice ? tradeBar.Open : stopPrice;
                    return true;
                }

                break;
        }

        return false;
    }

    /// <summary>
    /// Stop-limit on the bar that triggers it. A buy triggers when the high is strictly above the
    /// stop; on that bar it fills only if the bar closes below the limit, at the lower of the high and
    /// the limit (LEAN cannot know whether the low came before the trigger). Sells mirror. Returns
    /// whether the stop triggered; <paramref name="filled"/> says whether the limit leg filled too.
    /// </summary>
    public static bool TriggerStopLimit(ScenarioOrderSide side, decimal stopPrice, decimal limitPrice, ScenarioBar tradeBar,
        out bool filled, out decimal fillPrice)
    {
        filled = false;
        fillPrice = 0m;
        switch (side)
        {
            case ScenarioOrderSide.Buy:
                //-> 1.2 Buy Stop: If Price Above Setpoint, Buy:
                if (tradeBar.High > stopPrice)
                {
                    // Fill the limit order, using closing price of bar:
                    // Note > Can't use minimum price, because no way to be sure minimum wasn't before the stop triggered.
                    if (tradeBar.Close < limitPrice)
                    {
                        filled = true;
                        fillPrice = Math.Min(tradeBar.High, limitPrice);
                    }

                    return true;
                }

                break;

            case ScenarioOrderSide.Sell:
                //-> 1.1 Sell Stop: If Price below setpoint, Sell:
                if (tradeBar.Low < stopPrice)
                {
                    // Fill the limit order, using minimum price of the bar
                    // Note > Can't use minimum price, because no way to be sure minimum wasn't before the stop triggered.
                    if (tradeBar.Close > limitPrice)
                    {
                        filled = true;
                        fillPrice = Math.Max(tradeBar.Low, limitPrice);
                    }

                    return true;
                }

                break;
        }

        return false;
    }
}
