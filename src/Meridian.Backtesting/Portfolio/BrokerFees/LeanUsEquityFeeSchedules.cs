/*
 * Portions of this file are derived from QuantConnect LEAN
 * (https://github.com/QuantConnect/Lean, commit 8d37eb82315f2c806a82cf467a72e335c78bdda8):
 *   Common/Orders/Fees/WolverineFeeModel.cs
 *   Common/Orders/Fees/AxosFeeModel.cs
 *   Common/Orders/Fees/RBIFeeModel.cs
 *   Common/Orders/Fees/TDAmeritradeFeeModel.cs
 *   Common/Orders/Fees/ExanteFeeModel.cs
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
 * MODIFIED BY MERIDIAN (2026-12-16): the default rates and branch rules were kept; LEAN's
 * Security/Order/OrderFeeParameters inputs were replaced by Meridian's explicit BrokerFeeRequest.
 * LEAN's per-share models (Wolverine, Axos, RBI) charge every security type; Meridian ports only
 * the US-equity reading, where "per share" is what the rate means, and returns an explicit
 * unsupported outcome elsewhere. Exante's forex branch (needs a USD conversion) and its non-US
 * equity branch (charges on Order.Price, which is not the fill price for market orders) are not
 * ported. Branches LEAN throws on return an unsupported outcome. See
 * docs/integrations/external-engine-interop.md (batch 6) for the provenance record.
 */

using Meridian.Backtesting.Interop;

namespace Meridian.Backtesting.Portfolio.BrokerFees;

internal static class LeanUsEquityFeeProvenance
{
    public static ExternalComponentDescriptor For(string upstreamFile)
        => ExternalComponentCatalog.LeanUsEquityFeeModels with { UpstreamPath = upstreamFile };

    public static string Version => "lean-" + ExternalComponentCatalog.LeanUsEquityFeeModels.UpstreamCommit![..12];

    public static bool IsUsMarket(BrokerFeeRequest request)
        => string.Equals(request.Market, "usa", StringComparison.OrdinalIgnoreCase);

    public static bool IsUsd(BrokerFeeRequest request)
        => string.Equals(request.QuoteCurrency, "USD", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A flat USD charge per share for US equities, as LEAN's Wolverine, Axos and RBI models apply it
/// (<c>feesPerShare × |quantity|</c>, no minimum, no cap).
/// </summary>
public sealed class LeanPerShareUsEquityFeeSchedule : IBrokerFeeSchedule
{
    private readonly decimal _feePerShare;
    private readonly string _brokerName;

    private LeanPerShareUsEquityFeeSchedule(string id, string brokerName, decimal feePerShare, string upstreamFile)
    {
        Id = id;
        _brokerName = brokerName;
        _feePerShare = feePerShare;
        Provenance = LeanUsEquityFeeProvenance.For(upstreamFile);
    }

    /// <summary>LEAN <c>WolverineFeeModel</c> default: USD 0.005 per share.</summary>
    public static LeanPerShareUsEquityFeeSchedule Wolverine() =>
        new("lean.wolverine", "Wolverine Execution Services", 0.005m, "Common/Orders/Fees/WolverineFeeModel.cs");

    /// <summary>LEAN <c>AxosFeeModel</c> default: USD 0.0035 per share.</summary>
    public static LeanPerShareUsEquityFeeSchedule Axos() =>
        new("lean.axos", "Axos Clearing", 0.0035m, "Common/Orders/Fees/AxosFeeModel.cs");

    /// <summary>LEAN <c>RBIFeeModel</c> default: USD 0.005 per share.</summary>
    public static LeanPerShareUsEquityFeeSchedule Rbi() =>
        new("lean.rbi", "RBI Securities", 0.005m, "Common/Orders/Fees/RBIFeeModel.cs");

    public string Id { get; }
    public string Version => LeanUsEquityFeeProvenance.Version;
    public string DisplayName => $"{_brokerName} (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; }

    /// <summary>The per-share rate, for disclosure.</summary>
    public decimal FeePerShare => _feePerShare;

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.InstrumentClass != FeeInstrumentClass.Equity)
            return BrokerFeeOutcome.Unsupported(this, $"Meridian ported only the US-equity reading of LEAN's {_brokerName} per-share model, not {request.InstrumentClass}.");
        if (!LeanUsEquityFeeProvenance.IsUsMarket(request) || !LeanUsEquityFeeProvenance.IsUsd(request))
            return BrokerFeeOutcome.Unsupported(this, $"The {_brokerName} schedule prices US equities quoted in USD only.");
        if (request.Quantity <= 0)
            return BrokerFeeOutcome.Unsupported(this, "Quantity must be positive.");
        return BrokerFeeOutcome.Charged(this, _feePerShare * request.Quantity, "USD");
    }
}

