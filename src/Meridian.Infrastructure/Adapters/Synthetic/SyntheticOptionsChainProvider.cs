using Meridian.FSharp.Pricing;
using Meridian.Core.Config;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using InfraDataSourceType = Meridian.Infrastructure.DataSources.DataSourceType;

namespace Meridian.Infrastructure.Adapters.Synthetic;

/// <summary>
/// Deterministic synthetic options chain provider for offline development and testing.
/// Prices European contracts analytically, with optional binomial early exercise
/// for American contracts. All observations are synthetic.
/// </summary>
[DataSource("synthetic-options", "Synthetic Options Chain", InfraDataSourceType.Realtime, DataSourceCategory.Free,
    Priority = 200, Description = "Deterministic synthetic option chains for offline development, testing, and backtesting.")]
[ImplementsAdr("ADR-001", "Options chain provider implementation following provider abstraction contract")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
public sealed class SyntheticOptionsChainProvider : IOptionsChainProvider
{
    private const double BaseImpliedVolatility = 0.25; // 25 % annualised IV
    private const double RiskFreeRate = 0.04;           // 4 %
    private const double SpreadFactor = 0.015;          // 1.5 % bid-ask half-spread at ATM
    private const int WeeklyCount = 4;
    private const int MonthlyCount = 3;
    private const int QuarterlyCount = 2;
    public const int DefaultStrikeRange = 10;
    public const int MaxStrikeRange = 100;

    private readonly SyntheticMarketDataConfig _config;

    /// <summary>Zero keeps the historic European approximation. Use 2–2048 steps for American exercise.</summary>
    public int AmericanExerciseSteps { get; init; }

    /// <summary>Annualized continuous dividend yield, as a fraction.</summary>
    public double DividendYield { get; init; }

    public SyntheticOptionsChainProvider(SyntheticMarketDataConfig? config = null)
    {
        _config = config ?? new SyntheticMarketDataConfig(Enabled: true);
    }

    // --------------------------------------------------------------------- //
    //  IProviderMetadata                                                      //
    // --------------------------------------------------------------------- //

    public string ProviderId => "synthetic";
    public string ProviderDisplayName => "Synthetic Options Chain";
    public string ProviderDescription => "Deterministic Black-Scholes option chains for offline development and testing.";
    public int ProviderPriority => 200;
    public ProviderCapabilities ProviderCapabilities => ProviderCapabilities.OptionsChain();

    // --------------------------------------------------------------------- //
    //  IOptionsChainProvider                                                  //
    // --------------------------------------------------------------------- //

    /// <inheritdoc/>
    public OptionsChainCapabilities Capabilities { get; } = new()
    {
        DistinguishesEmptyFromUnavailable = true,
        SupportsGreeks = true,
        SupportsOpenInterest = true,
        SupportsImpliedVolatility = true,
        SupportsIndexOptions = true,
        SupportsHistorical = false,
        SupportsStreaming = false,
        SupportedInstrumentTypes = new[]
        {
            InstrumentType.EquityOption,
            InstrumentType.IndexOption
        }
    };

    /// <inheritdoc/>
    public Task<IReadOnlyList<DateOnly>> GetExpirationsAsync(
        string underlyingSymbol,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        return Task.FromResult<IReadOnlyList<DateOnly>>(GenerateExpirations(DateOnly.FromDateTime(DateTime.UtcNow)));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<decimal>> GetStrikesAsync(
        string underlyingSymbol,
        DateOnly expiration,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        var profile = SyntheticReferenceDataCatalog.GetProfileOrDefault(underlyingSymbol);
        var strikes = GenerateStrikes(profile.BasePrice, strikeRange: 12);
        return Task.FromResult<IReadOnlyList<decimal>>(strikes);
    }

    /// <inheritdoc/>
    public Task<OptionChainSnapshot?> GetChainSnapshotAsync(
        string underlyingSymbol,
        DateOnly expiration,
        int? strikeRange = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(underlyingSymbol);
        var profile = SyntheticReferenceDataCatalog.GetProfileOrDefault(underlyingSymbol);
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow);

        if (expiration <= asOf)
            return Task.FromResult<OptionChainSnapshot?>(null);

        var strikes = GenerateStrikes(profile.BasePrice, strikeRange ?? DefaultStrikeRange);
        var now = DateTimeOffset.UtcNow;
        var calls = new OptionQuote[strikes.Count];
        var puts = new OptionQuote[strikes.Count];
        for (var i = 0; i < strikes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            calls[i] = BuildQuote(new OptionContractSpec(underlyingSymbol, strikes[i], expiration, OptionRight.Call,
                Exchange: "SYNTHETIC"), profile.BasePrice, now);
            puts[i] = BuildQuote(new OptionContractSpec(underlyingSymbol, strikes[i], expiration, OptionRight.Put,
                Exchange: "SYNTHETIC"), profile.BasePrice, now);
        }

        var snapshot = new OptionChainSnapshot(
            Timestamp: now,
            UnderlyingSymbol: underlyingSymbol,
            UnderlyingPrice: profile.BasePrice,
            Expiration: expiration,
            InstrumentType: InstrumentType.EquityOption,
            Strikes: strikes,
            Calls: calls,
            Puts: puts,
            SequenceNumber: 0,
            Source: "synthetic");

        return Task.FromResult<OptionChainSnapshot?>(snapshot);
    }

    /// <inheritdoc/>
    public Task<OptionQuote?> GetOptionQuoteAsync(
        OptionContractSpec contract,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow);
        if (contract.IsExpired(asOf))
            return Task.FromResult<OptionQuote?>(null);

        var profile = SyntheticReferenceDataCatalog.GetProfileOrDefault(contract.UnderlyingSymbol);
        ct.ThrowIfCancellationRequested();
        var quote = BuildQuote(contract, profile.BasePrice, DateTimeOffset.UtcNow);

        return Task.FromResult<OptionQuote?>(quote);
    }

    // --------------------------------------------------------------------- //
    //  Chain generation helpers                                               //
    // --------------------------------------------------------------------- //

    /// <summary>
    /// Produces a sorted list of expiration dates:
    /// <see cref="WeeklyCount"/> Fridays + <see cref="MonthlyCount"/> third-Fridays-of-month
    /// + <see cref="QuarterlyCount"/> quarterly third-Fridays.
    /// </summary>
    internal static IReadOnlyList<DateOnly> GenerateExpirations(DateOnly asOf)
    {
        var expirations = new SortedSet<DateOnly>();

        // Weekly: next N Fridays
        var current = asOf.AddDays(1);
        int weekliesFound = 0;
        while (weekliesFound < WeeklyCount)
        {
            if (current.DayOfWeek == DayOfWeek.Friday)
            {
                expirations.Add(current);
                weekliesFound++;
            }
            current = current.AddDays(1);
        }

        // Monthly: 3rd Friday of next N months
        int monthliesFound = 0;
        var monthStart = new DateOnly(asOf.Year, asOf.Month, 1).AddMonths(1);
        while (monthliesFound < MonthlyCount)
        {
            var thirdFriday = ThirdFriday(monthStart.Year, monthStart.Month);
            if (thirdFriday > asOf)
            {
                expirations.Add(thirdFriday);
                monthliesFound++;
            }
            monthStart = monthStart.AddMonths(1);
        }

        // Quarterly: 3rd Friday of next N quarterly months (Mar, Jun, Sep, Dec cycle)
        var quarterlyMonths = new[] { 3, 6, 9, 12 };
        int quarterliesFound = 0;
        int yearScan = asOf.Year;
        while (quarterliesFound < QuarterlyCount)
        {
            foreach (var month in quarterlyMonths)
            {
                var thirdFriday = ThirdFriday(yearScan, month);
                if (thirdFriday > asOf.AddDays(60))  // only add if > 60 days out
                {
                    expirations.Add(thirdFriday);
                    quarterliesFound++;
                    if (quarterliesFound >= QuarterlyCount)
                        break;
                }
            }
            yearScan++;
        }

        return expirations.ToArray();
    }

    /// <summary>
    /// Returns the third Friday of the given year/month.
    /// </summary>
    private static DateOnly ThirdFriday(int year, int month)
    {
        var first = new DateOnly(year, month, 1);
        // Find the first Friday
        int daysUntilFriday = ((int)DayOfWeek.Friday - (int)first.DayOfWeek + 7) % 7;
        var firstFriday = first.AddDays(daysUntilFriday);
        return firstFriday.AddDays(14); // third Friday = first + 2 weeks
    }

    /// <summary>
    /// Generates evenly-spaced strike prices centred around ATM.
    /// Strike increment: $5 for underlying ≥ $100, $2.50 for $20-$100, $1 below $20.
    /// </summary>
    internal static IReadOnlyList<decimal> GenerateStrikes(decimal underlyingPrice, int strikeRange)
    {
        strikeRange = NormalizeStrikeRange(strikeRange);
        var increment = underlyingPrice switch
        {
            >= 200m => 5m,
            >= 100m => 2.5m,
            >= 20m => 1m,
            _ => 0.5m
        };

        // Round underlying to nearest increment to get ATM strike
        decimal atm = Math.Round(underlyingPrice / increment, MidpointRounding.AwayFromZero) * increment;

        var strikes = new List<decimal>(checked(strikeRange * 2 + 1));
        for (int i = -strikeRange; i <= strikeRange; i++)
        {
            var strike = atm + i * increment;
            if (strike > 0m)
                strikes.Add(strike);
        }
        return strikes;
    }


    internal static int NormalizeStrikeRange(int strikeRange)
    {
        if (strikeRange < 0)
            return 0;

        return Math.Min(strikeRange, MaxStrikeRange);
    }

    private OptionQuote BuildQuote(OptionContractSpec contract, decimal underlyingPrice, DateTimeOffset now)
    {
        var asOf = DateOnly.FromDateTime(now.UtcDateTime);
        int dte = contract.Expiration.DayNumber - asOf.DayNumber;
        double tYears = Math.Max(0.0, dte / 365.0);

        double s = (double)underlyingPrice;
        double k = (double)contract.Strike;
        double r = RiskFreeRate;
        double sigma = BaseImpliedVolatility;

        var terms = new OptionSpec(contract.Right == OptionRight.Call ? OptionKind.Call : OptionKind.Put,
            s, k, r, DividendYield, sigma, tYears);
        var value = contract.Style == OptionStyle.European || AmericanExerciseSteps == 0
            ? BlackScholes.European(terms)
            : BinomialTree.American(terms, AmericanExerciseSteps);
        double mid = value.Price;
        double delta = value.Delta;
        double gamma = value.Gamma;
        double theta = value.Theta / 365.0;
        double vega = value.Vega / 100.0;

        // Bid/ask spread: wider for deep OTM/ITM and near-expiry
        double moneyness = s / k;
        double spreadMultiplier = 1.0 + 2.0 * Math.Abs(moneyness - 1.0) + (dte <= 7 ? 0.5 : 0.0);
        double safeMid = Math.Max(0.0001, mid);
        double rawHalfSpread = Math.Max(0.01, safeMid * SpreadFactor * spreadMultiplier);
        double halfSpread = Math.Min(rawHalfSpread, safeMid * 0.5); // keep bid > 0 and mid-price well-behaved
        var bid = Math.Max(0.0001m, (decimal)(safeMid - halfSpread));
        var ask = Math.Max(bid, (decimal)(safeMid + halfSpread));

        // Synthetic open interest: peaks near ATM, decays exponentially
        double otmRatio = Math.Abs(moneyness - 1.0);
        long openInterest = (long)(10_000 * Math.Exp(-8.0 * otmRatio));
        long volume = openInterest / 10;

        var occSymbol = contract.ToOccSymbol();

        return new OptionQuote(
            Timestamp: now,
            Symbol: occSymbol,
            Contract: contract,
            BidPrice: bid,
            BidSize: volume,
            AskPrice: ask,
            AskSize: volume,
            LastPrice: (decimal)mid,
            UnderlyingPrice: underlyingPrice,
            ImpliedVolatility: (decimal)sigma,
            Delta: (decimal)delta,
            Gamma: (decimal)gamma,
            Theta: (decimal)theta,
            Vega: (decimal)vega,
            OpenInterest: openInterest,
            Volume: volume,
            SequenceNumber: 0,
            Source: "synthetic");
    }
}
