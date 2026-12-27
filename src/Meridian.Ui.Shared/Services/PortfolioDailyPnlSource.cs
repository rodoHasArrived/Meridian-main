using System.Text.Json;
using Meridian.Execution.Logging;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Platform.Scheduling;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Measures the account's P&amp;L since the start of the trading day for
/// <see cref="DailyLossLimitRule"/>, against a durable per-day anchor.
/// <para>
/// <b>Day boundary.</b> The trading day is the US/Eastern calendar date from
/// <see cref="TradingCalendar.GetStatusAt"/>, the same date the execution workflow's daily-loss
/// alert and trading-day digest are keyed by, so the pre-trade limit and the alert agree on which
/// day a loss belongs to. The day's anchor is the book reading taken at the first measurement on
/// that date. <see cref="DailyPnlAnchorSampler"/> measures once a minute while a limit is set, so
/// on a host that is running across midnight the anchor is the book as it stood at the start of the
/// day, and the overnight gap that the opening marks reveal counts against the new day. A host that
/// starts during the day anchors at its first measurement, and losses taken before that are not
/// counted, because no reading of the book at the day boundary is retained. The anchor is
/// persisted with the date, so a restart during the day keeps measuring from the same anchor
/// instead of forgetting the loss, and the first measurement on a new date re-anchors, which is the
/// day rollover.
/// </para>
/// <para>
/// <b>What is measured.</b> Equity now minus equity at the anchor. Equity is used rather than
/// realized plus unrealized P&amp;L because cash is where every commission, fee, slippage cost and
/// financing charge lands, and none of them enters a position's realized P&amp;L. For the paper
/// book (<see cref="PaperTradingPortfolio"/>) each held position is re-marked at the live
/// reference price from <see cref="IPortfolioExposureProvider.TryGetReferencePrice"/> before the
/// book is valued, without changing the book: its stored market prices move only on its own fills,
/// so its own valuation would leave an open loss unseen until the next fill. Another cumulative
/// portfolio is re-marked through its positions: each held position's unrealized P&amp;L is
/// replaced by quantity × multiplier × (live mark − average cost). A portfolio whose P&amp;L is
/// not cumulative (<see cref="INonCumulativePnlPortfolioState"/>, the live brokerage projection) is
/// measured on the equity the broker reports. The paper book takes no deposits or withdrawals; on
/// the broker projection an intraday deposit offsets a loss and a withdrawal reads as one, because
/// the broker's external cash-flow evidence the daily-loss alert uses is not available at this
/// synchronous seam.
/// </para>
/// <para>
/// <b>Which book.</b> The anchor records the book it was taken from
/// (<see cref="PaperTradingPortfolio.EconomicHistoryIdentity"/>). An in-memory paper book starts
/// again from its initial cash when the host restarts, so comparing it with the anchor of the
/// book it replaced would report the old book's cumulative result as today's P&amp;L: a fresh, flat
/// book could be refused all day, or a loss could read as a gain. When the identity differs, the
/// new book is anchored where it stands and a warning is logged. A canonical paper book restored
/// from the posted ledger keeps its identity, so its restart keeps the day's loss.
/// </para>
/// <para>
/// <b>Unmeasurable.</b> The day cannot be measured when there is no portfolio state, when a held
/// position has no live mark, when a canonical paper book has not finished recovery, when the book
/// reports no positive equity, when broker evidence behind an equity reading is incomplete, or
/// when the persisted anchor for today cannot be read. An unreadable anchor fails closed for the
/// rest of that trading day only, and is not overwritten until the next day re-anchors.
/// </para>
/// </summary>
public sealed class PortfolioDailyPnlSource : IDailyPnlSource
{
    internal const string MarkedEquityBasis = "marked-equity";
    internal const string EquityBasis = "equity";

    private readonly Func<IPortfolioState?> _portfolio;
    private readonly IPortfolioExposureProvider? _exposureProvider;
    private readonly string _anchorPath;
    private readonly ILogger<PortfolioDailyPnlSource> _logger;
    private readonly TimeProvider _clock;
    private readonly Func<DateTimeOffset, DateOnly> _tradingDate;
    private readonly Lock _gate = new();

    private bool _loaded;
    private DailyPnlAnchorSnapshot? _anchor;
    private DateOnly? _unreadableAnchorDate;

    /// <param name="portfolio">Resolved per measurement, so the source never pins a portfolio composed later.</param>
    /// <param name="exposureProvider">Live marks for held positions, and broker evidence completeness.</param>
    /// <param name="anchorPath">Where the trading-day anchor is persisted.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="clock">Defaults to the system clock.</param>
    /// <param name="tradingDate">
    /// Maps an instant to its trading day. Defaults to the US/Eastern date from
    /// <see cref="TradingCalendar"/>.
    /// </param>
    public PortfolioDailyPnlSource(
        Func<IPortfolioState?> portfolio,
        IPortfolioExposureProvider? exposureProvider,
        string anchorPath,
        ILogger<PortfolioDailyPnlSource> logger,
        TimeProvider? clock = null,
        Func<DateTimeOffset, DateOnly>? tradingDate = null)
    {
        _portfolio = portfolio ?? throw new ArgumentNullException(nameof(portfolio));
        ArgumentException.ThrowIfNullOrWhiteSpace(anchorPath);
        _exposureProvider = exposureProvider;
        _anchorPath = anchorPath;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
        _tradingDate = tradingDate ?? CreateEasternTradingDate();
    }

