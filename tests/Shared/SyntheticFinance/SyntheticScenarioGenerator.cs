using System.Collections.ObjectModel;

namespace Meridian.Testing.SyntheticFinance;

/// <summary>
/// A generated, self-describing synthetic financial environment: instruments, a reference and a
/// secondary provider history, a portfolio activity stream, and the deliberately planned
/// provider discrepancies. All values are synthetic and carry the reserved symbol prefix.
/// </summary>
public sealed record SyntheticScenario(
    SyntheticScenarioSpec Spec,
    IReadOnlyList<DateOnly> Sessions,
    IReadOnlyList<SyntheticInstrument> Instruments,
    IReadOnlyDictionary<string, IReadOnlyList<SyntheticBar>> ReferenceBars,
    IReadOnlyDictionary<string, IReadOnlyList<SyntheticBar>> SecondaryBars,
    IReadOnlyList<SyntheticActivity> Activity,
    IReadOnlyList<SyntheticPlannedDiscrepancy> PlannedDiscrepancies)
{
    public const string ReferenceProvider = "synthetic-reference";
    public const string SecondaryProvider = "synthetic-secondary";

    /// <summary>Reproduction manifest: generator identity, effective spec and content digests.</summary>
    public SyntheticScenarioManifest Manifest => _manifest ??= SyntheticScenarioManifest.Create(this);
    private SyntheticScenarioManifest? _manifest;

    /// <summary>Reference close for a symbol on its last session (the valuation mark).</summary>
    public decimal FinalClose(string symbol) => ReferenceBars[symbol][^1].Close;
}

/// <summary>
/// Generates <see cref="SyntheticScenario"/> instances. Pure function of the spec: the same
/// spec and <see cref="SyntheticScenarioSpec.GeneratorVersion"/> always yield the same scenario.
/// </summary>
/// <remarks>
/// Explicit assumptions, recorded so nobody mistakes the output for market behaviour:
/// <list type="bullet">
/// <item>Sessions are every weekday from the start date; there is no holiday calendar.</item>
/// <item>Prices are a bounded integer-basis-point walk per regime, not a calibrated model.</item>
/// <item>Bars are on the raw basis: a split divides every later price by its factor.</item>
/// <item>A dividend does not move the price on its ex-date.</item>
/// <item>Fills are long-only, fully funded, priced inside that session's high–low range, and settle immediately.</item>
/// </list>
/// </remarks>
public static class SyntheticScenarioGenerator
{
    private const decimal MinimumPrice = 1.00m;
    private const decimal SplitFactor = 2m;

    public static SyntheticScenario Generate(SyntheticScenarioSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();

        var sessions = BuildSessions(spec.StartDate, spec.SessionCount);
        var instruments = BuildInstruments(spec);
        var corporateActions = BuildCorporateActions(spec, instruments, sessions);
        var referenceBars = BuildReferenceBars(spec, instruments, sessions, corporateActions.OfType<SyntheticSplit>().ToArray());
        var (secondaryBars, discrepancies) = BuildSecondaryBars(spec, instruments, sessions, referenceBars);
        var activity = BuildActivity(spec, instruments, sessions, referenceBars, corporateActions);

        return new SyntheticScenario(
            spec,
            Array.AsReadOnly(sessions),
            Array.AsReadOnly(instruments),
            Freeze(referenceBars),
            Freeze(secondaryBars),
            Array.AsReadOnly(activity),
            Array.AsReadOnly(discrepancies));
    }

    private static DateOnly[] BuildSessions(DateOnly start, int count)
    {
        var sessions = new DateOnly[count];
        var day = start;
        for (var i = 0; i < count; i++)
        {
            while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                day = day.AddDays(1);
            sessions[i] = day;
            day = day.AddDays(1);
        }

        return sessions;
    }

    private static SyntheticInstrument[] BuildInstruments(SyntheticScenarioSpec spec)
    {
        var random = SyntheticRandom.ForStage(spec.Seed, "instruments");
        var regimes = Enum.GetValues<SyntheticRegime>();
        return Enumerable.Range(0, spec.InstrumentCount)
            .Select(i => new SyntheticInstrument(
                $"{SyntheticScenarioSpec.ReservedSymbolPrefix}{i:D3}",
                SyntheticScenarioSpec.Currency,
                regimes[i % regimes.Length],
                random.NextDecimal(20m, 250m, 2)))
            .ToArray();
    }

