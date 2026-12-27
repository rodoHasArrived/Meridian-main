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
 * Common/Orders/Fills/EquityFillModel.cs, private LimitFill(Security, Order, decimal), at commit
 * 0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9. Only the trade-bar price rule is kept. LEAN's Security,
 * OrderEvent, exchange-hours check and stale-data lookup (GetBestEffortTradeBar) are replaced by
 * explicit inputs: the caller passes the one trade bar that closes after the order was submitted,
 * and the caller is responsible for never passing a bar at or before the submission time. Cancelled
 * orders and closed exchanges are the caller's concern. Quantity is always filled in full, as in
 * LEAN. The rule returns a price or "no fill" instead of mutating an OrderEvent.
 */

namespace Meridian.Backtesting.Interop;

/// <summary>
/// LEAN's equity limit-fill rule for one trade bar, ported from <c>EquityFillModel.LimitFill</c>
/// (Apache-2.0). A buy limit fills only when the bar trades strictly below the limit; it fills at
/// the open when the bar opens below the limit (a favourable gap), otherwise at the limit. A sell is
/// symmetric. A bar that only touches the limit does not fill.
/// </summary>
internal static class LeanEquityLimitFillRule
{
    /// <summary>LEAN source the rule was ported from.</summary>
    public const string UpstreamPath = "Common/Orders/Fills/EquityFillModel.cs";

    /// <summary>Returns true and the fill price when the order fills on <paramref name="tradeBar"/>.</summary>
    public static bool TryFill(ScenarioOrderSide side, decimal limitPrice, ScenarioBar tradeBar, out decimal fillPrice)
    {
        fillPrice = 0m;
        switch (side)
        {
            case ScenarioOrderSide.Buy:
                if (tradeBar.Low < limitPrice)
                {
                    fillPrice = limitPrice;

                    // Favorable gap case: if the bar opens below the limit price, fill at open price
                    if (tradeBar.Open < limitPrice)
                        fillPrice = tradeBar.Open;
                    return true;
                }

                break;
            case ScenarioOrderSide.Sell:
                if (tradeBar.High > limitPrice)
                {
                    fillPrice = limitPrice;

                    // Favorable gap case: if the bar opens above the limit price, fill at open price
                    if (tradeBar.Open > limitPrice)
                        fillPrice = tradeBar.Open;
                    return true;
                }

                break;
        }

        return false;
    }
}
