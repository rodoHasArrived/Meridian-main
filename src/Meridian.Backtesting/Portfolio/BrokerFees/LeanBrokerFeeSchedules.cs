/*
 * Portions of this file are derived from QuantConnect LEAN
 * (https://github.com/QuantConnect/Lean, commit 0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9):
 *   Common/Orders/Fees/InteractiveBrokersFeeModel.cs
 *   Common/Orders/Fees/CharlesSchwabFeeModel.cs
 *   Common/Orders/Fees/TradeStationFeeModel.cs
 *   Common/Orders/Fees/TastytradeFeeModel.cs
 *   Common/Orders/Fees/WebullFeeModel.cs
 *   Common/Orders/Fees/AlpacaFeeModel.cs
 *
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
 * MODIFIED BY MERIDIAN (2026-12-07): the rate tables and branch rules were kept; the LEAN
 * Security/Order/OrderFeeParameters inputs were replaced by Meridian's explicit
 * BrokerFeeRequest; branches LEAN throws on, and branches Meridian has not ported (IBKR futures
 * and futures options, IBKR CFDs), return an explicit unsupported outcome instead of a fee;
 * Tastytrade's position-effect lookup takes the caller's IsOpeningTrade instead of reading
 * holdings. See docs/integrations/external-engine-interop.md for the full provenance record.
 */

using Meridian.Backtesting.Interop;

namespace Meridian.Backtesting.Portfolio.BrokerFees;

internal static class LeanFeeProvenance
{
    public const string LeanCommit = "0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9";

    public static ExternalComponentDescriptor For(string upstreamFile)
        => ExternalComponentCatalog.LeanFeeModels with { UpstreamPath = upstreamFile };
}

/// <summary>
/// IBKR Pro Fixed pricing as modelled by LEAN's <c>InteractiveBrokersFeeModel</c>: US and India
/// equities, US equity and index options by monthly contract tier, and FX by monthly volume tier.
/// </summary>
public sealed class InteractiveBrokersFixedFeeSchedule : IBrokerFeeSchedule
{
    private readonly decimal _forexCommissionRate;
    private readonly decimal _forexMinimumOrderFee;
    private readonly decimal _monthlyOptionsContracts;

    /// <param name="monthlyForexTradeAmountInUsd">Monthly FX dollar volume, which selects the FX tier.</param>
    /// <param name="monthlyOptionsContracts">Monthly options contracts, which selects the options tier.</param>
    public InteractiveBrokersFixedFeeSchedule(decimal monthlyForexTradeAmountInUsd = 0m, decimal monthlyOptionsContracts = 0m)
    {
        const decimal bp = 0.0001m;
        (_forexCommissionRate, _forexMinimumOrderFee) = monthlyForexTradeAmountInUsd switch
        {
            <= 1_000_000_000m => (0.20m * bp, 2.00m),
            <= 2_000_000_000m => (0.15m * bp, 1.50m),
            <= 5_000_000_000m => (0.10m * bp, 1.25m),
            _ => (0.08m * bp, 1.00m)
        };
        _monthlyOptionsContracts = monthlyOptionsContracts;
    }

