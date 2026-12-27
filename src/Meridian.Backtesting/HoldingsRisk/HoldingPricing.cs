using System.Globalization;
using System.Text.RegularExpressions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Pricing;
using Meridian.FSharp.Risk;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>
/// Decides which of a book's holdings may be repriced and prepares each one: its price now, what it
/// follows, and, for an option, the volatility that returns its mark. Shared by every study that
/// reprices current holdings, so they leave out the same holdings for the same reasons.
/// </summary>
internal static partial class HoldingPricing
{
    /// <summary>Tree steps for options that can be exercised early.</summary>
    internal const int AmericanSteps = 128;

    internal const double DaysPerYear = 365d;
    private static readonly TimeSpan MarksApart = TimeSpan.FromHours(1);
    private static readonly HashSet<string> PricedAsShares = new(StringComparer.OrdinalIgnoreCase) { SecurityAssetClassNames.Equity, "ETF", SecurityAssetClassNames.InvestmentFund, SecurityAssetClassNames.CryptoCurrency };
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    // Cash-settled index options that can only be exercised at expiry, and the index each follows.
    private static readonly Dictionary<string, string> EuropeanIndexRoots = new(StringComparer.Ordinal)
    {
        ["SPX"] = "SPX",
        ["SPXW"] = "SPX",
        ["XSP"] = "XSP",
        ["NDX"] = "NDX",
        ["NDXP"] = "NDX",
        ["RUT"] = "RUT",
        ["RUTW"] = "RUT",
        ["DJX"] = "DJX",
        ["XEO"] = "OEX"
    };

    /// <summary>The book's holdings, then the traded symbols it does not hold.</summary>
    /// <param name="traded">Normalised symbols.</param>
    internal static List<PricedHolding> Open(HoldingsScenarioBook book, IEnumerable<string> traded)
    {
        var lines = book.Positions
            .Where(static position => position.Quantity != 0m)
            .Select(static position => new PricedHolding(Normalise(position.Symbol), position.Quantity, position.ValuePerQuote, held: true)
            {
                Value = position.MarketValue,
                ObservedAt = position.ObservedAt
            })
            .ToList();
        foreach (var symbol in traded.Where(symbol => lines.All(line => line.Symbol != symbol)))
            lines.Add(new PricedHolding(symbol, 0m, OptionSymbol().IsMatch(symbol) ? OptionContractSizing.DefaultContractMultiplier : 1m, held: false));
        return lines;
    }

