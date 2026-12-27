using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;
using Meridian.Domain.Collectors;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private sealed record PortfolioBook(
        IReadOnlyList<IPosition> Positions,
        decimal Cash,
        decimal Value,
        decimal? Realized,
        decimal Unrealized,
        string? Currency,
        Guid? AccountId = null,
        DateTimeOffset? BalanceAsOf = null,
        IReadOnlyDictionary<string, decimal>? ReportedPrices = null,
        PaperBookSampleMarks? SampleMarks = null);

    // Accept the reporting route's explicit whole-book selectors. A malformed, repeated or
    // unsupported selector must not turn into an unfiltered read of the host's portfolio.
    private static bool TryPortfolioScope(IQueryCollection query, out Guid? accountId)
    {
        accountId = null;
        if (query.TryGetValue("strategyId", out var strategy) && !string.Equals(strategy, "all", StringComparison.OrdinalIgnoreCase)
            || query.TryGetValue("entity", out var entity) && !string.Equals(entity, "portfolio", StringComparison.OrdinalIgnoreCase)
            || query.ContainsKey("asOf") || query.ContainsKey("runId") || query.ContainsKey("accountId"))
            return false;
        if (!query.TryGetValue("fundAccountId", out var account) || string.Equals(account, "all", StringComparison.OrdinalIgnoreCase))
            return true;
        if (account.Count != 1 || !Guid.TryParse(account[0], out var id) || id == Guid.Empty)
            return false;

        accountId = id;
        return true;
    }

    /// <summary>
    /// Whether the caller may read this host's portfolio under this scope at all, whatever state it is
    /// in. Kept analysis of a book follows the same rule as the book itself.
    /// </summary>
    private static async Task<bool> CanReadPortfolioScopeAsync(HttpContext context, Guid? accountId, IOrderManager? oms)
    {
        switch (context.RequestServices.GetService<IPortfolioState>())
        {
            case null:
                return false;
            case BrokeragePortfolioState broker:
                return accountId.HasValue && await CanReadBrokerPortfolioAsync(broker, accountId, context).ConfigureAwait(false);
        }

        if (oms is Meridian.Execution.OrderManagementSystem { ScopedPaperBook: { } scoped })
            return accountId == scoped.FundAccountId
                && await ExecutionEndpoints.CanAccessScopedPaperBookAsync(context, scoped, UserPermission.ViewTrades).ConfigureAwait(false);
        return !accountId.HasValue;
    }

    private static async Task<PortfolioBook?> ReadPortfolioBookAsync(
        HttpContext context, Guid? accountId, IOrderManager? oms)
    {
        if (!await CanReadPortfolioScopeAsync(context, accountId, oms).ConfigureAwait(false))
            return null;
        var portfolio = context.RequestServices.GetRequiredService<IPortfolioState>();

        if (portfolio is BrokeragePortfolioState)
        {
            var id = accountId!.Value;

            // Read one authorized retained observation. The mutable singleton's cash and
            // symbol index could otherwise change accounts between successive reads.
            var status = context.RequestServices.GetService<LiveBrokeragePortfolioSyncService>()?.GetStatus(id);
            // Readiness covers completeness, fresh identity, one currency, reconciled
            // balances, unique symbols and retained option multipliers. Never infer a
            // single-currency account or a unit multiplier for a blocked observation.
            if (status is not { IsReady: true, Snapshot: { } snapshot } || status.FundAccountId != id ||
                snapshot.CompletenessIssues is { Count: > 0 })
                return null;
            var positions = snapshot.Positions.Select(position => new ExecutionPosition(
                position.Symbol, (long)position.Quantity, position.AverageEntryPrice, position.UnrealizedPnl, 0m)
            {
                ExactQuantity = position.Quantity,
                ContractMultiplier = LiveBrokeragePortfolioSyncService.IsAlpacaOptionCode(position.AssetClass)
                    ? LiveBrokeragePortfolioSyncService.GetObservedOptionMultiplier(status, position.Symbol) : 1m
            }).ToArray();
            var prices = snapshot.Positions
                .Where(static p => p.ValuationBasis == BrokeragePositionValuationBasis.ProviderReported)
                .ToDictionary(static p => p.Symbol, static p => p.MarketPrice, StringComparer.OrdinalIgnoreCase);
            return new(positions, snapshot.Balance.Cash, snapshot.Balance.Equity,
                null, snapshot.Positions.Sum(static p => p.UnrealizedPnl), snapshot.Balance.Currency, id,
                snapshot.AccountSnapshot?.AsOf, prices);
        }

        if (portfolio is PaperTradingPortfolio paper)
        {
            if (paper.GetSingleAccountValuationSnapshot() is not { AccountingEquity: { } equity } account ||
                account.AccountId != PaperTradingPortfolio.DefaultAccountId &&
                !string.Equals(account.AccountId, accountId?.ToString("D"), StringComparison.OrdinalIgnoreCase))
                return null;
            if (account.Positions.Any(p =>
                p.OwnerQuantities.Any(owner => !accountId.HasValue || !Guid.TryParse(owner.Key, out var ownerId)
                    || ownerId != accountId.Value || owner.Value != p.ExactQuantity)))
                return null;
            return new(account.Positions, account.Cash, equity,
                account.RealisedPnl, account.UnrealisedPnl,
                CurrencyCodeCatalog.TryNormalizeRecognized(account.FunctionalCurrency, out var code) ? code : null, accountId,
                SampleMarks: paper.SampleMarks);
        }

        if (portfolio is IMultiAccountPortfolioState || accountId.HasValue)
            return null;
        var holdings = portfolio.Positions.Values.ToArray();
        if (holdings.Any(static p => p.OwnerQuantities.Count != 0 || p.ContractMultiplier <= 0m))
            return null;
        return new(holdings, portfolio.Cash, portfolio.PortfolioValue,
            portfolio is INonCumulativePnlPortfolioState ? null : portfolio.RealisedPnl,
            portfolio.UnrealisedPnl, null);
    }

    // Resolve a mark once. Rows, the marked totals and the separate risk-at-cost
    // calculation must all use the same observation even during quote delivery.
    private static (ValuedHolding[] Holdings, decimal RiskGross, decimal RiskNet) ValuePortfolioBook(
        PortfolioBook? book, HttpContext context)
    {
        if (book is null)
            return ([], 0m, 0m);

        var quotes = context.RequestServices.GetService<QuoteCollector>();
        var trades = context.RequestServices.GetService<TradeDataCollector>();
        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var cutoff = clock.GetUtcNow();
        var asOf = DateOnly.FromDateTime(cutoff.UtcDateTime);
        var prices = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
        var holdings = book.Positions.Select(position =>
        {
            var (mark, observed) = ResolveObservedMark(position.Symbol, quotes, trades);
            if (observed > cutoff)
                (mark, observed) = (null, null);
            if (mark is null && book.ReportedPrices?.TryGetValue(position.Symbol, out var reported) == true)
                mark = reported;
            // A seeded price keeps its own date, so the desk shows how old it is.
            else if (mark is null && book.SampleMarks is { } sample && sample.Prices.TryGetValue(position.Symbol, out var seeded))
                (mark, observed) = (seeded, sample.AsOf);
            prices[position.Symbol] = mark;
            // Alpaca can omit unrealized_pl, which the legacy adapter represents as
            // zero. Without a reported price, no broker P&L can be established here.
            return ValueHolding(position, mark, true, observed, asOf, book.Currency, book.AccountId?.ToString("D"),
                hasRetainedPnl: book.ReportedPrices is null);
        }).ToArray();
        var (gross, net) = ComputeFilledExposure(book.Positions, symbol => prices[symbol]);
        return (holdings, gross, net);
    }

    private static WorkstationMetricCard[] BuildPortfolioMetrics(
        PortfolioBook? book, ValuedHolding[] holdings, int? runCount)
    {
        var marked = holdings.Where(static p => p.MarketValue.HasValue).ToArray();
        var complete = marked.Length == holdings.Length;
        var hasExposure = book is not null && (complete || marked.Length > 0);
        decimal? gross = hasExposure ? marked.Sum(static p => Math.Abs(p.MarketValue!.Value)) : null;
        decimal? net = hasExposure ? marked.Sum(static p => p.MarketValue!.Value) : null;
        // An absent quote does not erase a retained P&L observation. The risk panel
        // separately includes cost-based exposure on unmarked holdings.
        var withPnl = holdings.Where(static p => p.UnrealizedPnl.HasValue).ToArray();
        decimal? unrealized = book is not null && (withPnl.Length > 0 || holdings.Length == 0)
            ? withPnl.Sum(static p => p.UnrealizedPnl!.Value) : null;
        var oldest = marked.All(static p => p.ObservedAtUtc.HasValue)
            ? marked.Min(static p => p.ObservedAtUtc) : null;
        var stale = marked.Any(p => p.Row.MarkFreshness?.AgeDays > ValuationFreshnessPolicy.Default.MaximumAgeDays);
        int? total = book is null ? null : holdings.Length;
        int? valued = book is null ? null : marked.Length;
        int? pnlCoverage = book is null ? null : withPnl.Length;
        var missing = book is null ? "Portfolio unavailable for this scope" : "Awaiting valuation";

        WorkstationMetricCard Card(string id, string label, decimal? amount, string basis,
            int? covered = null, DateTimeOffset? observedAt = null, bool usesMarks = false,
            string? reason = null, bool count = false)
        {
            var availability = !amount.HasValue ? WorkstationFinancialAvailability.Unavailable
                : usesMarks && stale ? WorkstationFinancialAvailability.Stale
                : covered < total ? WorkstationFinancialAvailability.Partial
                : WorkstationFinancialAvailability.Complete;
            var text = amount?.ToString(CultureInfo.InvariantCulture);
            var value = new WorkstationFinancialValueDto(text, count ? null : book?.Currency,
                basis, observedAt, availability, covered, covered.HasValue ? total : null,
                amount.HasValue ? null : reason ?? missing);
            var display = amount.HasValue && !count ? FormatHoldingMoney(amount.Value, book?.Currency) : text ?? "—";
            if (amount.HasValue && covered < total)
                display += $" · {covered} of {total} valued";
            if (availability == WorkstationFinancialAvailability.Stale)
                display += " · Stale";
            return new(id, label, display, Basis: basis, FinancialValue: value);
        }

        var pnlObserved = complete ? oldest : null;
        var noRealized = book is { Realized: null } ? "Realized P&L unavailable" : null;
        return
        [
            Card("portfolio-net-pnl", "Net P&L", book?.Realized + unrealized, "RealizedPlusUnrealizedPnl",
                noRealized is null ? pnlCoverage : null, pnlObserved, usesMarks: true, reason: noRealized),
            Card("portfolio-cash", "Cash", book?.Cash, "Cash", observedAt: book?.BalanceAsOf),
            Card("portfolio-value", "Portfolio Value", book?.Value, "BookValue", observedAt: book?.BalanceAsOf),
            new("portfolio-runs", "Linked Runs", runCount?.ToString(CultureInfo.InvariantCulture) ?? "—"),
            Card("portfolio-total-exposure", "Gross Exposure", gross, "GrossMarketValue", valued, oldest, usesMarks: true),
            Card("portfolio-net-exposure", "Net Exposure", net, "NetMarketValue", valued, oldest, usesMarks: true),
            Card("portfolio-unrealized-pnl", "Unrealized P&L", unrealized, complete ? "MarkedPnl" : "MarkedAndRetainedPnl",
                pnlCoverage, pnlObserved, usesMarks: true),
            Card("portfolio-realized-pnl", "Realized P&L", book?.Realized, "RealizedPnl", reason: noRealized),
            Card("portfolio-open-positions", "Open Positions", total, "PositionCount", count: true)
        ];
    }
}