    public string Id => "lean.interactive-brokers.fixed";
    public string Version => "lean-" + LeanFeeProvenance.LeanCommit[..12];
    public string DisplayName => "Interactive Brokers Pro Fixed (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanFeeProvenance.For("Common/Orders/Fees/InteractiveBrokersFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Quantity <= 0)
            return BrokerFeeOutcome.Unsupported(this, "Quantity must be positive.");
        var market = request.Market.ToLowerInvariant();

        switch (request.InstrumentClass)
        {
            case FeeInstrumentClass.Forex:
                {
                    // IB FX fees are charged in USD on the USD value of the order.
                    if (!string.Equals(request.QuoteCurrency, "USD", StringComparison.OrdinalIgnoreCase))
                    {
                        return BrokerFeeOutcome.Unsupported(this,
                            "FX orders quoted outside USD need a USD conversion rate, which this schedule does not take.");
                    }

                    var fee = Math.Abs(_forexCommissionRate * request.TradeValue);
                    return BrokerFeeOutcome.Charged(this, Math.Max(_forexMinimumOrderFee, fee), "USD");
                }

            case FeeInstrumentClass.EquityOption:
            case FeeInstrumentClass.IndexOption:
                {
                    if (market != "usa")
                        return BrokerFeeOutcome.Unsupported(this, $"Options are only priced for the usa market, not '{request.Market}'.");
                    return BrokerFeeOutcome.Charged(this, OptionsCommission(request.Quantity, request.Price), "USD");
                }

            case FeeInstrumentClass.Equity:
                {
                    (string Currency, decimal FeePerShare, decimal MinimumFee, decimal MaximumFeeRate) equityFee;
                    switch (market)
                    {
                        case "usa":
                            equityFee = ("USD", 0.005m, 1m, 0.01m);
                            break;
                        case "india":
                            equityFee = ("INR", 0.01m, 6m, 20m);
                            break;
                        default:
                            return BrokerFeeOutcome.Unsupported(this, $"Equities are only priced for usa and india, not '{request.Market}'.");
                    }

                    if (!string.Equals(request.QuoteCurrency, equityFee.Currency, StringComparison.OrdinalIgnoreCase))
                    {
                        return BrokerFeeOutcome.Unsupported(this,
                            $"{request.Market} equities are charged in {equityFee.Currency}; the price is quoted in {request.QuoteCurrency}.");
                    }

                    // The maximum per order is a rate of the trade value in the fee currency.
                    var tradeFee = equityFee.FeePerShare * request.Quantity;
                    var maximumPerOrder = equityFee.MaximumFeeRate * request.TradeValue;
                    if (tradeFee < equityFee.MinimumFee)
                    {
                        // IBKR Pro Fixed charges the US maximum per order when it is below the minimum per order.
                        tradeFee = market == "usa" ? Math.Min(equityFee.MinimumFee, maximumPerOrder) : equityFee.MinimumFee;
                    }
                    else if (tradeFee > maximumPerOrder)
                    {
                        tradeFee = maximumPerOrder;
                    }

                    return BrokerFeeOutcome.Charged(this, Math.Abs(tradeFee), equityFee.Currency);
                }

            case FeeInstrumentClass.Future:
            case FeeInstrumentClass.FutureOption:
                return BrokerFeeOutcome.Unsupported(this,
                    "IBKR futures and futures-option tables have not been ported; no fee is assumed.");
            case FeeInstrumentClass.Cfd:
                return BrokerFeeOutcome.Unsupported(this, "IBKR CFD pricing has not been ported; no fee is assumed.");
            default:
                return BrokerFeeOutcome.Unsupported(this, $"{request.InstrumentClass} is not priced by this schedule.");
        }
    }

    private decimal OptionsCommission(decimal orderSize, decimal premium)
    {
        decimal commissionRate;
        if (_monthlyOptionsContracts <= 10_000m)
            commissionRate = premium >= 0.1m ? 0.65m : (0.05m <= premium && premium < 0.1m ? 0.5m : 0.25m);
        else if (_monthlyOptionsContracts <= 50_000m)
            commissionRate = premium >= 0.05m ? 0.5m : 0.25m;
        else if (_monthlyOptionsContracts <= 100_000m)
            commissionRate = 0.25m;
        else
            commissionRate = 0.15m;
        return Math.Max(orderSize * commissionRate, 1.0m);
    }
}

/// <summary>Charles Schwab as modelled by LEAN: options per contract, everything else free.</summary>
public sealed class CharlesSchwabFeeSchedule : IBrokerFeeSchedule
{
    private const decimal OptionIndexFee = 1m;
    private const decimal OptionFee = 0.65m;

