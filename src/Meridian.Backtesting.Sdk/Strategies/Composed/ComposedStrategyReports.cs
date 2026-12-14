namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Where a trade is in its life.</summary>
public enum ComposedTradeStatus
{
    /// <summary>Entered and not yet told to exit.</summary>
    Open,

    /// <summary>An exit condition fired and its closing orders are still filling.</summary>
    Exiting,

    /// <summary>Every closing order has filled; the result is final.</summary>
    Closed
}

/// <summary>What one leg of a trade actually did.</summary>
/// <param name="Instrument">Alias of the instrument.</param>
/// <param name="Symbol">Its symbol.</param>
/// <param name="Side">Whether the entry bought or sold it.</param>
/// <param name="EntryQuantity">Shares filled on entry.</param>
/// <param name="EntryNotional">Money paid or received on entry.</param>
/// <param name="ExitQuantity">Shares filled reversing the leg.</param>
/// <param name="ExitNotional">Money received or paid reversing the leg.</param>
/// <param name="Commission">Commission charged on this leg's fills, entry and exit.</param>
public sealed record ComposedTradeLeg(
    string Instrument,
    string Symbol,
    TradeLegSide Side,
    long EntryQuantity,
    decimal EntryNotional,
    long ExitQuantity,
    decimal ExitNotional,
    decimal Commission);

/// <summary>
/// One trade opened by a rule, from the decision to enter to the last closing fill.
/// </summary>
/// <param name="Rule">Rule that opened it.</param>
/// <param name="Status">Where the trade is in its life.</param>
/// <param name="EntryDate">Day the rule decided to enter.</param>
/// <param name="ExitDate">Day an exit condition fired.</param>
/// <param name="ExitReason">Which exit condition fired.</param>
/// <param name="ClosedDate">Day the last closing order filled.</param>
/// <param name="HoldingDays">Trading days from the entry decision to the exit decision.</param>
/// <param name="Notional">Money the entry moved: the larger of what it sold and what it bought.</param>
/// <param name="RelativePnl">
/// Gain or loss against not having traded, after commissions: the trade's net cash flow plus the
/// value of any shares it left the portfolio holding more or fewer of. Final once
/// <see cref="Status"/> is <see cref="ComposedTradeStatus.Closed"/>; otherwise marked at the
/// latest close. Dividends received or forgone while the trade was open are not included.
/// </param>
/// <param name="Commissions">Commission charged across every fill of the trade.</param>
/// <param name="Legs">What each leg did.</param>
public sealed record ComposedTrade(
    string Rule,
    ComposedTradeStatus Status,
    DateOnly EntryDate,
    DateOnly? ExitDate,
    string? ExitReason,
    DateOnly? ClosedDate,
    int? HoldingDays,
    decimal Notional,
    decimal? RelativePnl,
    decimal Commissions,
    IReadOnlyList<ComposedTradeLeg> Legs)
{
    /// <summary><see cref="RelativePnl"/> as a fraction of <see cref="Notional"/>.</summary>
    public double? Return => RelativePnl is { } pnl && Notional > 0m ? (double)(pnl / Notional) : null;
}

/// <summary>Trades that ended for one reason.</summary>
public sealed record ComposedExitReasonStatistics(string Reason, int Trades, int Wins, decimal RelativePnl, double? AverageReturn);