    private static SyntheticActivity[] BuildCorporateActions(
        SyntheticScenarioSpec spec,
        SyntheticInstrument[] instruments,
        DateOnly[] sessions)
    {
        var random = SyntheticRandom.ForStage(spec.Seed, "corporate-actions");
        var actions = new List<SyntheticActivity>();
        var splitIndex = -1;
        if (spec.IncludeSplit && sessions.Length >= 3)
        {
            splitIndex = sessions.Length / 2;
            actions.Add(new SyntheticSplit(0, sessions[splitIndex], instruments[0].Symbol, random.NextGuid(), SplitFactor));
        }

        if (spec.IncludeDividend && sessions.Length >= 3)
        {
            var target = instruments.Length > 1 ? instruments[1] : instruments[0];
            var index = Math.Max(1, sessions.Length * 2 / 3);
            if (target == instruments[0] && index == splitIndex)
                index = Math.Min(sessions.Length - 1, index + 1);
            // Amount is fixed in cents rather than tied to a price, so it needs no price path.
            actions.Add(new SyntheticCashDividend(0, sessions[index], target.Symbol, random.NextGuid(), random.NextDecimal(0.05m, 0.75m, 2)));
        }

        return actions.ToArray();
    }

    private static Dictionary<string, SyntheticBar[]> BuildReferenceBars(
        SyntheticScenarioSpec spec,
        SyntheticInstrument[] instruments,
        DateOnly[] sessions,
        SyntheticSplit[] splits)
    {
        var bars = new Dictionary<string, SyntheticBar[]>(StringComparer.Ordinal);
        foreach (var instrument in instruments)
        {
            var random = SyntheticRandom.ForStage(spec.Seed, "bars:" + instrument.Symbol);
            var split = splits.FirstOrDefault(s => s.Symbol == instrument.Symbol);
            var series = new SyntheticBar[sessions.Length];
            var previousClose = instrument.InitialPrice;
            for (var i = 0; i < sessions.Length; i++)
            {
                // Economic (pre-split-basis) prices first; the raw basis divides afterwards.
                var close = instrument.Regime == SyntheticRegime.Flat
                    ? previousClose
                    : Step(previousClose, DailyReturnBasisPoints(instrument.Regime, random));
                var open = i == 0 || instrument.Regime == SyntheticRegime.Flat
                    ? previousClose
                    : Step(previousClose, random.NextInt(-50, 51));
                var top = Math.Max(open, close);
                var bottom = Math.Min(open, close);
                var high = top + random.NextDecimal(0m, Math.Round(top * 0.01m, 2), 2);
                var wick = random.NextDecimal(0m, Math.Round(bottom * 0.01m, 2), 2);
                var low = bottom - wick >= 0.01m ? bottom - wick : bottom;
                var volume = (long)random.NextInt(10_000, 2_000_000);

                var divisor = split is not null && sessions[i] >= split.Session ? split.Factor : 1m;
                series[i] = new SyntheticBar(
                    instrument.Symbol,
                    sessions[i],
                    Cents(open / divisor),
                    Cents(high / divisor),
                    Cents(low / divisor),
                    Cents(close / divisor),
                    volume);
                previousClose = close;
            }

            bars[instrument.Symbol] = series;
        }

        return bars;
    }

    private static int DailyReturnBasisPoints(SyntheticRegime regime, SyntheticRandom random) => regime switch
    {
        SyntheticRegime.Uptrend => random.NextInt(-150, 211),
        SyntheticRegime.Downtrend => random.NextInt(-210, 151),
        SyntheticRegime.Volatile => random.NextInt(-400, 401),
        _ => 0,
    };

    private static decimal Step(decimal price, int basisPoints)
        => Math.Max(MinimumPrice, Cents(price * (10_000m + basisPoints) / 10_000m));

