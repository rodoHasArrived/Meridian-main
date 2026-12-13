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
 * MODIFICATION NOTICE (Meridian, 2026-12-13): ported from QuantConnect/Lean
 * Common/Orders/TimeInForces/DayTimeInForce.cs, IsOrderExpired(Security, Order), at commit
 * ae2f7e1d9e381c3b77f0506757271d1f6d4bcaaf, together with the non-inclusive search of
 * Common/Securities/SecurityExchangeHours.cs GetNextMarketClose(DateTime, bool, bool) that
 * GetLastDailyMarketClose uses. Only the equity/option/future (default) branch and the crypto branch
 * are kept. LEAN's Security, exchange-hours database and local time keeper are replaced by explicit
 * inputs: the order's working time, the time being checked, and the session closes in UTC (one per
 * session, as Meridian scenarios have). Instead of a bool for one instant, the rule returns the
 * instant at which LEAN's IsOrderExpired turns true, which is equivalent and lets the caller decide
 * which bars an order may still fill on. The Forex/CFD 17:00 New York cut-off and the market-on-close
 * extension are not ported: scenarios have neither, and asking for them is refused.
 */

namespace Meridian.Backtesting.Interop;

/// <summary>
/// LEAN's day time-in-force expiry, ported from <c>DayTimeInForce</c> (Apache-2.0). An equity day
/// order expires at the first session close strictly after the time it started working; a crypto day
/// order expires at the next midnight UTC.
/// </summary>
public static class LeanDayTimeInForceRule
{
    public const string UpstreamPath = "Common/Orders/TimeInForces/DayTimeInForce.cs";
    public const string UpstreamCommit = "ae2f7e1d9e381c3b77f0506757271d1f6d4bcaaf";

    /// <summary>
    /// The instant at which LEAN's <c>DayTimeInForce.IsOrderExpired</c> becomes true for an order
    /// that started working at <paramref name="workingTimeUtc"/>, or null when it does not expire
    /// within the closes supplied.
    /// </summary>
    /// <param name="kind">Instrument class; equities, options and futures share LEAN's default branch.</param>
    /// <param name="workingTimeUtc">When the order started working (for LEAN, its submission time).</param>
    /// <param name="sessionClosesUtc">Every session close, in increasing order; one per session.</param>
    public static DateTimeOffset? ExpiresAtUtc(ScenarioInstrumentKind kind, DateTimeOffset workingTimeUtc,
        IReadOnlyList<DateTimeOffset> sessionClosesUtc)
    {
        ArgumentNullException.ThrowIfNull(sessionClosesUtc);
        switch (kind)
        {
            case ScenarioInstrumentKind.Crypto:
                // LEAN: expired = time.Date > orderTime.Date in the exchange's (UTC) time zone,
                // i.e. from the next midnight UTC.
                var orderDate = workingTimeUtc.UtcDateTime.Date;
                return new DateTimeOffset(orderDate.AddDays(1), TimeSpan.Zero);

            case ScenarioInstrumentKind.Equity:
            case ScenarioInstrumentKind.EquityOption:
            case ScenarioInstrumentKind.Future:
                // LEAN: marketClose = GetLastDailyMarketClose(orderTime) searches from the order time
                // non-inclusively, so an order placed exactly at a close (or after it) belongs to the
                // next session; expired = time >= marketClose.
                foreach (var close in sessionClosesUtc)
                {
                    if (close > workingTimeUtc)
                        return close;
                }

                return null;

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "LEAN's day expiry is ported for equities, options, futures and crypto only.");
        }
    }

    /// <summary>LEAN's <c>IsOrderExpired</c> at <paramref name="nowUtc"/>.</summary>
    public static bool IsOrderExpired(ScenarioInstrumentKind kind, DateTimeOffset workingTimeUtc, DateTimeOffset nowUtc,
        IReadOnlyList<DateTimeOffset> sessionClosesUtc)
        => ExpiresAtUtc(kind, workingTimeUtc, sessionClosesUtc) is { } expiry && nowUtc >= expiry;
}
