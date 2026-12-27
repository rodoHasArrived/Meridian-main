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

    private static BiasDisclosureReport BuildBiasDisclosure(
        BacktestRequest request,
        bool corporateActionsApplied,
        IReadOnlyList<string> missingSecurityMasterSymbols,
        IReadOnlyList<string> inactiveSecurityMasterSymbols,
        DelistingMonitor? delistingMonitor,
        bool storedCorporateActionsApplied = false,
        IReadOnlyList<PortfolioSnapshot>? snapshots = null,
        BarParticipationSummary? participation = null,
        WarmupReplay? warmup = null,
        IReadOnlyList<string>? tickersWithoutOwner = null,
        IReadOnlyList<string>? symbolChangesNotReplayed = null,
        TcaEffectiveSlippage? slippage = null)
    {
        var items = new List<BiasDisclosureItem>();
        var universeIsExplicit = request.Symbols is { Count: > 0 };
        var delistingLiquidations = delistingMonitor?.Liquidations ?? [];

        items.Add(request.FillTiming == FillTiming.SameBar
            ? new BiasDisclosureItem(
                "fill-timing", BiasSeverity.Warning, "Same-bar execution",
                "Orders fill against the same bar that generated the signal. A strategy reacting to a bar's close can trade inside that bar, which is impossible live — results may embed look-ahead bias.")
            : new BiasDisclosureItem(
                "fill-timing", BiasSeverity.Info, "Next-bar execution",
                "Orders placed in reaction to an event are eligible to fill no earlier than the symbol's next event, eliminating same-bar look-ahead."));

        items.Add(request.FillConservatism == FillConservatism.Optimistic
            ? new BiasDisclosureItem(
                "fill-conservatism", BiasSeverity.Warning, "Optimistic limit/stop fills",
                "Limit orders fill on a bare touch of the limit price and triggered stops execute at the bar midpoint, which can beat the stop. Fill rates and prices are flattered relative to live trading.")
            : new BiasDisclosureItem(
                "fill-conservatism", BiasSeverity.Info, "Conservative limit/stop fills",
                "Limit orders require the bar to trade through the limit (a bare touch does not fill) and stop fills are anchored to the worse of the stop and the open, so simulated executions cannot beat prices achievable live."));

        items.Add(LiquidityDisclosure(request.MaxParticipationRate, participation));
        items.Add(SlippageDisclosure(slippage ?? new SlippageTally().Summarize(request, 0)));
        if (request.WarmupFrom is { } warmupFrom)
            items.Add(WarmupReplay.Disclosure(warmupFrom, request.From, warmup));

        items.Add(universeIsExplicit
            ? new BiasDisclosureItem(
                "universe", BiasSeverity.Caution, "Universe fixed by the caller",
                "The symbol list was supplied explicitly. If it was chosen with knowledge of later performance (e.g. today's index members or known winners), the run embeds selection/survivorship bias.")
            : new BiasDisclosureItem(
                "universe", BiasSeverity.Warning, "Universe discovered from local data",
                "The tradeable universe is whatever has data on disk for the period. Unless the dataset includes delisted and acquired names, losers are silently excluded and the run has survivorship bias."));

        if (request.CorporateActionMode == BacktestCorporateActionMode.RawPricesWithCanonicalEvents)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Info, "Raw prices with canonical accounting events",
                "Explicitly unadjusted bars were replayed with frozen effective Security Master dividend and split terms, ex-date receivables and pay-date cash settlement. This snapshot does not establish which announcements were historically known."));
        }
        else if (storedCorporateActionsApplied)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Info, "Corporate-action portfolio accounting",
                "Captured Security Master or supplied actions were applied to positions and cash; prices replayed unadjusted to avoid counting splits and distributions twice. Stored cash distributions use ex-date holdings and are credited on the ex-date; payable-date settlement is not modeled. Security Master revisions are current knowledge, not historical transaction visibility."));
        }
        else if (!request.AdjustForCorporateActions)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Warning, "Corporate-action adjustment disabled",
                "Bar prices are not adjusted for splits or dividends; price jumps around corporate actions will distort signals and returns."));
        }
        else if (!corporateActionsApplied)
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Warning, "Corporate-action adjustment unavailable",
                "Adjustment was requested but no corporate-action adjustment service is configured, so prices replayed unadjusted."));
        }
        else
        {
            items.Add(new BiasDisclosureItem(
                "corporate-actions", BiasSeverity.Warning, "Corporate-action adjusted prices",
                request.CorporateActions.RecordedThroughUtc is { } cutoff
                    ? $"One Security Master record-time cutoff ({cutoff:u}) applies to the whole window. Earlier bars can reflect later actions."
                    : "End-of-period restated prices use current revisions, including corrections recorded after the window."));
        }

        if (missingSecurityMasterSymbols.Count > 0)
        {
            items.Add(new BiasDisclosureItem(
                "security-master-missing", BiasSeverity.Caution, $"{missingSecurityMasterSymbols.Count} symbol(s) missing from Security Master",
                $"No Security Master record for: {string.Join(", ", missingSecurityMasterSymbols.Take(10))}{(missingSecurityMasterSymbols.Count > 10 ? ", …" : string.Empty)}. Corporate-action adjustment and tick-size resolution were unavailable for these symbols."));
        }

        if (tickersWithoutOwner is { Count: > 0 })
        {
            items.Add(new BiasDisclosureItem(
                "security-owner-unknown", BiasSeverity.Caution, $"{tickersWithoutOwner.Count} ticker(s) without a certain owner",
                string.Join(" ", tickersWithoutOwner.Take(10)) + (tickersWithoutOwner.Count > 10 ? " …" : string.Empty)));
        }

        if (symbolChangesNotReplayed is { Count: > 0 })
        {
            items.Add(new BiasDisclosureItem(
                "symbol-change-not-replayed", BiasSeverity.Caution, $"{symbolChangesNotReplayed.Count} stored symbol change(s) needed no event",
                string.Join(" ", symbolChangesNotReplayed.Take(10)) + (symbolChangesNotReplayed.Count > 10 ? " …" : string.Empty)));
        }

        if (inactiveSecurityMasterSymbols.Count > 0)
        {
            items.Add(new BiasDisclosureItem(
                "security-master-inactive", BiasSeverity.Caution, $"{inactiveSecurityMasterSymbols.Count} inactive symbol(s) in universe",
                $"Marked Inactive in the Security Master (delisted or renamed): {string.Join(", ", inactiveSecurityMasterSymbols.Take(10))}{(inactiveSecurityMasterSymbols.Count > 10 ? ", …" : string.Empty)}."));
        }

        if (request.DelistingPolicy == DelistingPolicy.Hold)
        {
            items.Add(new BiasDisclosureItem(
                "delisting-policy", BiasSeverity.Warning, "Delisted positions held at stale marks",
                "Positions in symbols whose data ends mid-run stay open and marked at the last observed price, overstating equity for delisted names."
                + (request.DelistedSymbols is { Count: > 0 } delisted
                    ? $" Symbols recorded as delisted are liquidated instead: {string.Join(", ", delisted.Take(10))}{(delisted.Count > 10 ? ", …" : string.Empty)}."
                    : string.Empty)));
        }

        if (delistingMonitor?.HeldStaleSymbols is { Count: > 0 } heldStale)
        {
            items.Add(new BiasDisclosureItem(
                "delisting-held", BiasSeverity.Warning, $"{heldStale.Count} position(s) held after their data ended",
                $"Data stopped for more than {request.DelistingGraceDays} session(s) while a position was open in: {string.Join(", ", heldStale.Take(10))}{(heldStale.Count > 10 ? ", …" : string.Empty)}. "
                + "The positions stayed open at the last observed price, so equity may be overstated if the names were delisted."));
        }

        if (delistingLiquidations.Count > 0)
        {
            var symbols = delistingLiquidations.Select(static l => l.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            items.Add(new BiasDisclosureItem(
                "delisting-liquidations", BiasSeverity.Caution, $"{symbols.Count} position(s) force-liquidated on data end",
                $"Data ended before the backtest range did for: {string.Join(", ", symbols.Take(10))}{(symbols.Count > 10 ? ", …" : string.Empty)}. Positions were closed at the last observed price (haircut {request.DelistingHaircutPercent:P0}); actual delisting proceeds may differ."));
        }

        if (delistingMonitor is { FailedLiquidationSymbols.Count: > 0 })
        {
            items.Add(new BiasDisclosureItem(
                "delisting-liquidation-failed", BiasSeverity.Warning, "Delisting liquidation rejected by account rules",
                $"Forced liquidation failed for: {string.Join(", ", delistingMonitor.FailedLiquidationSymbols.Distinct(StringComparer.OrdinalIgnoreCase))}. These positions remain open at stale marks."));
        }

        if (snapshots is not null && BuildShortFinancingDisclosure(snapshots) is { } shortFinancing)
            items.Add(shortFinancing);

        items.Add(new BiasDisclosureItem(
            "in-sample", BiasSeverity.Caution, "Single-period result — not validated out-of-sample",
            "This is one simulation over the full requested period. If parameters were tuned on the same period, the result is in-sample; use the walk-forward harness for out-of-sample evidence."));

        return new BiasDisclosureReport(
            request.FillTiming,
            request.FillConservatism,
            request.DelistingPolicy,
            universeIsExplicit ? BiasDisclosureReport.UniverseSourceExplicit : BiasDisclosureReport.UniverseSourceDiscovered,
            corporateActionsApplied,
            missingSecurityMasterSymbols,
            inactiveSecurityMasterSymbols,
            delistingLiquidations,
            items.OrderByDescending(static item => item.Severity).ToList());
    }
}
