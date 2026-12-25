using Meridian.Contracts.Domain;
using Meridian.Core.ReferenceData;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

public sealed partial class PaperTradingPortfolio
{
    /// <summary>
    /// The prices the sample holdings were seeded at, with the date they belong to, or null when this
    /// book was not opened from a sample snapshot. They are never a live observation, so a reader must
    /// prefer a real quote and must show this date beside any value taken from here.
    /// </summary>
    public PaperBookSampleMarks? SampleMarks { get; private set; }

    /// <summary>
    /// The time to state beside a value of <paramref name="portfolio"/>. A book that holds a seeded
    /// position is only as current as its sample prices, however recently it was read.
    /// </summary>
    public static DateTimeOffset ValuationTime(IPortfolioState portfolio, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(portfolio);
        return portfolio is PaperTradingPortfolio { SampleMarks: { } sample } && portfolio.Positions.Keys.Any(sample.Prices.ContainsKey)
            ? sample.AsOf
            : now;
    }

    /// <summary>
    /// Opens an untouched in-memory paper book with the holdings and cash of a retained sample
    /// snapshot, so every desk that reads this book shows the same sample positions. Returns false and
    /// changes nothing when the book already holds something, keeps a ledger or canonical accounting,
    /// has several accounts, or when the snapshot is not a complete set of plain share positions.
    /// </summary>
    public bool TryOpenSampleHoldings(AccountSnapshotRecord snapshot, string functionalCurrency)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Cash < 0m || snapshot.Positions.Count == 0
            || !CurrencyCodeCatalog.TryNormalizeRecognized(functionalCurrency, out var currency)
            || snapshot.Positions.Any(static p => string.IsNullOrWhiteSpace(p.Symbol) || p.Quantity == 0m || p.CostBasis <= 0m)
            || snapshot.Positions.Select(static p => p.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Positions.Count)
            return false;

        // A snapshot keeps cost and unrealized P&L; for one-to-one share positions they fix the price exactly.
        var prices = snapshot.Positions.ToDictionary(
            static p => p.Symbol, static p => p.CostBasis + (p.UnrealisedPnl / p.Quantity), StringComparer.OrdinalIgnoreCase);
        if (prices.Values.Any(static price => price <= 0m))
            return false;

        lock (_lock)
        {
            if (_ledger is not null || _canonicalAccountingRequired || _scopeLedgerAccounts || _accounts.Count != 1
                || _accounts[_primaryAccountId] is not { Positions.Count: 0, RealisedPnl: 0m } account)
                return false;

            foreach (var position in snapshot.Positions)
            {
                ApplyFillCore(_primaryAccountId, new ExecutionReport
                {
                    OrderId = $"sample-opening:{position.Symbol}",
                    ReportType = ExecutionReportType.Fill,
                    Symbol = position.Symbol,
                    Side = position.Quantity > 0m ? OrderSide.Buy : OrderSide.Sell,
                    OrderStatus = OrderStatus.Filled,
                    OrderQuantity = Math.Abs(position.Quantity),
                    FilledQuantity = Math.Abs(position.Quantity),
                    FillPrice = position.CostBasis,
                    Timestamp = snapshot.AsOf
                }, ownerAccountId: null, contractMultiplier: 1m, usesFaceValuePercentageOfPar: false);
                account.Positions[position.Symbol].MarketPrice = prices[position.Symbol];
            }

            // The snapshot's cash is the balance after these purchases.
            account.Cash = snapshot.Cash;
            _positionEvidenceCurrency = currency;
            SampleMarks = new PaperBookSampleMarks(prices, snapshot.AsOf);
            return true;
        }
    }
}

/// <summary>Seeded sample prices and the one date they all belong to.</summary>
public sealed record PaperBookSampleMarks(IReadOnlyDictionary<string, decimal> Prices, DateTimeOffset AsOf);