    /// <summary>
    /// The anchor file beside a risk-rule snapshot, named after it the way the drawdown high-water
    /// mark is, so two snapshots sharing a directory never share a day's anchor.
    /// </summary>
    public static string AnchorPathBeside(string snapshotPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);
        var fullPath = Path.GetFullPath(snapshotPath);
        return Path.Combine(
            Path.GetDirectoryName(fullPath) ?? ".",
            Path.GetFileNameWithoutExtension(fullPath) + ".daily-pnl-anchor.json");
    }

    /// <inheritdoc />
    public DailyPnlMeasurement Measure()
    {
        var now = _clock.GetUtcNow();
        var tradingDate = _tradingDate(now);
        var portfolio = _portfolio();
        if (portfolio is null)
        {
            return DailyPnlMeasurement.Unmeasurable(tradingDate, "portfolio state is unavailable.");
        }

        var reading = Read(portfolio);
        if (reading.UnmeasurableReason is { } reason)
        {
            return DailyPnlMeasurement.Unmeasurable(tradingDate, reason);
        }

        DailyPnlAnchorSnapshot anchor;
        lock (_gate)
        {
            EnsureLoaded(tradingDate);
            if (_unreadableAnchorDate == tradingDate)
            {
                return DailyPnlMeasurement.Unmeasurable(
                    tradingDate,
                    "the persisted trading-day anchor could not be read, so today's starting P&L is unknown.");
            }

            if (_anchor is not { } current
                || current.TradingDate != tradingDate
                || !string.Equals(current.Basis, reading.Basis, StringComparison.Ordinal)
                || !string.Equals(current.BookIdentity, reading.BookIdentity, StringComparison.Ordinal))
            {
                if (_anchor is { } previous && previous.TradingDate == tradingDate)
                {
                    // Same day, different book: a paper composition replaced by a broker
                    // projection or the reverse, or an in-memory paper book that a restart
                    // replaced with a fresh one. The two readings are not comparable, so the new
                    // book is anchored where it stands; the old book's result is not today's P&L
                    // of a book that never held it.
                    _logger.LogWarning(
                        "Daily P&L anchor for {TradingDate} re-taken because the measured book changed from {PreviousBasis} {PreviousBook} to {Basis} {Book}",
                        tradingDate,
                        previous.Basis,
                        previous.BookIdentity ?? "(unidentified)",
                        reading.Basis,
                        reading.BookIdentity ?? "(unidentified)");
                }

                _anchor = new DailyPnlAnchorSnapshot(tradingDate, reading.Basis, reading.Value, now, reading.BookIdentity);
                _unreadableAnchorDate = null;
                // Written under the gate: this happens once per trading day, and writing outside
                // it would let a slower write of yesterday's anchor land over today's.
                Persist(_anchor);
            }

            anchor = _anchor;
        }

        return DailyPnlMeasurement.Measured(tradingDate, reading.Value - anchor.Value, anchor.AnchoredAt);
    }

    private BookReading Read(IPortfolioState portfolio)
    {
        if (portfolio is INonCumulativePnlPortfolioState)
        {
            if (_exposureProvider?.GetSnapshot() is { IsComplete: false } snapshot)
            {
                var detail = snapshot.BlockingReasons.Count > 0
                    ? string.Join(" ", snapshot.BlockingReasons)
                    : "broker account evidence is incomplete.";
                return BookReading.Unmeasurable(detail);
            }

            var brokerEquity = portfolio.PortfolioValue;
            return brokerEquity > 0m
                ? new BookReading(EquityBasis, brokerEquity, null, null)
                : BookReading.Unmeasurable("the broker reports no account equity.");
        }

        try
        {
            var marked = portfolio is PaperTradingPortfolio paper ? ReadPaperBook(paper) : ReadPositionBook(portfolio);
            if (marked.UnmeasurableReason is not null)
                return marked;
            return marked.Value > 0m
                ? marked
                : BookReading.Unmeasurable("the book reports no positive equity.");
        }
        catch (OverflowException)
        {
            return BookReading.Unmeasurable("the book's marked value is outside decimal range.");
        }
    }

    /// <summary>
    /// Values the paper book at live marks. Marks are collected first, outside the book's lock, for
    /// every symbol the book lists; the book itself decides which of them are held, so a symbol held
    /// long in one account and short in another still needs its mark.
    /// </summary>
    private BookReading ReadPaperBook(PaperTradingPortfolio paper)
    {
        var marks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in paper.Positions.Keys)
        {
            if (_exposureProvider?.TryGetReferencePrice(symbol) is { } mark && mark > 0m)
                marks[symbol] = mark;
        }

        return paper.TryGetPortfolioValueMarkedAt(marks, out var equity, out var blocker)
            ? new BookReading(MarkedEquityBasis, equity, paper.EconomicHistoryIdentity, null)
            : BookReading.Unmeasurable(blocker ?? "the paper book could not be valued at live marks.");
    }

    /// <summary>
    /// Re-marks a portfolio through its positions: the reported value with each held position's
    /// unrealized P&amp;L replaced by the one its live mark implies. This relies on the
    /// <see cref="IPosition"/> contract that a position's mark is its cost basis plus unrealized
    /// P&amp;L over quantity × multiplier.
    /// </summary>
    private BookReading ReadPositionBook(IPortfolioState portfolio)
    {
        var remark = 0m;
        foreach (var (symbol, position) in portfolio.Positions)
        {
            var quantity = position.ExactQuantity;
            if (quantity == 0m)
                continue;
            if (_exposureProvider?.TryGetReferencePrice(symbol) is not { } mark || mark <= 0m)
            {
                return BookReading.Unmeasurable($"no live mark is available for held position {LogSanitizer.Sanitize(symbol)}.");
            }

            var unitMark = PositionPriceQuotations.ToUnitPrice(mark, position.MarkQuotation);
            var multiplier = ContractSizing.MultiplierOrOne(position.ContractMultiplier);
            remark += (quantity * multiplier * (unitMark - position.AverageCostBasis)) - position.UnrealizedPnl;
        }

        return new BookReading(MarkedEquityBasis, portfolio.PortfolioValue + remark, null, null);
    }

    /// <summary>
    /// Hydrates the persisted anchor once. A missing file means no day has been anchored. A file
    /// that exists but cannot be read fails closed for the current trading day only: whether it
    /// belonged to today is unknowable, and treating it as absent would forget a loss already
    /// taken today, while refusing on every later day would turn one bad write into a permanent
    /// outage.
    /// </summary>
    private void EnsureLoaded(DateOnly tradingDate)
    {
        if (_loaded)
            return;
        _loaded = true;
        try
        {
            if (!File.Exists(_anchorPath))
                return;
            var snapshot = JsonSerializer.Deserialize(
                File.ReadAllText(_anchorPath),
                RiskRuleRuntimeSnapshotJsonContext.Default.DailyPnlAnchorSnapshot);
            if (snapshot is null
                || snapshot.TradingDate == default
                || snapshot.AnchoredAt == default
                || string.IsNullOrWhiteSpace(snapshot.Basis))
            {
                throw new InvalidDataException("The daily P&L anchor file is missing required fields.");
            }

            _anchor = snapshot;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or InvalidDataException or NotSupportedException)
        {
            _unreadableAnchorDate = tradingDate;
            _logger.LogError(
                exception,
                "Daily P&L anchor at {AnchorPath} could not be read; opening orders are refused for trading day {TradingDate} while the daily loss limit is configured",
                _anchorPath,
                tradingDate);
        }
    }

    /// <summary>
    /// Writes the anchor atomically. A failed write keeps the in-memory anchor, which is still
    /// enforced; only its survival across a restart is lost, and that is reported.
    /// </summary>
    private void Persist(DailyPnlAnchorSnapshot anchor)
    {
        try
        {
            var payload = JsonSerializer.Serialize(anchor, RiskRuleRuntimeSnapshotJsonContext.Default.DailyPnlAnchorSnapshot);
            AtomicFileWriter.Write(_anchorPath, payload);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(
                exception,
                "Daily P&L anchor for {TradingDate} could not be persisted to {AnchorPath}; enforcing it in memory only",
                anchor.TradingDate,
                _anchorPath);
        }
    }

    private static Func<DateTimeOffset, DateOnly> CreateEasternTradingDate()
    {
        var calendar = new TradingCalendar();
        return instant => DateOnly.FromDateTime(calendar.GetStatusAt(instant).EasternTime.DateTime);
    }

    private readonly record struct BookReading(string Basis, decimal Value, string? BookIdentity, string? UnmeasurableReason)
    {
        public static BookReading Unmeasurable(string reason) => new(string.Empty, 0m, null, reason);
    }
}

/// <summary>
/// Persisted trading-day anchor for the daily loss limit: the day, the basis the book was measured
/// on, the reading taken at the first measurement that day, when it was taken, and which book it
/// was taken from (null for a book that carries no identity, such as the broker projection).
/// </summary>
public sealed record DailyPnlAnchorSnapshot(
    DateOnly TradingDate,
    string Basis,
    decimal Value,
    DateTimeOffset AnchoredAt,
    string? BookIdentity = null);