/// <summary>Summary of a run's closed trades.</summary>
/// <param name="ClosedTrades">Trades whose closing orders all filled.</param>
/// <param name="UnfinishedTrades">Trades still open or still exiting when the run ended; excluded from the statistics.</param>
/// <param name="Wins">Closed trades that beat not having traded.</param>
/// <param name="WinRate">Wins as a fraction of closed trades.</param>
/// <param name="TotalRelativePnl">Sum of closed trades' gain or loss against not having traded.</param>
/// <param name="AverageReturn">Mean return on notional.</param>
/// <param name="MedianReturn">Median return on notional.</param>
/// <param name="BestReturn">Largest return on notional.</param>
/// <param name="WorstReturn">Smallest return on notional.</param>
/// <param name="AverageHoldingDays">Mean trading days held.</param>
/// <param name="TotalCommissions">Commission across closed trades.</param>
/// <param name="ByExitReason">The same, split by what closed the trade.</param>
public sealed record ComposedTradeStatistics(
    int ClosedTrades,
    int UnfinishedTrades,
    int Wins,
    double? WinRate,
    decimal TotalRelativePnl,
    double? AverageReturn,
    double? MedianReturn,
    double? BestReturn,
    double? WorstReturn,
    double? AverageHoldingDays,
    decimal TotalCommissions,
    IReadOnlyList<ComposedExitReasonStatistics> ByExitReason)
{
    /// <summary>Summarises <paramref name="trades"/>.</summary>
    public static ComposedTradeStatistics From(IReadOnlyList<ComposedTrade> trades)
    {
        ArgumentNullException.ThrowIfNull(trades);
        var closed = trades.Where(trade => trade.Status == ComposedTradeStatus.Closed && trade.RelativePnl is not null).ToArray();
        var returns = closed.Select(trade => trade.Return).Where(value => value is not null).Select(value => value!.Value).Order().ToArray();
        double? median = returns.Length == 0
            ? null
            : returns.Length % 2 == 1 ? returns[returns.Length / 2] : (returns[returns.Length / 2 - 1] + returns[returns.Length / 2]) / 2d;
        var wins = closed.Count(trade => trade.RelativePnl > 0m);

        return new ComposedTradeStatistics(
            closed.Length,
            trades.Count - closed.Length,
            wins,
            closed.Length == 0 ? null : (double)wins / closed.Length,
            closed.Sum(trade => trade.RelativePnl!.Value),
            returns.Length == 0 ? null : returns.Average(),
            median,
            returns.Length == 0 ? null : returns[^1],
            returns.Length == 0 ? null : returns[0],
            closed.Length == 0 ? null : closed.Average(trade => (double)(trade.HoldingDays ?? 0)),
            closed.Sum(trade => trade.Commissions),
            [
                .. closed
                    .GroupBy(trade => trade.ExitReason ?? "", StringComparer.Ordinal)
                    .OrderByDescending(group => group.Count())
                    .ThenBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group =>
                    {
                        var groupReturns = group.Select(trade => trade.Return).Where(value => value is not null).Select(value => value!.Value).ToArray();
                        return new ComposedExitReasonStatistics(
                            group.Key,
                            group.Count(),
                            group.Count(trade => trade.RelativePnl > 0m),
                            group.Sum(trade => trade.RelativePnl!.Value),
                            groupReturns.Length == 0 ? null : groupReturns.Average());
                    })
            ]);
    }
}

/// <summary>How complete and how trustworthy one instrument's price history was during a run.</summary>
/// <param name="Instrument">Alias of the instrument.</param>
/// <param name="Symbol">Its symbol.</param>
/// <param name="TradingDays">Trading days in the run.</param>
/// <param name="PrintedDays">Days the instrument had a bar.</param>
/// <param name="CarriedForwardDays">Days it had no bar and its last price stood in for a current one.</param>
/// <param name="StaleDays">Days it had no bar and its last price was too old to use.</param>
/// <param name="DaysBeforeFirstBar">Days before it had any bar at all.</param>
/// <param name="ZeroVolumeDays">Days it had a bar that traded no shares.</param>
/// <param name="FirstBar">First bar seen.</param>
/// <param name="LastBar">Last bar seen.</param>
/// <param name="WholeCentCloseShare">Fraction of closes that fall on a whole cent.</param>
/// <param name="SuspectAdjustedYears">
/// Years in which so few closes fall on a whole cent that the prices are probably back-adjusted
/// rather than as traded.
/// </param>
public sealed record ComposedInstrumentDataQuality(
    string Instrument,
    string Symbol,
    int TradingDays,
    int PrintedDays,
    int CarriedForwardDays,
    int StaleDays,
    int DaysBeforeFirstBar,
    int ZeroVolumeDays,
    DateOnly? FirstBar,
    DateOnly? LastBar,
    double? WholeCentCloseShare,
    IReadOnlyList<int> SuspectAdjustedYears);