    private static decimal Cents(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static (Dictionary<string, SyntheticBar[]> Bars, SyntheticPlannedDiscrepancy[] Plan) BuildSecondaryBars(
        SyntheticScenarioSpec spec,
        SyntheticInstrument[] instruments,
        DateOnly[] sessions,
        Dictionary<string, SyntheticBar[]> reference)
    {
        var faults = spec.EffectiveFaults;
        var random = SyntheticRandom.ForStage(spec.Seed, "provider-faults");
        var slots = random.Permutation(sessions.Length * instruments.Length);
        var kinds = new Dictionary<(int Instrument, int Session), SyntheticDiscrepancyKind>();
        var cursor = 0;
        void Assign(int count, SyntheticDiscrepancyKind kind)
        {
            for (var n = 0; n < count; n++, cursor++)
                kinds[(slots[cursor] / sessions.Length, slots[cursor] % sessions.Length)] = kind;
        }

        Assign(faults.ProviderCloseDisagreements, SyntheticDiscrepancyKind.MaterialDisagreement);
        Assign(faults.ProviderRoundingDifferences, SyntheticDiscrepancyKind.RoundingDifference);
        Assign(faults.ProviderMissingSessions, SyntheticDiscrepancyKind.MissingObservation);

        var secondary = new Dictionary<string, SyntheticBar[]>(StringComparer.Ordinal);
        var plan = new List<SyntheticPlannedDiscrepancy>();
        for (var instrumentIndex = 0; instrumentIndex < instruments.Length; instrumentIndex++)
        {
            var symbol = instruments[instrumentIndex].Symbol;
            var series = new List<SyntheticBar>(sessions.Length);
            for (var sessionIndex = 0; sessionIndex < sessions.Length; sessionIndex++)
            {
                var bar = reference[symbol][sessionIndex];
                if (!kinds.TryGetValue((instrumentIndex, sessionIndex), out var kind))
                {
                    series.Add(bar);
                    continue;
                }

                if (kind == SyntheticDiscrepancyKind.MissingObservation)
                {
                    plan.Add(new SyntheticPlannedDiscrepancy(symbol, bar.Session, kind, bar.Close, null));
                    continue;
                }

                var observed = kind == SyntheticDiscrepancyKind.MaterialDisagreement
                    ? Disagree(bar.Close, faults.DisagreementBasisPoints, random.NextChance(5_000))
                    : bar.Close > 0.01m && random.NextChance(5_000) ? bar.Close - 0.01m : bar.Close + 0.01m;
                series.Add(bar with
                {
                    Close = observed,
                    High = Math.Max(bar.High, observed),
                    Low = Math.Min(bar.Low, observed),
                });
                plan.Add(new SyntheticPlannedDiscrepancy(symbol, bar.Session, kind, bar.Close, observed));
            }

            secondary[symbol] = series.ToArray();
        }

        return (secondary, plan
            .OrderBy(p => p.Symbol, StringComparer.Ordinal)
            .ThenBy(p => p.Session)
            .ToArray());
    }

    private static decimal Disagree(decimal close, int basisPoints, bool upward)
    {
        var moved = Cents(close * (10_000m + (upward ? basisPoints : -basisPoints)) / 10_000m);
        return moved > 0m ? moved : Cents(close * (10_000m + basisPoints) / 10_000m);
    }

    private static SyntheticActivity[] BuildActivity(
        SyntheticScenarioSpec spec,
        SyntheticInstrument[] instruments,
        DateOnly[] sessions,
        Dictionary<string, SyntheticBar[]> bars,
        SyntheticActivity[] corporateActions)
    {
        var random = SyntheticRandom.ForStage(spec.Seed, "activity");
        var tradeSessions = Enumerable.Range(0, spec.TradeCount)
            .Select(_ => random.NextInt(0, sessions.Length))
            .OrderBy(i => i)
            .ToArray();

        // Feasibility state only (quantity and cash), so every generated sell is covered and
        // every buy is funded. Expected outcomes are computed separately by SyntheticPortfolioOracle.
        var holdings = instruments.ToDictionary(i => i.Symbol, _ => 0L, StringComparer.Ordinal);
        var cash = spec.OpeningCash;
        var activity = new List<SyntheticActivity>();
        var sequence = 0;
        var nextTrade = 0;
        for (var sessionIndex = 0; sessionIndex < sessions.Length; sessionIndex++)
        {
            var session = sessions[sessionIndex];
            foreach (var action in corporateActions.Where(a => a.Session == session))
            {
                switch (action)
                {
                    case SyntheticSplit split:
                        holdings[split.Symbol] = (long)(holdings[split.Symbol] * split.Factor);
                        activity.Add(split with { Sequence = sequence++ });
                        break;
                    case SyntheticCashDividend dividend:
                        cash += holdings[dividend.Symbol] * dividend.AmountPerShare;
                        activity.Add(dividend with { Sequence = sequence++ });
                        break;
                }
            }

            for (; nextTrade < tradeSessions.Length && tradeSessions[nextTrade] == sessionIndex; nextTrade++)
            {
                var instrument = instruments[random.NextInt(0, instruments.Length)];
                var bar = bars[instrument.Symbol][sessionIndex];
                var price = random.NextDecimal(bar.Low, bar.High, 2);
                var held = holdings[instrument.Symbol];
                long quantity;
                if (held > 0 && random.NextChance(4_000))
                {
                    quantity = -random.NextInt(1, (int)Math.Min(held, int.MaxValue - 1) + 1);
                }
                else
                {
                    quantity = random.NextInt(1, 500);
                    var affordable = (long)decimal.Floor((cash - spec.CommissionPerFill) / price);
                    quantity = Math.Min(quantity, affordable);
                    if (quantity < 1)
                        continue;
                }

                cash -= quantity * price + spec.CommissionPerFill;
                holdings[instrument.Symbol] = held + quantity;
                activity.Add(new SyntheticTrade(
                    sequence++,
                    session,
                    instrument.Symbol,
                    random.NextGuid(),
                    random.NextGuid(),
                    quantity,
                    price,
                    spec.CommissionPerFill));
            }
        }

        return activity.ToArray();
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<SyntheticBar>> Freeze(Dictionary<string, SyntheticBar[]> source)
        => new ReadOnlyDictionary<string, IReadOnlyList<SyntheticBar>>(
            source.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<SyntheticBar>)Array.AsReadOnly(kv.Value), StringComparer.Ordinal));
}
