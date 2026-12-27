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
*/

// Modified by Meridian: retain only the regular-member crypto tiers and accept explicit USD economics.
using Meridian.Backtesting.Interop;

namespace Meridian.Backtesting.Portfolio.BrokerFees;

public sealed class PublicCryptoFeeSchedule : IBrokerFeeSchedule
{
    private const decimal CryptoPercentFee = 0.0125m;

    public string Id => "lean.public.crypto";
    public string Version => "lean-" + Provenance.UpstreamCommit![..12];
    public string DisplayName => "Public.com regular-member USD crypto estimate (LEAN)";
    public ExternalComponentDescriptor Provenance => ExternalComponentCatalog.PublicCryptoFees;

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.InstrumentClass != FeeInstrumentClass.Crypto || request.IsMultiLeg ||
            !string.Equals(request.QuoteCurrency, "USD", StringComparison.OrdinalIgnoreCase))
            return BrokerFeeOutcome.Unsupported(this, "The schedule requires a single crypto order quoted in USD.");
        if (request.Price <= 0 || request.Quantity <= 0 || request.ContractMultiplier <= 0)
            return BrokerFeeOutcome.Unsupported(this, "Price, quantity and unit multiplier must be positive.");

        try
        {
            var amount = request.Price * request.ContractMultiplier * request.Quantity;
            if (amount == 0)
                return BrokerFeeOutcome.Unsupported(this, "USD notional is below decimal precision.");
            return BrokerFeeOutcome.Charged(this, GetCryptoFee(amount), "USD");
        }
        catch (OverflowException)
        {
            return BrokerFeeOutcome.Unsupported(this, "USD notional exceeds decimal range.");
        }
    }

    private static decimal GetCryptoFee(decimal orderAmount)
    {
        if (orderAmount <= 10m)
        {
            return 0.49m;
        }
        if (orderAmount <= 25m)
        {
            return 0.69m;
        }
        if (orderAmount <= 50m)
        {
            return 1.19m;
        }
        if (orderAmount <= 100m)
        {
            return 1.69m;
        }
        if (orderAmount <= 250m)
        {
            return 3.29m;
        }
        if (orderAmount <= 500m)
        {
            return 6.29m;
        }
        return orderAmount * CryptoPercentFee;
    }
}