    /// <summary>Prices every line, or records why it is left out.</summary>
    internal static async Task PriceAsync(IReadOnlyList<PricedHolding> lines, HoldingsScenarioBook book, ReadHoldingReference references,
        DateTimeOffset now, decimal ratePercent, decimal yieldPercent, CancellationToken ct)
    {
        // One price per underlying: a held share's own mark first, so its options start from the same observation.
        var spots = new Dictionary<string, ScenarioMark?>(StringComparer.Ordinal);
        foreach (var line in lines.Where(static line => line is { Held: true, Value: not null } && !OptionSymbol().IsMatch(line.Symbol)))
            spots.TryAdd(line.Symbol, new ScenarioMark(line.Value!.Value / (line.Quantity * line.ValuePerQuote), line.ObservedAt));
        ScenarioMark? Spot(string symbol)
        {
            if (!spots.TryGetValue(symbol, out var mark))
                spots[symbol] = mark = book.ResolveMark(symbol);
            return mark is { Price: > 0m } ? mark : null;
        }

        foreach (var line in lines)
            Prepare(line, Spot, book.ResolveMark);
        await Parallel.ForEachAsync(lines, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (line, token) =>
            {
                var card = await references(line.Symbol, DateOnly.FromDateTime(now.UtcDateTime), token).ConfigureAwait(false);
                Admit(line, card, book.Currency, now, (double)ratePercent / 100d, (double)yieldPercent / 100d);
            }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Finds the prices a line needs. Not thread safe: the mark reader is shared.</summary>
    private static void Prepare(PricedHolding line, Func<string, ScenarioMark?> spot, Func<string, ScenarioMark?> resolve)
    {
        if (!line.Held && resolve(line.Symbol) is { Price: > 0m } mark)
        {
            line.UnitQuote = mark.Price;
            line.ObservedAt = mark.ObservedAt;
            line.Value = 0m;
        }
        else if (line.Held && line.Value is { } value)
        {
            line.UnitQuote = value / (line.Quantity * line.ValuePerQuote);
        }

        if (OptionSymbol().Match(line.Symbol) is not { Success: true } match)
        {
            line.Underlying = line.Symbol;
            line.Spot = line.UnitQuote;
            return;
        }

        line.IsOption = true;
        var root = match.Groups["root"].Value;
        line.Root = root;
        line.European = EuropeanIndexRoots.TryGetValue(root, out var index);
        line.Underlying = index ?? root;
        line.Right = match.Groups["right"].Value == "C" ? OptionKind.Call : OptionKind.Put;
        line.Strike = decimal.Parse(match.Groups["strike"].Value, CultureInfo.InvariantCulture) / 1000m;
        line.Expires = DateOnly.TryParseExact(match.Groups["expiry"].Value, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) ? expires : null;
        if (spot(line.Underlying) is { } underlying)
        {
            line.Spot = underlying.Price;
            line.SpotObservedAt = underlying.ObservedAt;
        }
    }

    private static void Admit(PricedHolding line, HoldingReference? card, string? bookCurrency, DateTimeOffset now, double rate, double yield)
    {
        line.Identified = card is not null;
        line.Currency = card?.Currency?.ToUpperInvariant() ?? (line.IsOption ? "USD" : null);
        line.Excluded = Refusal(line, card, bookCurrency);
        if (line.Excluded is not null)
            return;
        if (!line.IsOption)
        {
            line.Exposure = UnitExposure.NewShare(line.UnitQuote!.Value);
            line.UnitNow = line.UnitQuote.Value;
            return;
        }

        var expiry = line.Expires!.Value.ToDateTime(new TimeOnly(16, 0));
        var years = (new DateTimeOffset(expiry, NewYork.GetUtcOffset(expiry)) - now).TotalDays / DaysPerYear;
        if (years <= 0d)
        {
            line.Excluded = $"It expired on {line.Expires:yyyy-MM-dd}.";
            return;
        }

        var steps = line.European ? 0 : AmericanSteps;
        var (quote, spot, strike) = ((double)line.UnitQuote!.Value, (double)line.Spot!.Value, (double)line.Strike);
        var tolerance = Math.Max(1e-9, spot * 1e-10);
        var solved = line.European
            ? BlackScholes.ImpliedVolatility(line.Right, quote, spot, strike, rate, yield, years, tolerance, 200)
            : BinomialTree.ImpliedVolatility(line.Right, quote, spot, strike, rate, yield, years, steps, tolerance);
        if (solved.Volatility is not { } volatility)
        {
            line.Excluded = string.Create(CultureInfo.InvariantCulture,
                $"No volatility explains its price of {line.UnitQuote:0.00##} with {line.Underlying} at {line.Spot:0.00##}, a {rate * 100d:0.##}% interest rate and a {yield * 100d:0.##}% dividend yield. The yield or rate may be wrong for it, the two prices may be from different times, or it may be worth only its exercise value.");
            return;
        }

        line.Years = years;
        line.DaysLeft = line.Expires.Value.DayNumber - DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, NewYork).DateTime).DayNumber;
        line.Volatility = volatility;
        line.Exposure = UnitExposure.NewOption(new OptionSpec(line.Right, spot, strike, rate, yield, volatility, years), steps);
        line.UnitNow = HoldingScenarios.Value(line.Exposure);
    }

    /// <summary>Why a line may not be repriced, before any model is asked.</summary>
    private static string? Refusal(PricedHolding line, HoldingReference? card, string? bookCurrency)
    {
        // An OCC contract trades in dollars even when the Security Master does not hold it.
        var currency = line.Currency;
        if (bookCurrency is not null && currency is not null && !currency.Equals(bookCurrency, StringComparison.OrdinalIgnoreCase))
            return $"It trades in {currency} and the book is in {bookCurrency}. No exchange rate is assumed.";

        if (line.IsOption)
        {
            if (line.Expires is null || line.Strike <= 0m)
                return "Its symbol does not state a valid expiry and strike.";
            if (!line.Root!.All(char.IsAsciiLetterUpper))
                return "Its contract was adjusted for a corporate action, so what it delivers is not known here.";
            if (line.Root is "VIX" or "VIXW")
                return "VIX options follow VIX futures, not the index, and their prices are not available here.";
        }
        else if (card?.AssetClass is { } assetClass && !PricedAsShares.Contains(assetClass))
        {
            return assetClass.Contains("Bond", StringComparison.OrdinalIgnoreCase)
                ? "It is a bond. Its value depends on rates and credit, not on this price change. An account's bond tools can stress it."
                : $"It is a {assetClass}. This scenario covers shares, funds, coins and the options on them.";
        }
        else if (line.ValuePerQuote != 1m)
        {
            return "Its price is quoted per contract or as a percentage of face value, and what it is cannot be confirmed here.";
        }

        if (line.UnitQuote is not > 0m)
            return line.Held ? "It has no current price on this page." : "It has no current price.";
        if (line.IsOption && line.Spot is not > 0m)
            return $"{line.Underlying} has no current price, so the option cannot be repriced.";
        return null;
    }