    public string Id => "lean.charles-schwab";
    public string Version => "lean-" + LeanFeeProvenance.LeanCommit[..12];
    public string DisplayName => "Charles Schwab (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanFeeProvenance.For("Common/Orders/Fees/CharlesSchwabFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.InstrumentClass switch
        {
            FeeInstrumentClass.IndexOption => BrokerFeeOutcome.Charged(this, request.Quantity * OptionIndexFee, "USD"),
            FeeInstrumentClass.EquityOption => BrokerFeeOutcome.Charged(this, request.Quantity * OptionFee, "USD"),
            FeeInstrumentClass.FutureOption => BrokerFeeOutcome.Charged(this, 0m, "USD"),
            FeeInstrumentClass.Equity => BrokerFeeOutcome.Charged(this, 0m, "USD"),
            _ => BrokerFeeOutcome.Unsupported(this, $"LEAN's Schwab model does not describe {request.InstrumentClass} pricing.")
        };
    }
}

/// <summary>TradeStation as modelled by LEAN, for US or non-US resident accounts.</summary>
public sealed class TradeStationFeeSchedule(bool usResident = true) : IBrokerFeeSchedule
{
    private const decimal EquityOptionFee = 0.6m;
    private const decimal IndexOptionFee = 1m;
    private const decimal FuturesFee = 1.5m;

    private decimal CommissionPerTrade => usResident ? 0m : 5.0m;

    public string Id => usResident ? "lean.tradestation.us-resident" : "lean.tradestation.non-us-resident";
    public string Version => "lean-" + LeanFeeProvenance.LeanCommit[..12];
    public string DisplayName => usResident ? "TradeStation, US resident (from LEAN)" : "TradeStation, non-US resident (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanFeeProvenance.For("Common/Orders/Fees/TradeStationFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.InstrumentClass switch
        {
            FeeInstrumentClass.EquityOption => BrokerFeeOutcome.Charged(this, CommissionPerTrade + request.Quantity * EquityOptionFee, "USD"),
            FeeInstrumentClass.IndexOption => BrokerFeeOutcome.Charged(this, CommissionPerTrade + request.Quantity * IndexOptionFee, "USD"),
            FeeInstrumentClass.Future => BrokerFeeOutcome.Charged(this, request.Quantity * FuturesFee, "USD"),
            FeeInstrumentClass.Equity => BrokerFeeOutcome.Charged(this, CommissionPerTrade, "USD"),
            _ => BrokerFeeOutcome.Unsupported(this, $"LEAN's TradeStation model does not describe {request.InstrumentClass} pricing.")
        };
    }
}

/// <summary>Tastytrade as modelled by LEAN: options and futures options charge only to open.</summary>
public sealed class TastytradeFeeSchedule : IBrokerFeeSchedule
{
    private const decimal OptionFeeOpen = 1m;
    private const decimal FutureFee = 1.25m;
    private const decimal FutureOptionFeeOpen = 2.5m;

    public string Id => "lean.tastytrade";
    public string Version => "lean-" + LeanFeeProvenance.LeanCommit[..12];
    public string DisplayName => "Tastytrade (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanFeeProvenance.For("Common/Orders/Fees/TastytradeFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        switch (request.InstrumentClass)
        {
            case FeeInstrumentClass.EquityOption:
            case FeeInstrumentClass.IndexOption:
            case FeeInstrumentClass.FutureOption:
                if (request.IsOpeningTrade is not { } opening)
                {
                    return BrokerFeeOutcome.Unsupported(this,
                        "Tastytrade charges options only to open; say whether the order opens or closes a position.");
                }

                var rate = request.InstrumentClass == FeeInstrumentClass.FutureOption ? FutureOptionFeeOpen : OptionFeeOpen;
                return BrokerFeeOutcome.Charged(this, opening ? request.Quantity * rate : 0m, "USD");
            case FeeInstrumentClass.Future:
                return BrokerFeeOutcome.Charged(this, request.Quantity * FutureFee, "USD");
            case FeeInstrumentClass.Equity:
                return BrokerFeeOutcome.Charged(this, 0m, "USD");
            default:
                return BrokerFeeOutcome.Unsupported(this, $"LEAN's Tastytrade model does not describe {request.InstrumentClass} pricing.");
        }
    }
}

