using Meridian.Execution.Logging;

namespace Meridian.Execution.Services;

public sealed partial class PaperTradingPortfolio
{
    /// <summary>
    /// Identifies the economic history this book carries across process restarts. A book that is
    /// restored from the posted canonical ledger continues its financial account's history, so a
    /// restart keeps the identity. An in-memory book starts a new history with every instance, so
    /// its identity is <see cref="BookId"/> and a restarted host reports a different one.
    /// </summary>
    public string EconomicHistoryIdentity => _canonicalAccountingRequired
        ? $"canonical-account:{_primaryAccountId}"
        : $"in-memory-book:{BookId:D}";

    /// <summary>
    /// Values the book the way <see cref="PortfolioValue"/> does, with every held position priced
    /// at the quote in <paramref name="marks"/> in place of its last stored market price. The book
    /// is not changed. Cash already carries every commission, fee, slippage cost and financing
    /// charge, so the value is net of trading costs.
    /// <para>
    /// The quotes are market quotes, normalized the way <see cref="UpdateMarketPrice(string, decimal)"/>
    /// normalizes them: a position opened by face-value fills reads its quote as a percentage of par.
    /// </para>
    /// </summary>
    /// <param name="marks">Live quotes keyed by symbol. Collect them before calling, so no quote
    /// source is ever called under the book's lock.</param>
    /// <param name="value">The re-marked portfolio value. Zero when the method returns false.</param>
    /// <param name="blocker">Why the book could not be valued. Null when the method returns true.</param>
    /// <returns>False when a held position has no positive quote in <paramref name="marks"/>, or
    /// a canonical book has not finished recovery and holds no state yet.</returns>
    public bool TryGetPortfolioValueMarkedAt(
        IReadOnlyDictionary<string, decimal> marks,
        out decimal value,
        out string? blocker)
    {
        ArgumentNullException.ThrowIfNull(marks);
        value = 0m;
        lock (_lock)
        {
            if (_canonicalAccountingRequired && !_canonicalAccountingInitialized)
            {
                blocker = "the canonical paper book has not completed recovery.";
                return false;
            }

            var total = 0m;
            foreach (var account in _accounts.Values)
            {
                var positions = 0m;
                foreach (var position in account.Positions.Values)
                {
                    if (position.Quantity == 0m)
                        continue;
                    if (!marks.TryGetValue(position.Symbol, out var quote) || quote <= 0m)
                    {
                        blocker = $"no live mark is available for held position {LogSanitizer.Sanitize(position.Symbol)}.";
                        return false;
                    }

                    var price = position.UsesFaceValuePricing ? quote / 100m : quote;
                    // The same signed market value PortfolioValue sums, at the supplied price.
                    positions += position.UsesVariationMargin
                        ? position.Money(position.Quantity, price - position.LastSettlementPrice)
                        : position.Money(position.Quantity, price);
                }

                total += account.Cash + positions - account.MarginBalance + account.ShortMarginCollateral;
            }

            value = total;
            blocker = null;
            return true;
        }
    }
}
