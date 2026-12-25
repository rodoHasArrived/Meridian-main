using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Metrics;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.FSharp.Trading;
using Meridian.Platform.Scheduling;
using Meridian.Storage.Ledger;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;

namespace Meridian.Backtesting.Engine;

public sealed partial class BacktestEngine
{
    /// <summary>
    /// Discloses specific-identification closes relieved FIFO because they named no open lot. The
    /// FIFO relief stands, so realized P&amp;L, holding periods and remaining basis are those of the
    /// oldest lots rather than of lots the strategy chose.
    /// </summary>
    internal static BiasDisclosureReport WithSpecificIdLotFallbackDisclosure(
        BiasDisclosureReport disclosure,
        IReadOnlyList<SpecificIdLotFallback> fallbacks)
    {
        if (fallbacks.Count == 0)
            return disclosure;

        const int maximumListed = 10;
        var symbols = fallbacks.Select(static fallback => fallback.Symbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var missingTarget = fallbacks.Count(static fallback => fallback.Reason == SpecificIdFallbackReason.NoTargetLotId);
        var targetNotOpen = fallbacks.Count - missingTarget;
        var item = new BiasDisclosureItem(
            SpecificIdLotFallbackDisclosureCode,
            BiasSeverity.Caution,
            $"{fallbacks.Count} SpecificId close(s) relieved FIFO",
            FormattableString.Invariant(
                $"The account relieves lots by specific identification, but {missingTarget} close(s) named no lot and {targetNotOpen} named a lot that was not open, ")
            + $"so the oldest lots were relieved instead for: {string.Join(", ", symbols.Take(maximumListed))}{(symbols.Length > maximumListed ? ", …" : string.Empty)}. "
            + "Realized P&L, holding periods and remaining cost basis reflect FIFO relief, not the lots the strategy intended.");
        return disclosure with
        {
            Items = disclosure.Items.Append(item).OrderByDescending(static entry => entry.Severity).ToList()
        };
    }
}