/// <summary>
/// TD Ameritrade as modelled by LEAN's <c>TDAmeritradeFeeModel</c>: US equities free, US equity
/// options USD 0.65 per contract. LEAN throws for every other security type, including index options.
/// </summary>
public sealed class TdAmeritradeFeeSchedule : IBrokerFeeSchedule
{
    private const decimal OptionFeePerContract = 0.65m;

    public string Id => "lean.td-ameritrade";
    public string Version => LeanUsEquityFeeProvenance.Version;
    public string DisplayName => "TD Ameritrade (from LEAN, legacy schedule)";
    public ExternalComponentDescriptor Provenance { get; } = LeanUsEquityFeeProvenance.For("Common/Orders/Fees/TDAmeritradeFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!LeanUsEquityFeeProvenance.IsUsMarket(request) || !LeanUsEquityFeeProvenance.IsUsd(request))
            return BrokerFeeOutcome.Unsupported(this, "The TD Ameritrade schedule prices US securities quoted in USD only.");
        if (request.Quantity <= 0)
            return BrokerFeeOutcome.Unsupported(this, "Quantity must be positive.");
        return request.InstrumentClass switch
        {
            FeeInstrumentClass.Equity => BrokerFeeOutcome.Charged(this, 0m, "USD"),
            FeeInstrumentClass.EquityOption => BrokerFeeOutcome.Charged(this, OptionFeePerContract * request.Quantity, "USD"),
            _ => BrokerFeeOutcome.Unsupported(this, $"LEAN's TD Ameritrade model does not price {request.InstrumentClass}.")
        };
    }
}

/// <summary>
/// The US branches of LEAN's <c>ExanteFeeModel</c>: US equities USD 0.02 per share, US equity and
/// index options USD 1.50 per contract, futures and futures options USD 1.50 per order.
/// </summary>
public sealed class ExanteUsFeeSchedule : IBrokerFeeSchedule
{
    private const decimal UsEquityPerShare = 0.02m;
    private const decimal UsOptionPerContract = 1.5m;
    private const decimal FuturePerOrder = 1.5m;

    public string Id => "lean.exante.us";
    public string Version => LeanUsEquityFeeProvenance.Version;
    public string DisplayName => "Exante, US markets (from LEAN)";
    public ExternalComponentDescriptor Provenance { get; } = LeanUsEquityFeeProvenance.For("Common/Orders/Fees/ExanteFeeModel.cs");

    public BrokerFeeOutcome Quote(BrokerFeeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Quantity <= 0)
            return BrokerFeeOutcome.Unsupported(this, "Quantity must be positive.");
        switch (request.InstrumentClass)
        {
            case FeeInstrumentClass.Equity:
                if (!LeanUsEquityFeeProvenance.IsUsMarket(request))
                    return BrokerFeeOutcome.Unsupported(this, "LEAN charges non-US Exante equities on the order's price rather than its fill price; Meridian did not port that branch.");
                return BrokerFeeOutcome.Charged(this, UsEquityPerShare * request.Quantity, "USD");
            case FeeInstrumentClass.EquityOption:
            case FeeInstrumentClass.IndexOption:
                if (!LeanUsEquityFeeProvenance.IsUsMarket(request))
                    return BrokerFeeOutcome.Unsupported(this, "LEAN's Exante model has no option fee outside the US.");
                return BrokerFeeOutcome.Charged(this, UsOptionPerContract * request.Quantity, "USD");
            case FeeInstrumentClass.Future:
            case FeeInstrumentClass.FutureOption:
                return BrokerFeeOutcome.Charged(this, FuturePerOrder, "USD");
            case FeeInstrumentClass.Forex:
                return BrokerFeeOutcome.Unsupported(this, "LEAN's Exante forex fee needs a USD value of the order; Meridian did not port that branch.");
            default:
                return BrokerFeeOutcome.Unsupported(this, $"LEAN's Exante model does not price {request.InstrumentClass}.");
        }
    }
}