/// <summary>Webull as modelled by LEAN: equities and equity options free; index options per contract plus exchange fee.</summary>
public sealed class WebullFeeSchedule : IBrokerFeeSchedule
{
    private const decimal WebullIndexOptionContractFee = 0.50m;

    public string Id => "lean.webull";
    public string Version => "lean-" + LeanFeeProvenance.LeanCommit[..12];
    public string DisplayName => "Webull (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanFeeProvenance.For("Common/Orders/Fees/WebullFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        switch (request.InstrumentClass)
        {
            case FeeInstrumentClass.IndexOption:
                var underlying = request.Underlying?.ToUpperInvariant() ?? string.Empty;
                var exchangeFee = IndexOptionExchangeFee(underlying, request.Price, request.Quantity, request.IsMultiLeg);
                return BrokerFeeOutcome.Charged(this, request.Quantity * (exchangeFee + WebullIndexOptionContractFee), "USD");
            case FeeInstrumentClass.Equity:
            case FeeInstrumentClass.EquityOption:
                return BrokerFeeOutcome.Charged(this, 0m, "USD");
            default:
                return BrokerFeeOutcome.Unsupported(this, $"LEAN's Webull model does not describe {request.InstrumentClass} pricing.");
        }
    }

    private static decimal IndexOptionExchangeFee(string underlying, decimal price, decimal quantity, bool isMultiLeg)
        => underlying switch
        {
            "SPX" => price < 1m ? 0.57m : 0.66m,
            "SPXW" => price < 1m ? 0.50m : 0.59m,
            "VIX" or "VIXW" => price switch
            {
                <= 0.10m => 0.10m,
                <= 0.99m => 0.25m,
                <= 1.99m => 0.40m,
                _ => 0.45m
            },
            "XSP" => quantity < 10m ? 0.00m : 0.07m,
            "DJX" => 0.18m,
            "NDX" or "NDXP" => isMultiLeg
                ? (price < 25m ? 0.65m : 0.90m)
                : (price < 25m ? 0.50m : 0.75m),
            _ => 0m
        };
}

/// <summary>
/// Alpaca as modelled by LEAN: equities free; crypto maker/taker, charged in the base currency
/// on buys and in the quote currency on sells.
/// </summary>
public sealed class AlpacaFeeSchedule : IBrokerFeeSchedule
{
    public const decimal MakerCryptoFee = 0.0015m;
    public const decimal TakerCryptoFee = 0.0025m;

    public string Id => "lean.alpaca";
    public string Version => "lean-" + LeanFeeProvenance.LeanCommit[..12];
    public string DisplayName => "Alpaca (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanFeeProvenance.For("Common/Orders/Fees/AlpacaFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.InstrumentClass != FeeInstrumentClass.Crypto)
            return BrokerFeeOutcome.Charged(this, 0m, "USD");

        var fee = request.IsMakerOrder ? MakerCryptoFee : TakerCryptoFee;
        if (request.Side == FeeOrderSide.Buy)
        {
            if (string.IsNullOrWhiteSpace(request.BaseCurrency))
            {
                return BrokerFeeOutcome.Unsupported(this,
                    "Alpaca charges crypto buys in the base currency; give the pair's base currency.");
            }

            // Base currency, deducted from what was bought.
            return BrokerFeeOutcome.Charged(this, request.Quantity * fee, request.BaseCurrency.ToUpperInvariant());
        }

        return BrokerFeeOutcome.Charged(this, request.TradeValue * fee, request.QuoteCurrency.ToUpperInvariant());
    }
}