    /// <summary>Things to verify about the marks the prices start from.</summary>
    internal static List<string> MarkChecks(IReadOnlyList<PricedHolding> included)
    {
        var checks = new List<string>();
        var apart = included.Where(static line => line is { IsOption: true, ObservedAt: not null, SpotObservedAt: not null }
            && (line.ObservedAt.Value - line.SpotObservedAt.Value).Duration() > MarksApart).Select(static line => line.Symbol).ToArray();
        if (apart.Length > 0)
            checks.Add($"The prices of {string.Join(", ", apart)} and of what they follow were observed more than an hour apart. Their implied volatility, and so their change, may be wrong.");
        var untimed = included.Where(static line => line.IsOption && (line.ObservedAt is null || line.SpotObservedAt is null)).Select(static line => line.Symbol).ToArray();
        if (untimed.Length > 0)
            checks.Add($"The source does not say when the prices behind {string.Join(", ", untimed)} were observed. If they are from different times, the implied volatility may be wrong.");
        var extreme = included.Where(static line => line.Volatility is > 2d or < 0.03d).ToArray();
        if (extreme.Length > 0)
            checks.Add($"Check the marks of {string.Join(", ", extreme.Select(line => string.Create(CultureInfo.InvariantCulture, $"{line.Symbol} (implied volatility {line.Volatility * 100d:0.#}%)")))}. A stale or one-sided quote can cause this.");
        if (Unidentified(included) is { } assumed)
            checks.Add(assumed);
        return checks;
    }

    /// <summary>Names what is only assumed to be a share; null when everything is identified.</summary>
    internal static string? Unidentified(IEnumerable<PricedHolding> included)
    {
        var assumed = included.Where(static line => line is { IsOption: false, Identified: false }).Select(static line => line.Symbol).Distinct(StringComparer.Ordinal).ToArray();
        return assumed.Length == 0 ? null : $"{string.Join(", ", assumed)}: not found in the Security Master, so taken to be a share in the book's currency.";
    }

    // Some brokers pad an option's root with spaces. Only an option symbol is compacted.
    internal static string Normalise(string symbol)
    {
        var trimmed = symbol.Trim().ToUpperInvariant();
        var compact = Whitespace().Replace(trimmed, string.Empty);
        return OptionSymbol().IsMatch(compact) ? compact : trimmed;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    // OCC option symbol without padding. Digits in the root mark an adjusted contract, which is refused by name.
    [GeneratedRegex(@"^(?<root>[A-Z0-9.]{1,6}?)(?<expiry>[0-9]{6})(?<right>[CP])(?<strike>[0-9]{8})$", RegexOptions.CultureInvariant)]
    internal static partial Regex OptionSymbol();
}

/// <summary>A holding while it is being priced. Reference identity: two lines never compare equal.</summary>
internal sealed class PricedHolding(string symbol, decimal quantity, decimal valuePerQuote, bool held)
{
    public string Symbol { get; } = symbol;
    public decimal Quantity { get; } = quantity;
    public decimal ValuePerQuote { get; } = valuePerQuote;
    public bool Held { get; } = held;
    public decimal? Value { get; set; }
    public decimal? UnitQuote { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }
    public bool IsOption { get; set; }
    public bool Identified { get; set; }
    public string? Currency { get; set; }
    public bool European { get; set; }
    public string? Root { get; set; }
    public string? Underlying { get; set; }
    public decimal? Spot { get; set; }
    public DateTimeOffset? SpotObservedAt { get; set; }
    public OptionKind Right { get; set; }
    public decimal Strike { get; set; }
    public DateOnly? Expires { get; set; }
    public double Years { get; set; }

    /// <summary>Whole calendar days from today to expiry, both in New York.</summary>
    public int DaysLeft { get; set; }
    public double? Volatility { get; set; }
    public UnitExposure? Exposure { get; set; }
    public decimal UnitNow { get; set; }
    public decimal ProposedQuantity { get; set; }
    public HoldingMove Move { get; set; }
    public MoveEffects Effects { get; set; }
    public string? Excluded { get; set; }
}
