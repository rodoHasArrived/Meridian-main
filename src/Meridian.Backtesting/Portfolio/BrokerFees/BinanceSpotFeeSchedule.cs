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
*/

// Modified by Meridian: project the default spot branches onto an explicit base/quote pair.
using Meridian.Backtesting.Interop;

namespace Meridian.Backtesting.Portfolio.BrokerFees;

public sealed class BinanceSpotFeeSchedule : IBrokerFeeSchedule
{
    // Both default LEAN tier-one rates are 0.001. Custom rates and discounts are outside this model.
    private const decimal FeeRate = 0.001m;

    public string Id => "lean.binance.spot-tier1";
    public string Version => "lean-" + Provenance.UpstreamCommit![..12];
    public string DisplayName => "Binance spot tier one (LEAN)";
    public ExternalComponentDescriptor Provenance => ExternalComponentCatalog.BinanceSpotFees;

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.InstrumentClass != FeeInstrumentClass.Crypto || request.ContractMultiplier != 1m || request.IsMultiLeg)
            return BrokerFeeOutcome.Unsupported(this, "Only single-leg spot trades in base-asset units are supported.");
        if (string.IsNullOrWhiteSpace(request.BaseCurrency) || string.IsNullOrWhiteSpace(request.QuoteCurrency) ||
            !request.BaseCurrency.All(char.IsAsciiLetterOrDigit) || !request.QuoteCurrency.All(char.IsAsciiLetterOrDigit) ||
            string.Equals(request.BaseCurrency, request.QuoteCurrency, StringComparison.OrdinalIgnoreCase))
            return BrokerFeeOutcome.Unsupported(this, "Supply distinct base and quote currency codes.");
        if (request.Quantity <= 0 || request.Price <= 0 || !Enum.IsDefined(request.Side))
            return BrokerFeeOutcome.Unsupported(this, "Positive quantity, price and a valid order side are required.");

        try
        {
            // LEAN charges in the received asset. For a sell, Price is the bid or the limit price.
            var buying = request.Side == FeeOrderSide.Buy;
            var amount = buying ? request.Quantity * FeeRate : request.Price * request.Quantity * FeeRate;
            if (amount == 0)
                return BrokerFeeOutcome.Unsupported(this, "Fee is below decimal precision.");
            return BrokerFeeOutcome.Charged(this, amount, (buying ? request.BaseCurrency : request.QuoteCurrency).ToUpperInvariant());
        }
        catch (OverflowException)
        {
            return BrokerFeeOutcome.Unsupported(this, "Spot order value exceeds decimal range.");
        }
    }
}