/// <summary>What a run's inputs looked like, so its result can be weighed accordingly.</summary>
/// <param name="TradingDays">Trading days in the run.</param>
/// <param name="DaysWithCarriedPrice">Days on which at least one instrument's price was carried forward.</param>
/// <param name="Instruments">Per-instrument detail, in declaration order.</param>
/// <param name="Warnings">Plain-language findings worth acting on before trusting the result.</param>
public sealed record ComposedDataQualityReport(
    int TradingDays,
    int DaysWithCarriedPrice,
    IReadOnlyList<ComposedInstrumentDataQuality> Instruments,
    IReadOnlyList<string> Warnings);

/// <summary>
/// How much the closed trades' average return can be trusted: whether it is distinguishable
/// from zero given how many trades there are and how much they vary.
/// </summary>
/// <param name="ClosedTrades">Closed trades with a return.</param>
/// <param name="MeanReturn">Average return per trade.</param>
/// <param name="StandardError">Standard error of that average; null with fewer than two trades.</param>
/// <param name="TStatistic">Average divided by its standard error.</param>
/// <param name="MeanReturnLow">Lower end of a 95% bootstrap interval for the average.</param>
/// <param name="MeanReturnHigh">Upper end of that interval.</param>
/// <param name="ShareOfResamplesPositive">Share of resamples whose average was above zero.</param>
/// <param name="Verdict">One sentence saying what the figures support.</param>
public sealed record ComposedTradeSignificance(
    int ClosedTrades,
    double? MeanReturn,
    double? StandardError,
    double? TStatistic,
    double? MeanReturnLow,
    double? MeanReturnHigh,
    double? ShareOfResamplesPositive,
    string Verdict)
{
    /// <summary>Fewest closed trades for the interval to be worth reading.</summary>
    public const int MinimumTrades = 30;

    private const int Resamples = 2_000;

    /// <summary>
    /// Assesses <paramref name="trades"/>. The bootstrap resamples trades with replacement
    /// using a fixed seed, so the same trades always give the same interval.
    /// </summary>
    public static ComposedTradeSignificance From(IReadOnlyList<ComposedTrade> trades)
    {
        ArgumentNullException.ThrowIfNull(trades);
        var returns = trades
            .Where(trade => trade.Status == ComposedTradeStatus.Closed && trade.Return is not null)
            .Select(trade => trade.Return!.Value)
            .ToArray();
        var n = returns.Length;
        if (n == 0)
            return new ComposedTradeSignificance(0, null, null, null, null, null, null, "No trades closed, so there is nothing to assess.");

        var mean = returns.Average();
        if (n == 1)
            return new ComposedTradeSignificance(1, mean, null, null, null, null, null, "One closed trade says nothing about the next.");

        var deviation = Math.Sqrt(returns.Sum(value => (value - mean) * (value - mean)) / (n - 1));
        var standardError = deviation / Math.Sqrt(n);
        double? t = standardError > 0d ? mean / standardError : null;

        var random = new Random(20_240_117);
        var means = new double[Resamples];
        for (var i = 0; i < Resamples; i++)
        {
            var total = 0d;
            for (var j = 0; j < n; j++)
                total += returns[random.Next(n)];
            means[i] = total / n;
        }

        Array.Sort(means);
        var low = means[(int)(Resamples * 0.025)];
        var high = means[(int)(Resamples * 0.975) - 1];
        var positive = (double)means.Count(value => value > 0d) / Resamples;
        var verdict = n < MinimumTrades
            ? $"Only {n} closed trades: too few to tell the average return from zero, whatever it is."
            : low > 0d ? "The average return per trade is above zero across nearly all resamples of these trades."
            : high < 0d ? "The average return per trade is below zero across nearly all resamples of these trades."
            : "The average return per trade is not distinguishable from zero: resampling these trades gives averages on both sides of it.";
        return new ComposedTradeSignificance(n, mean, standardError, t, low, high, positive, verdict);
    }
}
